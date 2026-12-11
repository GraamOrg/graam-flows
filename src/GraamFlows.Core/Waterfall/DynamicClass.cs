using System.Xml.Linq;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Util;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.Waterfall;

public class DynamicClass : IPayable
{
    private TrancheCashflow _transCf;

    public DynamicClass(DynamicGroup dynamicGroup, ITranche tranche, IList<DynamicTranche> dynamicTranches) : this(
        dynamicGroup, tranche)
    {
        DynamicTranches = dynamicTranches;
        foreach (var dynTran in dynamicTranches)
            dynTran.ClassReference = this;
    }

    public DynamicClass(DynamicGroup dynamicGroup, ITranche tranche)
    {
        Cashflows = new Dictionary<DateTime, TrancheCashflow>();
        ShortfallInterestSupport = new HashSet<string>();
        DynamicGroup = dynamicGroup;
        Tranche = tranche;
        DealStructure = Tranche.GetDealStructure();
        SetBalance(tranche.OriginalBalance * tranche.Factor);
        // Write-downs taken before the run starts (graam-harmony#6199 Q13). Checked against the
        // deal's WRITEUP and the class's balance in ComposableStructure.ValidateStartWrittenDown.
        CumWritedown = tranche.WrittenDown;
    }

    public DynamicGroup DynamicGroup { get; }
    public ITranche Tranche { get; }
    public double Balance { get; private set; }

    public double CumWritedown { get; private set; }

    public IDealStructure DealStructure { get; }
    public Dictionary<DateTime, TrancheCashflow> Cashflows { get; }
    public IList<DynamicTranche> DynamicTranches { get; }
    internal DynamicClass DynAcrretionClass { get; private set; }
    internal DynamicClass DynAccrualClass { get; private set; }
    public bool IsInPaymentPhase { get; private set; }

    /// <summary>
    ///     A Deferrable Note's Priority Classes (<see cref="DeferrableNoteConfig" />); null: the class is
    ///     not deferrable and its unpaid interest is carried as <see cref="TrancheCashflow.AccumInterestShortfall" />.
    /// </summary>
    internal IReadOnlyList<DynamicClass>? DeferrablePriorityClasses { get; set; }

    // Capitalized interest still in the balance, and the balance it was last reconciled at: anything
    // that reduces the balance since (principal, a diversion's paydown) repays it first, because the
    // principal Priority of Payments pays a class's deferred interest ahead of its principal.
    private double _deferredInterest;
    private double _deferredMark;

    /// <summary>Interest capitalized into this class's balance and not yet repaid.</summary>
    public double DeferredInterest =>
        _deferredInterest <= 0 ? 0 : Math.Max(0, _deferredInterest - Math.Max(0, _deferredMark - Balance));
    public HashSet<string> ShortfallInterestSupport { get; set; }

    public PrincipalReceipt PaySp(IPayable caller, DateTime cfDate, double prin, Action payRuleExec)
    {
        return PayAndReport(cfDate, 0, prin);
    }

    public PrincipalReceipt PayUsp(IPayable caller, DateTime cfDate, double prin, Action payRuleExec)
    {
        return PayAndReport(cfDate, prin, 0);
    }

    public PrincipalReceipt PayRp(IPayable caller, DateTime cfDate, double prin, Action payRuleExec)
    {
        return PayUsp(caller, cfDate, prin, payRuleExec);
    }

    /// <summary>
    ///     Pays the class and reports what the payment did: the principal its rows now show beyond
    ///     what they showed, and what its balance fell by. Measured here, around the one payment,
    ///     by the class that recorded it.
    /// </summary>
    private PrincipalReceipt PayAndReport(DateTime cfDate, double unschedPrin, double schedPrin)
    {
        // A class takes what it holds. Handed more, it takes its balance and reports that, and
        // the rest stays with the step to go on to the next class. Left to record all it was
        // handed, a retired class showed principal it was not owed; and once the step spends
        // what is recorded, the class behind it would be paid nothing.
        var handed = unschedPrin + schedPrin;
        if (handed > 0 && TakesOnlyWhatItHolds)
        {
            var held = Math.Max(Balance, 0);
            if (held < 0.005)
                return PrincipalReceipt.None;
            if (handed > held)
            {
                unschedPrin *= held / handed;
                schedPrin *= held / handed;
            }
        }

        var balanceBefore = Balance;
        var shownBefore = PrincipalShown(cfDate);
        Pay(cfDate, unschedPrin, schedPrin);
        var paid = PrincipalShown(cfDate) - shownBefore;
        // A certificate's balance is not a claim, so what it is paid is not measured against it.
        return new PrincipalReceipt(paid, TakesOnlyWhatItHolds ? balanceBefore - Balance : paid);
    }

    /// <summary>
    ///     False for a certificate. Its balance is the pool less the notes, set at the end of each
    ///     period: it says what stands behind the notes, not what the certificate may be paid.
    /// </summary>
    private bool TakesOnlyWhatItHolds => Tranche.TrancheTypeEnum != TrancheTypeEnum.Certificate;

    /// <summary>
    ///     The principal the response shows for this class on a pay date. It reads the class where
    ///     the response reads it: a certificate from its class row, any other class from its
    ///     tranche rows (so a class with no tranches shows nothing), and a tranche from its own
    ///     row.
    /// </summary>
    internal double PrincipalShown(DateTime cashflowDate)
    {
        static double Row(DynamicClass dc, DateTime date) =>
            dc.Cashflows.TryGetValue(dc.AdjustedCashflowDate(date), out var cf)
                ? cf.ScheduledPrincipal + cf.UnscheduledPrincipal
                : 0.0;

        if (this is MarketTranche.DynamicTranche || Tranche.TrancheTypeEnum == TrancheTypeEnum.Certificate)
            return Row(this, cashflowDate);
        return DynamicTranches?.Sum(dt => Row(dt, cashflowDate)) ?? 0.0;
    }

    public void PayWritedown(IPayable caller, DateTime cfDate, double amount, Action payRuleExec)
    {
        Writedown(cfDate, amount);
    }

    public double PayInterest(IPayable caller, DateTime cfDate, double availableFunds,
        IRateProvider rateProvider, IEnumerable<DynamicTranche> allTranches)
    {
        var interestPaid = 0.0;
        var allTranchesList = allTranches?.ToList();

        foreach (var dynTran in DynamicTranches)
        {
            var cf = dynTran.GetCashflow(cfDate);
            // ExcessInterest (XS / monthly excess cashflow) sweeps whatever
            // interest is left after the coupon-bearing classes are paid — Payscen
            // TrancheAllocator parity (CalculateTrancheInterest: `interest =
            // availableInterest`). Its coupon is 0, so balance × coupon would
            // otherwise pay it nothing.
            // A Modification Loss Amount allocated against this tranche's Interest Accrual
            // Amount reduces what it is DUE this period (agency CRT: amounts allocated in the
            // sixth, seventh, tenth or twelfth priority "will result in a corresponding
            // reduction of the Interest Payment Amount"). Netted here rather than paid and
            // clawed back, so the class simply asks for less.
            // `NetOfModification` is an identity when nothing was booked, so a deal with no
            // Modification Loss Priority keeps its exact previous arithmetic — including a
            // negative accrual, which a Formula coupon can produce and which an unconditional
            // Math.Max would have clamped.
            var interestDue = dynTran.Tranche.CouponTypeEnum == CouponType.ExcessInterest
                ? availableFunds - interestPaid
                : NetOfModification(dynTran.Interest(cf, rateProvider, allTranchesList), cf)
                  + cf.AccumInterestShortfall;
            var toPay = Math.Min(interestDue, availableFunds - interestPaid);

            if (toPay > 0)
            {
                dynTran.PayInterest(cf, rateProvider, null, allTranchesList, toPay);
                interestPaid += toPay;
            }
            else
            {
                // No funds reached this class. Its coupon still accrued, so book it
                // as a shortfall — AccrueUnpaidInterest pays nothing and consumes
                // nothing, it only records. Skipping the class outright left it
                // reporting a 0 coupon and a frozen shortfall while outstanding (#58).
                dynTran.AccrueUnpaidInterest(cf, rateProvider, allTranchesList);
            }
        }

        if (DeferrablePriorityClasses != null)
            interestPaid += PayAndDeferInterest(cfDate, Math.Max(0, availableFunds - interestPaid));

        return interestPaid;
    }

    /// <summary>
    ///     A Deferrable Note's interest step, after its current interest: pay its deferred interest
    ///     from what is left (it is principal balance, so it is paid as principal), then — while a
    ///     Priority Class is outstanding, and unless the period ends in a termination payoff —
    ///     capitalize this period's unpaid interest into the balance instead of carrying it as a
    ///     shortfall. Returns the cash it used.
    /// </summary>
    private double PayAndDeferInterest(DateTime cfDate, double remainingFunds)
    {
        _deferredInterest = DeferredInterest;

        var paid = Math.Min(remainingFunds, _deferredInterest);
        if (paid > 0.005)
        {
            Pay(cfDate, 0, paid);
            _deferredInterest -= paid;
        }
        else
        {
            paid = 0;
        }

        // On a Redemption Date the termination payoff pays the period's unpaid interest as interest
        // (BaseStructure.PayTerminationInterestShortfall); deferring it would pay it as principal.
        if (!DynamicGroup.Terminating && DeferrablePriorityClasses!.Any(c => c.Balance > 0.005))
        {
            var capitalized = 0.0;
            foreach (var dynTran in DynamicTranches)
            {
                var cf = dynTran.GetCashflow(cfDate);
                // This period's unpaid interest: the shortfall only a class with a Priority Class
                // outstanding can have accrued, so the whole of it is still carried.
                var unpaid = cf.InterestShortfall;
                if (unpaid <= 0.005)
                    continue;
                cf.AccumInterestShortfall -= unpaid;
                cf.CapitalizedInterest += unpaid;
                dynTran.AddToBalance(cfDate, unpaid);
                capitalized += unpaid;
            }

            if (capitalized > 0)
            {
                GetCashflow(cfDate).CapitalizedInterest += capitalized;
                AddToBalance(cfDate, capitalized);
                _deferredInterest += capitalized;
            }
        }

        _deferredMark = Balance;
        return paid;
    }

    /// <summary>
    ///     Raise the balance by capitalized interest. Not <see cref="IncreaseNotional" />, which books a
    ///     modification, nor <see cref="Writeup" />, which reverses a writedown: this is interest the
    ///     class is owed, become principal.
    /// </summary>
    internal void AddToBalance(DateTime cashflowDate, double amount)
    {
        var cashflow = GetCashflow(cashflowDate);
        SetBalance(Balance + amount);
        cashflow.Balance = Balance;
        cashflow.Factor = Factor();
        Cashflows[AdjustedCashflowDate(cashflowDate)] = cashflow;
    }

    public double InterestDue(DateTime cfDate, IRateProvider rateProvider, IEnumerable<DynamicTranche> allTranches)
    {
        var allTranchesList = allTranches?.ToList();
        return DynamicTranches.Sum(dynTran =>
        {
            var cf = dynTran.GetCashflow(cfDate);
            // Netted exactly as PayInterest nets it — this is what sizes a class's ask inside a
            // SEQ or PRORATA interest cascade, so leaving it gross would hand the class funds
            // its own PayInterest then refuses, stranding them above the classes below it.
            return NetOfModification(dynTran.Interest(cf, rateProvider, allTranchesList), cf)
                   + cf.AccumInterestShortfall;
        }) + (DeferrablePriorityClasses != null ? DeferredInterest : 0);
    }

    /// <summary>
    ///     A period's accrual less any Modification Loss Amount booked against it, floored at
    ///     zero. An IDENTITY when nothing was booked — deliberately, so every deal without a
    ///     Modification Loss Priority keeps the arithmetic it had, negative accruals included.
    /// </summary>
    public static double NetOfModification(double accrual, TrancheCashflow cf)
    {
        return cf.ModificationLoss > 0 ? Math.Max(accrual - cf.ModificationLoss, 0) : accrual;
    }

    public double PayInterestShortfall(DateTime cfDate, double availableFunds)
    {
        var totalPaid = 0.0;
        var remaining = availableFunds;
        foreach (var dynTran in DynamicTranches)
        {
            if (remaining < 0.01) break;
            var cf = dynTran.GetCashflow(cfDate);
            if (cf.AccumInterestShortfall <= 0) continue;
            var toPay = Math.Min(remaining, cf.AccumInterestShortfall);
            dynTran.PaybackInterestShortfall(cf, toPay);
            totalPaid += toPay;
            remaining -= toPay;
        }
        return totalPaid;
    }

    public virtual double BeginBalance(DateTime cfDate)
    {
        var cashflow = GetCashflow(cfDate);
        return cashflow.BeginBalance;
    }

    public double CurrentBalance(DateTime cfDate)
    {
        return Balance;
    }

    /// <summary>
    /// True when every tranche in this class is ExcessInterest (the XS /
    /// monthly-excess-cashflow strip). Such a class has no principal — its
    /// "balance" is the pool notional it earns interest on (reset each period by
    /// the notional settle), so it can only absorb losses out of the excess
    /// spread it sweeps, never via a principal writedown.
    /// </summary>
    public bool IsExcessInterest =>
        DynamicTranches.Count > 0 &&
        DynamicTranches.All(dt => dt.Tranche.CouponTypeEnum == CouponType.ExcessInterest);

    /// <summary>
    /// True when every tranche in this class is the REMIC Residual (Class R) —
    /// the terminal catch-all. It has no principal to write down either.
    /// </summary>
    public bool IsResidual =>
        DynamicTranches.Count > 0 &&
        DynamicTranches.All(dt => dt.Tranche.CouponTypeEnum == CouponType.Residual);

    /// <summary>
    /// True when this class's balance is a NOTIONAL that tracks the pool rather than a funded
    /// face — the condition <see cref="DynamicGroup.InitNotionalBalances"/> /
    /// <see cref="DynamicGroup.SettleNotionalBalances"/> actually reset against, which is
    /// <c>CashflowType.InterestOnly</c>. Deliberately the SAME test those use: the reason a
    /// strip cannot absorb a principal writedown is that its balance is reset each period, so
    /// the capacity rule must key on the thing that does the resetting.
    /// </summary>
    public bool IsNotionalBalance =>
        DynamicTranches.Count > 0 &&
        DynamicTranches.All(dt => dt.Tranche.CashflowTypeEnum == CashflowType.InterestOnly);

    public bool IsVerticalInterest =>
        DynamicTranches.Count > 0 && DynamicTranches.All(dt => dt.Tranche.VerticalInterest);

    public double WritedownCapacity(DateTime cfDate)
    {
        // A strip whose balance is a pool NOTIONAL has no principal to write down — its balance
        // is reset every period by the notional settle, so a writedown against it is a no-op and
        // the allocation must cascade past it to the funded bonds. That is true of the XS strip
        // and the REMIC residual as they are normally declared, and it stays true here.
        //
        // But the justification is about the BALANCE, not the coupon, and keying it on the coupon
        // made it fire on a class the reset never touches (graam-harmony#4883). A CLO's
        // Subordinated Notes are a FUNDED first-loss note — `cashflowType: PI`, a real fixed
        // `originalBalance`, never reset — that carries a residual/excess coupon because it
        // sweeps what is left on the INTEREST side. Zeroing its capacity sent the entire pool
        // loss cascading past $38.42M of equity onto the most junior rated bond: on AMMC CLO 33
        // at 2 CDR / 20 CPR / 40 severity, Class E (BB-) took a 69.5% writedown while the equity
        // below it took nothing.
        //
        // So require BOTH: a notional-strip coupon AND a balance that is actually a notional.
        // A conventionally-declared XS strip is `CashflowType.InterestOnly` and is unaffected.
        return (IsExcessInterest || IsResidual) && IsNotionalBalance ? 0.0 : CurrentBalance(cfDate);
    }

    /// <summary>
    ///     This period's Interest Accrual Amount for the class, GROSS of any Modification Loss
    ///     Amount already allocated against it — the cap an interest rung of a Modification Loss
    ///     Priority reads (Class Coupon x Class Notional Amount immediately prior to the Payment
    ///     Date x Day Count Fraction).
    ///
    ///     Gross rather than net because it is a CAPACITY, not an amount outstanding: a rung is
    ///     visited once per period, and netting what this same period's rung has already booked
    ///     would make the cap depend on the order the step happened to read it in.
    /// </summary>
    public double ModificationInterestAccrual(DateTime cfDate, IRateProvider rateProvider,
        IEnumerable<DynamicTranche> allTranches)
    {
        if (DynamicTranches == null || DynamicTranches.Count == 0)
            return 0;
        var allTranchesList = allTranches?.ToList();
        return DynamicTranches.Sum(dynTran =>
            dynTran.Interest(dynTran.GetCashflow(cfDate), rateProvider, allTranchesList));
    }

    /// <summary>
    ///     Book a Modification Loss Amount against this class's Interest Accrual Amount, split
    ///     across its tranches by balance the way a writedown is. Reduces the interest the class
    ///     is paid; leaves its Class Notional Amount, and therefore credit enhancement, untouched.
    /// </summary>
    public void BookModificationInterestLoss(DateTime cfDate, double amount,
        IRateProvider rateProvider, IEnumerable<DynamicTranche> allTranches)
    {
        if (amount <= 0 || DynamicTranches == null || DynamicTranches.Count == 0)
            return;

        // Split by INTEREST ACCRUAL AMOUNT, not by balance: "any Modification Loss Amount that is
        // allocable in the sixth or seventh priority ... will be allocated to reduce the Interest
        // Payment Amounts ... pro rata, based on their Interest Accrual Amounts". The two bases
        // coincide only when the tranches share a coupon, which is exactly what an exchangeable /
        // MACR combination does not do — and a class holding several tranches is usually holding
        // them BECAUSE their coupons differ.
        // Stamp the CLASS row too. The notional counterpart deliberately stamps both levels, and
        // the controller serializes both collections through the same DTO — so stamping only the
        // tranche rows gave a class-row reader the notional bite and never the interest one.
        GetCashflow(cfDate).ModificationLoss += amount;

        var allTranchesList = allTranches?.ToList();
        var accruals = DynamicTranches
            .ToDictionary(dt => dt, dt => Math.Max(dt.Interest(dt.GetCashflow(cfDate), rateProvider,
                allTranchesList), 0));
        var total = accruals.Values.Sum();

        foreach (var dynTran in DynamicTranches)
        {
            // Nothing accruing anywhere in the class: fall back to balance, then to an even
            // split, so the amount is booked somewhere rather than silently vanishing.
            var share = total > 0
                ? accruals[dynTran] / total
                : FallbackShare(dynTran);
            dynTran.GetCashflow(cfDate).ModificationLoss += amount * share;
        }
    }

    private double FallbackShare(DynamicTranche dynTran)
    {
        var balanceTotal = DynamicTranches.Sum(dt => dt.Balance);
        return balanceTotal > 0 ? dynTran.Balance / balanceTotal : 1.0 / DynamicTranches.Count;
    }

    /// <summary>
    ///     Increase the Class Notional Amount by <paramref name="amount" /> — the receiving half
    ///     of a modification notional bite, which the document makes a TRANSFER up the stack
    ///     rather than a destruction ("the Class Notional Amount for the Class A-H Reference
    ///     Tranche will be increased by the sum of amounts included in the first, third, fifth,
    ///     eighth, ninth, eleventh and thirteenth priorities above").
    ///
    ///     Deliberately NOT <see cref="Writeup" />, which reverses a previous writedown and
    ///     refuses to go past CumWritedown: this class has typically never been written down, so
    ///     Writeup would throw on the first bite and take the whole axis out. It is also not a
    ///     write-up in substance — CumWritedown must not go negative here, because a later
    ///     genuine Tranche Write-up would then have phantom room.
    /// </summary>
    public TrancheCashflow IncreaseNotional(DateTime cashflowDate, double amount)
    {
        if (double.IsNaN(amount) || double.IsInfinity(amount))
            throw new DealModelingException(Tranche.DealName,
                $"Invalid notional increase '{amount}' requested for class {Tranche.TrancheName} on {cashflowDate:MM/dd/yyyy}");

        var adjDate = AdjustedCashflowDate(cashflowDate);
        if (!Cashflows.TryGetValue(adjDate, out var cashflow))
        {
            cashflow = new TrancheCashflow(adjDate, Tranche);
            cashflow.BeginBalance = Balance;

            var prevCf = GetPrevCashflow(cashflowDate);
            if (prevCf != null)
                cashflow.AccumInterestShortfall = prevCf.AccumInterestShortfall;
        }

        var beginBal = Balance;
        SetBalance(Balance + amount);
        // Reported as a NEGATIVE modification writedown: the field is "what the modification did
        // to this class's notional", and on this class it added to it. Keeping one signed field
        // means the ladder's modification writedowns sum to zero across the deal, which is the
        // invariant a reader can check.
        cashflow.ModificationWritedown -= amount;
        cashflow.Factor = Factor();
        cashflow.Balance = Balance;
        cashflow.CumWritedown = CumWritedown;
        cashflow.CreditSupport = CreditSupport(cashflowDate);
        Cashflows[adjDate] = cashflow;

        AllocateNotionalIncreaseToTranches(cashflowDate, amount, beginBal);
        return cashflow;
    }

    private void AllocateNotionalIncreaseToTranches(DateTime cfDate, double amount, double beginBal)
    {
        if (DynamicTranches == null || !DynamicTranches.Any())
            return;

        foreach (var dynTran in DynamicTranches)
        {
            double allocPct;
            if (Math.Abs(beginBal) < 0.01)
            {
                if (Math.Abs(Tranche.OriginalBalance) < double.Epsilon)
                    continue;
                allocPct = dynTran.Tranche.OriginalBalance / Tranche.OriginalBalance;
            }
            else
            {
                allocPct = dynTran.Balance / beginBal;
            }

            dynTran.IncreaseNotional(cfDate, amount * allocPct);
        }
    }

    public bool IsLockedOut(DateTime cashflowDate)
    {
        var adjDate = AdjustedCashflowDate(cashflowDate);
        if (Cashflows.TryGetValue(adjDate, out var tcf))
            return tcf.IsLockedOut;
        return false;
    }

    public double LockedOutBalance(DateTime cfDate)
    {
        if (IsLockedOut(cfDate))
            return GetCashflow(cfDate).Balance;
        return 0;
    }

    public string Describe(int level)
    {
        var tabs = string.Concat(Enumerable.Repeat("\t", level));
        return $"{tabs}SINGLE('{Tranche.TrancheName}')";
    }

    public XElement DescribeXml()
    {
        var element = new XElement("Single");
        element.Add(new XAttribute("Class", Tranche.TrancheName));
        return element;
    }

    public HashSet<IPayable> Leafs()
    {
        var set = new HashSet<IPayable>();
        set.Add(this);
        return set;
    }

    public bool IsLeaf => true;

    public List<IPayable> GetChildren()
    {
        return null;
    }

    public virtual TrancheCashflow PayExpense(DateTime cashflowDate, double amount, double shortfall)
    {
        var adjDate = AdjustedCashflowDate(cashflowDate);

        if (!Cashflows.TryGetValue(adjDate, out var cashflow)) cashflow = new TrancheCashflow(adjDate, Tranche);

        cashflow.Expense += amount;
        cashflow.ExpenseShortfall += shortfall;
        Cashflows[adjDate] = cashflow;
        return cashflow;
    }

    public virtual TrancheCashflow GetCashflow(DateTime cashflowDate)
    {
        var adjDate = AdjustedCashflowDate(cashflowDate);
        if (Cashflows.TryGetValue(adjDate, out var tcf))
            return tcf;

        tcf = new TrancheCashflow(adjDate, Tranche);
        tcf.BeginBalance = Balance;
        tcf.Balance = Balance;

        var prevCf = GetPrevCashflow(cashflowDate);
        if (prevCf != null)
            tcf.AccumInterestShortfall = prevCf.AccumInterestShortfall;

        Cashflows[adjDate] = tcf;
        return tcf;
    }

    /// <summary>
    ///     The class's balance at the beginning of <paramref name="cashflowDate" />'s period, read by
    ///     another group's rule: its cashflow's when its group has paid the period, else its balance
    ///     as it stands (nothing has moved it since the period began). Reads, never stamps, the
    ///     cashflow, so its own group opens the period as it would have.
    /// </summary>
    public double BeginBalanceAt(DateTime cashflowDate) =>
        Cashflows.TryGetValue(AdjustedCashflowDate(cashflowDate), out var tcf) ? tcf.BeginBalance : Balance;

    public virtual TrancheCashflow GetPrevCashflow(DateTime cashflowDate)
    {
        var prevDate = AdjustedCashflowDate(cashflowDate.AddMonths(-1));
        if (Cashflows.TryGetValue(prevDate, out var prevCf))
            return prevCf;
        return null;
    }

    public virtual void Pay(DateTime cashflowDate, double unshedPrin, double schedPrin)
    {
        if (double.IsNaN(unshedPrin) || double.IsNaN(schedPrin))
            throw new DealModelingException(Tranche.DealName,
                $"NaN principal detected for tranche {Tranche.TrancheName}: unshedPrin={unshedPrin}, schedPrin={schedPrin}");
        var adjDate = AdjustedCashflowDate(cashflowDate);

        var totalPrin = unshedPrin + schedPrin;
        double unschedFactor = 0;
        double schedFactor = 0;
        if (Math.Abs(totalPrin) > .01)
        {
            unschedFactor = unshedPrin / totalPrin;
            schedFactor = schedPrin / totalPrin;
        }

        // if (totalPrin > Balance + 1)
        // {
        //     var excess = totalPrin - Balance;
        //     var excessTol = Tranche.OriginalBalance * .00001;
        //     if (excess > excessTol) /*Data issue causing certain pari-passu tranches do not have identical factors causing lost cashflow. See checkin for more info 10/3/18 */
        //         throw new Exception(
        //             $"Trying to pay class {Tranche.TrancheName} with {totalPrin:#,###} but the balance is only {Balance:#,###}. This will cause lost cashflow of {totalPrin - Balance:#,###}. Proj date is {cashflowDate:yy-MM-dd}");
        //     unshedPrin -= excess * unschedFactor;
        //     schedPrin -= excess * schedFactor;
        //     totalPrin = unshedPrin + schedPrin;
        // }

        var beginBal = Balance;
        SetBalance(Balance - totalPrin);

        if (!Cashflows.TryGetValue(adjDate, out var cashflow))
        {
            cashflow = new TrancheCashflow(adjDate, Tranche);
            cashflow.BeginBalance = beginBal;

            var prevCf = GetPrevCashflow(cashflowDate);
            if (prevCf != null)
                cashflow.AccumInterestShortfall = prevCf.AccumInterestShortfall;
        }

        if (RecievesPrincipal())
        {
/*            if (cashflow.IsLockedOut && totalPrin > 0)
               throw new Exception($"Cannot pay {totalPrin} to {Tranche.TrancheName} because it is locked out");*/
            cashflow.UnscheduledPrincipal += totalPrin * unschedFactor;
            cashflow.ScheduledPrincipal += totalPrin * schedFactor;
        }

        cashflow.CreditSupport = CreditSupport(cashflowDate);
        cashflow.BeginCreditSupport = BeginCreditSupport(cashflowDate);
        cashflow.DetachmentPoint = DetachmentPoint(cashflowDate);
        cashflow.BeginDetachmentPoint = BeginDetachmentPoint(cashflowDate);
        cashflow.Thickness = Thickness();
        cashflow.BeginThickness = BeginThickness(cashflowDate);
        cashflow.Factor = Factor();
        cashflow.Balance = Balance;
        cashflow.CumWritedown = CumWritedown;
        Cashflows[adjDate] = cashflow;

        // Allocate principal to tranches proportionally
        AllocatePrincipalToTranches(cashflowDate, unshedPrin, schedPrin, beginBal);
    }

    /// <summary>
    /// Allocates principal payments to child tranches proportionally based on balance.
    /// This eliminates the need for TrancheAllocator.AllocatePrincipal for principal distribution.
    /// </summary>
    private void AllocatePrincipalToTranches(DateTime cfDate, double unshedPrin, double schedPrin, double beginBal)
    {
        if (DynamicTranches == null || !DynamicTranches.Any())
            return; // DynamicTranche has null DynamicTranches, so no recursion

        foreach (var dynTran in DynamicTranches)
        {
            double allocPct;
            if (Math.Abs(beginBal) < 0.01)
            {
                // Handle resurrection from zero balance - use original balance ratio
                if (Math.Abs(Tranche.OriginalBalance) < double.Epsilon)
                    continue;
                allocPct = dynTran.Tranche.OriginalBalance / Tranche.OriginalBalance;
            }
            else
            {
                allocPct = dynTran.Balance / beginBal;
            }

            dynTran.Pay(cfDate, unshedPrin * allocPct, schedPrin * allocPct);
        }
    }

    public TrancheCashflow Writeup(DateTime cashflowDate, double writeupAmt)
    {
        if (writeupAmt > CumWritedown + .01)
            Exceptions.PrincipalDistributionException(null, cashflowDate,
                $"Attempting to writeup class by {writeupAmt:#,###} but cumulative writedown is only {CumWritedown:#,###}");

        var adjDate = AdjustedCashflowDate(cashflowDate);

        if (!Cashflows.TryGetValue(adjDate, out var cashflow))
        {
            cashflow = new TrancheCashflow(adjDate, Tranche);
            cashflow.BeginBalance = Balance;

            var prevCf = GetPrevCashflow(cashflowDate);
            if (prevCf != null)
                cashflow.AccumInterestShortfall = prevCf.AccumInterestShortfall;
        }

        SetBalance(Balance + writeupAmt);
        if (RecievesPrincipal())
        {
            cashflow.Writedown -= writeupAmt;
            CumWritedown -= writeupAmt;
        }

        cashflow.CreditSupport = CreditSupport(cashflowDate);
        cashflow.Factor = Factor();
        cashflow.Balance = Balance;
        cashflow.CumWritedown = CumWritedown;
        Cashflows[adjDate] = cashflow;

        // The write-down reached the class's tranches (AllocateWritedownToTranches), and the
        // results report them, so the write-up has to reach them too: each is restored in
        // proportion to what it was written down (graam-harmony#6199 D7).
        AllocateWriteupToTranches(cashflowDate, writeupAmt);
        return cashflow;
    }

    /// <summary>
    ///     Record a loss this class absorbed OUT OF EXCESS SPREAD rather than out of principal.
    ///
    ///     An XS strip has no principal to write down — its balance is the pool notional, reset
    ///     every period — so <see cref="Writedown" /> is never the path that books its loss and
    ///     <see cref="CumWritedown" /> never advanced. The absorption is nevertheless reported as
    ///     a writedown on the period row, which left the one class whose writedown column is the
    ///     whole loss story showing a cumulative of zero in every period.
    ///
    ///     This makes the two columns consistent; it does not settle whether an excess-spread
    ///     absorption belongs in a column called "writedown" at all. It is arguably already
    ///     reflected once, in the reduced <c>cf.Interest</c> the strip releases, and reporting it
    ///     again as a writedown makes <c>TrancheSummaryDto.WritedownPct</c> divide it by a
    ///     pool-sized notional. That predates this method and is tracked as #99. What is not
    ///     arguable is that a cumulative column pinned at zero beside a non-zero period column
    ///     cannot be added up by a reader, so the two move together here exactly as they do in
    ///     <see cref="Writedown" />.
    ///
    ///     Confined to the TRANCHE rows — those are the rows the waterfall response serializes,
    ///     and the CLASS counter is what <c>BaseStructure</c>'s reserve-funded write-up sizes
    ///     its withdrawal against (<c>DealClasses.Where(dc =&gt; dc.CumWritedown &gt; 0)</c>, then
    ///     <c>fundsAccount.Debit(wd.CumWritedown)</c>). An excess-spread absorption is not a
    ///     principal writedown a write-up may reverse, so letting it reach a class counter would
    ///     withdraw reserve against a loss that was never written down. The type check ENFORCES
    ///     that rather than leaving it to the call site: a doc comment is not a constraint.
    /// </summary>
    internal void AbsorbWritedownFromExcessSpread(TrancheCashflow cashflow, double absorbed)
    {
        if (this is not DynamicTranche)
            throw new InvalidOperationException(
                $"Excess-spread absorption must be recorded on a tranche row, not on class "
                + $"{Tranche.TrancheName}: a class counter feeds the reserve-funded write-up.");

        cashflow.Writedown += absorbed;
        CumWritedown += absorbed;
        cashflow.CumWritedown = CumWritedown;
    }

    public TrancheCashflow Writedown(DateTime cashflowDate, double writedownAmt)
    {
        // Reject non-finite input outright — silently clamping NaN/Infinity would
        // corrupt the balance and cascade into every downstream period.
        if (double.IsNaN(writedownAmt) || double.IsInfinity(writedownAmt))
            throw new DealModelingException(Tranche.DealName,
                $"Invalid writedown amount '{writedownAmt}' requested for class {Tranche.TrancheName} on {cashflowDate:MM/dd/yyyy}");

        // A class can only absorb writedowns up to its remaining balance. Any excess
        // (collateral losses exceeding the note, or losses at deal termination once
        // subordinates are already written to zero) is legitimately unabsorbed and is
        // capped here. This previously tripped a Debug.Assert that fail-fasted the
        // entire process on otherwise-valid deals when run as a Debug build.
        var totalWritedown = Math.Min(writedownAmt, Balance);

        var adjDate = AdjustedCashflowDate(cashflowDate);
        var beginBal = Balance;

        if (!Cashflows.TryGetValue(adjDate, out var cashflow))
        {
            cashflow = new TrancheCashflow(adjDate, Tranche);
            cashflow.BeginBalance = Balance;

            var prevCf = GetPrevCashflow(cashflowDate);
            if (prevCf != null)
                cashflow.AccumInterestShortfall = prevCf.AccumInterestShortfall;
        }

        SetBalance(Balance - totalWritedown);
        if (RecievesPrincipal())
        {
            cashflow.Writedown += totalWritedown;
            CumWritedown += totalWritedown;
        }

        cashflow.CreditSupport = CreditSupport(cashflowDate);
        cashflow.Factor = Factor();
        cashflow.Balance = Balance;
        cashflow.CumWritedown = CumWritedown;
        Cashflows[adjDate] = cashflow;

        // Allocate writedown to tranches proportionally
        AllocateWritedownToTranches(cashflowDate, totalWritedown, beginBal);

        return cashflow;
    }

    /// <summary>
    /// Allocates a write-up to child tranches in proportion to what each was written down, so the
    /// write-up reverses the write-down's allocation (graam-harmony#6199 D7).
    /// </summary>
    private void AllocateWriteupToTranches(DateTime cfDate, double writeupAmt)
    {
        if (DynamicTranches == null || !DynamicTranches.Any())
            return; // DynamicTranche has null DynamicTranches, so no recursion

        var written = DynamicTranches.Sum(dt => Math.Max(dt.CumWritedown, 0));
        if (written + .01 < writeupAmt)
            throw new DealModelingException(Tranche.DealName,
                $"Class {Tranche.TrancheName} is written up by {writeupAmt:#,##0.00} and its tranches were " +
                $"written down by {written:#,##0.00}: the class and its tranches are out of sync.");

        foreach (var dynTran in DynamicTranches)
        {
            var share = Math.Max(dynTran.CumWritedown, 0) / written;
            if (writeupAmt * share > 0)
                dynTran.Writeup(cfDate, Math.Min(writeupAmt * share, dynTran.CumWritedown));
        }
    }

    /// <summary>
    /// Allocates writedowns to child tranches proportionally based on balance.
    /// This eliminates the need for TrancheAllocator.AllocatePrincipal for writedown distribution.
    /// </summary>
    private void AllocateWritedownToTranches(DateTime cfDate, double writedownAmt, double beginBal)
    {
        if (DynamicTranches == null || !DynamicTranches.Any())
            return; // DynamicTranche has null DynamicTranches, so no recursion

        foreach (var dynTran in DynamicTranches)
        {
            double allocPct;
            if (Math.Abs(beginBal) < 0.01)
            {
                // Handle zero balance - use original balance ratio
                if (Math.Abs(Tranche.OriginalBalance) < double.Epsilon)
                    continue;
                allocPct = dynTran.Tranche.OriginalBalance / Tranche.OriginalBalance;
            }
            else
            {
                allocPct = dynTran.Balance / beginBal;
            }

            dynTran.Writedown(cfDate, writedownAmt * allocPct);
        }
    }

    public void Lockout(DateTime cashflowDate)
    {
        Lock(cashflowDate, true);
    }

    public void Unlock(DateTime cashflowDate)
    {
        Lock(cashflowDate, false);
    }

    public void SetAccretion(string accretionClass)
    {
        if (DealStructure.PayFromEnum != PayFromEnum.Accrual)
            throw new DealModelingException(Tranche.DealName,
                $"Unable to set accretion class to {accretionClass}. Accretion classes can only be set for accrual. Class {Tranche.TrancheName} is a {DealStructure.PayFromEnum}");

        DynAcrretionClass = DynamicGroup.ClassByName(accretionClass);

        if (DynAcrretionClass == null)
            throw new DealModelingException(Tranche.DealName,
                $"Unable to set accretion class to {accretionClass} because it does not exist!");

        DynAcrretionClass.DynAccrualClass = this;
    }

    /// <summary>
    ///     Specifies to set accrual class to payment phase. During payment phase the Z will start to recieve pricinpal and
    ///     will stop accruing
    /// </summary>
    public void SetPaymentPhase(bool paymentPhase)
    {
        IsInPaymentPhase = paymentPhase;
    }

    public void Lock(DateTime cashflowDate, bool lockedOut)
    {
        var adjDate = AdjustedCashflowDate(cashflowDate);
        if (!Cashflows.TryGetValue(adjDate, out var cashflow))
        {
            cashflow = new TrancheCashflow(adjDate, Tranche);
            cashflow.BeginBalance = Balance;
            cashflow.Balance = Balance;

            var prevCf = GetPrevCashflow(cashflowDate);
            if (prevCf != null)
                cashflow.AccumInterestShortfall = prevCf.AccumInterestShortfall;
        }

        cashflow.IsLockedOut = lockedOut;
        Cashflows[adjDate] = cashflow;
    }

    public void StartTrans(DateTime cfDate)
    {
        if (_transCf != null)
            return;

        var cf = GetCashflow(cfDate);
        if (Math.Abs(Balance - cf.Balance) >= .001)
            throw new DealModelingException(Tranche.DealName,
                $"Class {Tranche.TrancheName} live balance {Balance:#,##0.##} is out of sync with its cashflow balance {cf.Balance:#,##0.##} on {cfDate:MM/dd/yyyy}");
        _transCf = cf.Copy();
    }

    public void CommitTrans()
    {
        _transCf = null;
    }

    public void Rollback()
    {
        if (_transCf == null)
            throw new ArgumentException("No transaction to roll back");

        Cashflows[_transCf.CashflowDate] = _transCf;
        SetBalance(_transCf.Balance);
        _transCf = null;
    }

    public virtual double Factor()
    {
        return Balance / Tranche.OriginalBalance;
    }

    public virtual double CreditSupport(DateTime cashflowDate)
    {
        return CreditSupport();
    }

    public virtual double DetachmentPoint(DateTime cashflowDate)
    {
        return DetachmentPoint();
    }

    public virtual double CreditSupport()
    {
        var bal = DynamicGroup.Balance();
        return bal > 0 ? SubordinateBalance() / bal : 0;
    }

    public virtual double SubordinateBalance()
    {
        var subordinateBalance = DynamicGroup.SubordinateClasses(Tranche).Sum(dc => dc.Balance);
        var groupBal = DynamicGroup.Balance();
        if (groupBal > 0)
            return subordinateBalance;
        return 0;
    }

    public virtual double BeginCreditSupport(DateTime cfDate)
    {
        var subordinateBalance =
            DynamicGroup.SubordinateClasses(Tranche).Sum(dc => dc.GetCashflow(cfDate).BeginBalance);
        // A class outstanding after its group's classes are paid (an MX class over two groups' classes, one paid
        // off first) has no support from a group that holds nothing: 0, not 0/0.
        var total = DynamicGroup.DealClasses.Sum(dc => dc.GetCashflow(cfDate).BeginBalance);
        return total > 0 ? subordinateBalance / total : 0;
    }

    public virtual double Thickness()
    {
        if (DealStructure == null)
            return 0;
        double balance;
        if (DealStructure.ExchangableTranche != null)
        {
            var exchClasses = DynamicGroup.ClassesByNameOrTag(DealStructure.ExchangableTranche)
                .Select(dc => dc.DealStructure.SubordinationOrder).Distinct().ToList();
            balance = DynamicGroup.DealClasses.Where(dc => exchClasses.Contains(dc.DealStructure.SubordinationOrder))
                .Sum(dc => dc.Balance);
        }
        else
        {
            balance = DynamicGroup.DealClasses
                .Where(dc => dc.DealStructure.SubordinationOrder == DealStructure.SubordinationOrder)
                .Sum(dc => dc.Balance);
        }

        var thickness = balance / DynamicGroup.Balance();

        return thickness;
    }

    public virtual double BeginThickness(DateTime cfDate)
    {
        if (DealStructure == null)
            return 0;
        double beginBalance;
        if (DealStructure.ExchangableTranche != null)
        {
            var exchClasses = DynamicGroup.ClassesByNameOrTag(DealStructure.ExchangableTranche)
                .Select(dc => dc.DealStructure.SubordinationOrder).Distinct().ToList();
            beginBalance = DynamicGroup.DealClasses
                .Where(dc => exchClasses.Contains(dc.DealStructure.SubordinationOrder))
                .Sum(dc => dc.GetCashflow(cfDate).BeginBalance);
        }
        else
        {
            beginBalance = DynamicGroup.DealClasses
                .Where(dc => dc.DealStructure.SubordinationOrder == DealStructure.SubordinationOrder)
                .Sum(dc => dc.GetCashflow(cfDate).BeginBalance);
        }

        var thickness = beginBalance / DynamicGroup.DealClasses.Sum(dc => dc.GetCashflow(cfDate).BeginBalance);

        return thickness;
    }


    public virtual double DetachmentPoint()
    {
        return CreditSupport() + Thickness();
    }

    public virtual double BeginDetachmentPoint(DateTime cfDate)
    {
        return BeginCreditSupport(cfDate) + BeginThickness(cfDate);
    }

    public override string ToString()
    {
        return $"{Tranche} - Balance:{Balance:#,###}";
    }

    public bool IsExchangable()
    {
        return Tranche.TrancheTypeEnum == TrancheTypeEnum.Exchanged || DealStructure.ExchangableTranche != null;
    }

    public bool IsProRata()
    {
        return DealStructure.PayFromEnum == PayFromEnum.ProRata;
    }

    internal void SetBalance(double balance)
    {
        Balance = balance;
        if (Balance < .01)
            Balance = 0;
    }

    public virtual DateTime AdjustedCashflowDate(DateTime cashflowDate)
    {
        return cashflowDate;
    }

    public virtual bool RecievesPrincipal()
    {
        return true;
    }

    public void AddShortfallInterestSupport(string className)
    {
        ShortfallInterestSupport.Add(className);
    }

    public void ClearShortfallInterestSupport()
    {
        ShortfallInterestSupport.Clear();
    }
}
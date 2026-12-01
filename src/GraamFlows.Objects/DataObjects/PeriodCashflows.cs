namespace GraamFlows.Objects.DataObjects;

public class PeriodCashflows
{
    public PeriodCashflows()
    {
    }

    private PeriodCashflows(DateTime cashflowDate, double scheduledPrincipal, double balance,
        double unscheduledPrincipal, double interest, double netInterest, double serviceFee,
        double wac, double netWac, double wam, double wala, double effectiveWac, double beginBalance,
        double defaultedPrincipal, double recoveryPrincipal, double vpr, double cdr, double sev, double dq,
        string groupNum,
        double cumDefaultedPrincipal, double cumDefaultedPrincipalPct, double cumCollateralLoss,
        double cumCollateralLossPct, double collateralLoss,
        double delinqBalance, double unAdvancedPrincipal, double unAdvancedInterest, double advancedPrincipal,
        double advancedInterest, double expenses,
        double accumForbearance, double forbearanceRecovery, double forbearanceLiquidated,
        double forbearanceUnscheduled)
    {
        CashflowDate = cashflowDate;
        ScheduledPrincipal = scheduledPrincipal;
        Balance = balance;
        UnscheduledPrincipal = unscheduledPrincipal;
        Interest = interest;
        NetInterest = netInterest;
        ServiceFee = serviceFee;
        WAC = wac;
        NetWac = netWac;
        WAM = wam;
        WALA = wala;
        EffectiveWac = effectiveWac;
        BeginBalance = beginBalance;
        DefaultedPrincipal = defaultedPrincipal;
        RecoveryPrincipal = recoveryPrincipal;
        VPR = vpr;
        CDR = cdr;
        SEV = sev;
        DQ = dq;
        GroupNum = groupNum;
        CumDefaultedPrincipal = cumDefaultedPrincipal;
        CumDefaultedPrincipalPct = cumDefaultedPrincipalPct;
        CumCollateralLoss = cumCollateralLoss;
        CumCollateralLossPct = cumCollateralLossPct;
        CollateralLoss = collateralLoss;
        DelinqBalance = delinqBalance;
        UnAdvancedPrincipal = unAdvancedPrincipal;
        UnAdvancedInterest = unAdvancedInterest;
        AdvancedPrincipal = advancedPrincipal;
        AdvancedInterest = advancedInterest;
        Expenses = expenses;
        AccumForbearance = accumForbearance;
        ForbearanceRecovery = forbearanceRecovery;
        ForbearanceLiquidated = forbearanceLiquidated;
        ForbearanceUnscheduled = forbearanceUnscheduled;
    }

    public DateTime CashflowDate { get; set; }

    /// <summary>
    ///     Each subgroup's principal this period, when the collateral was stated by subgroup
    ///     (<see cref="SubgroupPrincipal" />); null otherwise.
    /// </summary>
    public Dictionary<string, SubgroupPrincipal>? Subgroups { get; set; }

    /// <summary>
    ///     Every subgroup the group's collateral states in any period of the run (shared by its
    ///     periods): a subgroup in it with no row this period was paid off; one not in it has no
    ///     collateral.
    /// </summary>
    public IReadOnlySet<string>? StatedSubgroups { get; set; }
    public double ScheduledPrincipal { get; set; }
    public double Balance { get; set; }
    public double UnscheduledPrincipal { get; set; }
    public double Interest { get; set; }
    public double NetInterest { get; set; }
    public double ServiceFee { get; set; }
    public double WAC { get; set; }
    public double NetWac { get; set; }
    public double WAM { get; set; }
    public double WALA { get; set; }
    public double EffectiveWac { get; set; }
    public double BeginBalance { get; set; }
    public double DefaultedPrincipal { get; set; }
    public double RecoveryPrincipal { get; set; }
    public double DelinqBalance { get; set; }
    public double UnAdvancedPrincipal { get; set; }
    public double UnAdvancedInterest { get; set; }
    public double AdvancedPrincipal { get; set; }
    public double AdvancedInterest { get; set; }
    public double VPR { get; set; }
    public double CDR { get; set; }
    public double SEV { get; set; }
    public double DQ { get; set; }
    public string GroupNum { get; set; }
    public double CumDefaultedPrincipal { get; set; }
    public double CumDefaultedPrincipalPct { get; set; }
    public double CumCollateralLoss { get; set; }
    public double CumCollateralLossPct { get; set; }
    public double CollateralLoss { get; set; }
    public double Expenses { get; set; }
    public double AccumForbearance { get; set; }
    public double ForbearanceRecovery { get; set; }
    public double ForbearanceLiquidated { get; set; }
    public double ForbearanceUnscheduled { get; set; }

    /// <summary>
    ///     The period's Modification Loss Amount — the net reduction in interest the collateral
    ///     accrues because Reference Obligations were modified (agency CRT: the aggregate
    ///     Modification Shortfall over the aggregate Modification Excess for the Payment Date).
    ///
    ///     Its own channel, deliberately NOT folded into <see cref="DefaultedPrincipal" />. A
    ///     modification is not a default: it runs a DIFFERENT allocation ladder from the Tranche
    ///     Write-down Priority (see MODIFICATION_LOSS in ComposableStructure), and
    ///     <see cref="CollateralCashflows.ComputeAggregates" /> derives CDR, SEV, CollateralLoss
    ///     and both cumulative-loss series from DefaultedPrincipal — so a modification routed
    ///     through that field reports as collateral default experience it is not.
    /// </summary>
    public double ModificationLoss { get; set; }

    /// <summary>
    ///     Prepayment penalties the borrowers paid this period: each asset's voluntary prepayment
    ///     times its <see cref="IAsset.PrepaymentPenalties" /> percent. Its own channel, NOT in
    ///     <see cref="Interest" /> or <see cref="TotalCashflow" />: folded into the pool's interest the
    ///     INTEREST step would pay it to every class by its coupon, where a document allocates it
    ///     (a PREPAYMENT_PENALTY step, in ComposableStructure). Zero for an asset with no schedule.
    /// </summary>
    public double PrepaymentPenalty { get; set; }

    /// <summary>
    ///     Recovery proceeds the reinvestment loop SPENT on new collateral this period
    ///     (graam-harmony#5596). The loop subtracts that cash from <see cref="RecoveryPrincipal" />
    ///     — correctly, because spent cash must not also be distributed — but recovered cash that
    ///     bought collateral was not LOST: it kept the pool at par. Loss is therefore
    ///     <c>DefaultedPrincipal − (RecoveryPrincipal + ReinvestedRecoveryPrincipal)</c>. Without it,
    ///     a reinvesting run booked every reinvested recovery as a loss and wrote the notes down
    ///     by ~2.7x the economic loss. Zero on any run that does not reinvest.
    /// </summary>
    public double ReinvestedRecoveryPrincipal { get; set; }

    /// <summary>
    ///     The period's change in defaulted principal awaiting liquidation: plus what defaulted this
    ///     period and is liquidated in a later one, minus what defaulted earlier and is liquidated in
    ///     this one. Zero with no recovery lag. A defaulted loan leaves the performing
    ///     <see cref="Balance" /> the month it defaults, but its loss is realized only when it is
    ///     liquidated (the period its recovery arrives): until then it is still the trust's, and the
    ///     notes do not stand above the pool by it. Additive like every other flow, so a merge or an
    ///     aggregate that misses it reads as liquidated on default, the behaviour before it existed.
    /// </summary>
    public double PendingLiquidationChange { get; set; }

    /// <summary>
    ///     Defaulted principal whose loan is liquidated this period: the principal a realized loss
    ///     is struck on. Equal to <see cref="DefaultedPrincipal" /> with no recovery lag.
    /// </summary>
    public double LiquidatedPrincipal => DefaultedPrincipal - PendingLiquidationChange;

    /// <summary>
    ///     Defaulted principal awaiting liquidation at the end of the period: the running sum of
    ///     <see cref="PendingLiquidationChange" /> for the group, set by the waterfall as it walks
    ///     the periods. Not a flow, so <see cref="Add" /> does not sum it.
    /// </summary>
    public double PendingLiquidationBalance { get; set; }

    /// <summary>
    ///     Face of collateral bought on this date with cash diverted from interest (an interest
    ///     diversion cure), already included in <see cref="Balance" />. Carried so the diversion
    ///     test can measure the ratio BEFORE its own cure. Zero otherwise.
    /// </summary>
    public double AdditionalPurchaseFace { get; set; }

    /// <summary>
    ///     Face of collateral bought on this date from principal proceeds, less the cash it cost
    ///     (the purchase discount), already included in <see cref="Balance" />. A coverage test is
    ///     measured on the Determination Date, before the Payment Date buys: the proceeds count as
    ///     the cash they are, not the face they will buy. Zero otherwise.
    /// </summary>
    public double PurchaseDiscount { get; set; }

    public double TotalCashflow()
    {
        return ScheduledPrincipal + UnscheduledPrincipal + Interest + RecoveryPrincipal + ForbearanceRecovery +
               ForbearanceUnscheduled;
    }

    public void DebitPrin(double prin)
    {
        if (Math.Abs(prin) < .001)
            return;

        var totalPrin = ScheduledPrincipal + UnscheduledPrincipal;
        if (Math.Abs(totalPrin) < .001)
            return;

        UnscheduledPrincipal -= UnscheduledPrincipal / totalPrin * prin;
        ScheduledPrincipal -= ScheduledPrincipal / totalPrin * prin;
    }

    /// <summary>
    ///     How many collateral months this period spends: 1 for a period distributed on its own
    ///     date, more when earlier months were folded or held into it (a multi-month first
    ///     Collection Period, or the months between a quarterly deal's Payment Dates). Read by
    ///     formulas as <c>period_months</c>, so a fee stated per annum and "prorated for the
    ///     related Interest Accrual Period" can be charged for the whole period it covers.
    ///     Not summed by <see cref="Add" />: the period it is folded INTO sets it.
    /// </summary>
    public int CollateralMonths { get; set; } = 1;

    /// <summary>
    ///     The Fee Basis Amount at the beginning of this distribution's Collection Period: the
    ///     collateral principal on hand when the period opens — the pool plus the previous period's
    ///     principal collections, still awaiting their Payment Date — i.e. the previous period's
    ///     opening balance less its net losses; for the first distribution, its period's opening
    ///     balance. Read by formulas as <c>fee_basis</c>. Null outside a waterfall run.
    /// </summary>
    public double? FeeBasis { get; set; }

    /// <summary>
    ///     The distribution's Interest Accrual Period as a 30/360 year fraction: from the previous
    ///     distribution (the notes' settlement date for the first) to this one. Read by formulas as
    ///     <c>period_years_30360</c>, for a fee stated per annum on a 360-day year of 30-day months
    ///     and prorated for the Interest Accrual Period. Null outside a waterfall run.
    /// </summary>
    public double? PeriodYears30360 { get; set; }

    /// <summary>
    ///     Interest the trust held back from the classes this period, which the pool's rate does not
    ///     show: appraisal reductions, special servicing and workout fees (a trustee's printed interest
    ///     shortfalls; negative for what it paid back). It leaves the funds the waterfall distributes
    ///     and leaves <see cref="NetInterest" />, the rate a WAC class accrues at, alone: taken out of
    ///     NetInterest it would cut every WAC class's coupon too. Zero outside a replay of filed months.
    /// </summary>
    public double InterestWithheld { get; set; }

    /// <summary>
    ///     The interest an accreting asset (a reverse mortgage participation) accrued and added to its
    ///     balance in the period; it is in no cash field. Null for any other collateral.
    /// </summary>
    public double? AccruedInterest { get; set; }

    public PeriodCashflows Clone()
    {
        var clone = new PeriodCashflows(CashflowDate, ScheduledPrincipal, Balance, UnscheduledPrincipal, Interest,
            NetInterest, ServiceFee, WAC, NetWac, WAM, WALA, EffectiveWac, BeginBalance,
            DefaultedPrincipal, RecoveryPrincipal, VPR, CDR, SEV, DQ, GroupNum, CumDefaultedPrincipal,
            CumDefaultedPrincipalPct, CumCollateralLoss, CumCollateralLossPct, CollateralLoss,
            DelinqBalance, UnAdvancedPrincipal, UnAdvancedInterest, AdvancedPrincipal, AdvancedInterest, Expenses,
            AccumForbearance, ForbearanceRecovery, ForbearanceLiquidated, ForbearanceUnscheduled);
        // Set outside the positional ctor rather than as a 36th argument: every existing caller
        // of that ctor is this method, and a clone that silently dropped the field would take
        // the whole modification axis out of any path that clones a period (the deferred
        // termination fold does).
        clone.ModificationLoss = ModificationLoss;
        clone.PrepaymentPenalty = PrepaymentPenalty;
        clone.CollateralMonths = CollateralMonths;
        clone.FeeBasis = FeeBasis;
        clone.PeriodYears30360 = PeriodYears30360;
        clone.InterestWithheld = InterestWithheld;
        clone.AccruedInterest = AccruedInterest;
        clone.ReinvestedRecoveryPrincipal = ReinvestedRecoveryPrincipal;
        clone.PendingLiquidationChange = PendingLiquidationChange;
        clone.PendingLiquidationBalance = PendingLiquidationBalance;
        clone.AdditionalPurchaseFace = AdditionalPurchaseFace;
        clone.PurchaseDiscount = PurchaseDiscount;
        clone.Subgroups = SubgroupPrincipal.CloneMap(Subgroups);
        clone.StatedSubgroups = StatedSubgroups;
        return clone;
    }

    public void Add(PeriodCashflows periodCf)
    {
        // A later period folded into this one: its principal adds, the begin balance stays this one's.
        Subgroups = SubgroupPrincipal.Merge(Subgroups, periodCf.Subgroups, sameDate: false);
        ScheduledPrincipal += periodCf.ScheduledPrincipal;
        UnscheduledPrincipal += periodCf.UnscheduledPrincipal;
        Interest += periodCf.Interest;
        if (AccruedInterest != null || periodCf.AccruedInterest != null)
            AccruedInterest = (AccruedInterest ?? 0) + (periodCf.AccruedInterest ?? 0);
        NetInterest += periodCf.NetInterest;
        RecoveryPrincipal += periodCf.RecoveryPrincipal;
        ForbearanceRecovery += periodCf.ForbearanceRecovery;
        ForbearanceUnscheduled += periodCf.ForbearanceUnscheduled;
        DefaultedPrincipal += periodCf.DefaultedPrincipal;
        ServiceFee += periodCf.ServiceFee;
        CollateralLoss += periodCf.CollateralLoss;
        Expenses += periodCf.Expenses;
        ModificationLoss += periodCf.ModificationLoss;
        PrepaymentPenalty += periodCf.PrepaymentPenalty;
        ReinvestedRecoveryPrincipal += periodCf.ReinvestedRecoveryPrincipal;
        PendingLiquidationChange += periodCf.PendingLiquidationChange;
        AdditionalPurchaseFace += periodCf.AdditionalPurchaseFace;
        PurchaseDiscount += periodCf.PurchaseDiscount;
    }
}
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.Util;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.RulesEngine;
using GraamFlows.Util;
using GraamFlows.Util.Calender;
using GraamFlows.Util.Calender.DayCounters;
using GraamFlows.Util.Finance;

namespace GraamFlows.Waterfall.MarketTranche;

public class DynamicTranche : DynamicClass
{
    /// <summary>
    ///     Set by RulesHost
    /// </summary>
    public bool IsInterest = false;

    public DynamicTranche(IFormulaExecutor formulaExecutor, DynamicGroup dynamicGroup, ITranche tranche,
        DateTime settleDate) : base(dynamicGroup, tranche)
    {
        FormulaExecutor = formulaExecutor;
        Calendar = Tranche.GetCalendar();
        DayCounter = Tranche.GetDayCounter();
        SettleDate = settleDate;
    }

    public Calendar Calendar { get; }
    public DayCounter DayCounter { get; }
    public DateTime SettleDate { get; }
    public DynamicClass ClassReference { get; set; }
    public IFormulaExecutor FormulaExecutor { get; }

    public virtual void PayInterest(TrancheCashflow trancheCashflow, IRateProvider rateProvider,
        IAssumptionMill assumps, IEnumerable<DynamicTranche> allTranches)
    {
        // get days from last accrual period
        var frac = YearFraction(trancheCashflow.CashflowDate);
        var balance = TrancheBalance(trancheCashflow);
        trancheCashflow.ResetSlope = ResetSlope();
        trancheCashflow.AccrualDays = AccuralDays(trancheCashflow.CashflowDate);
        var coupon = Coupon(rateProvider, trancheCashflow.CashflowDate, allTranches);
        if (IsInterest)
        {
            var interest = coupon;
            var effCoupon = interest / (balance * .01 * frac);
            if (double.IsNaN(effCoupon) || double.IsInfinity(effCoupon))
                effCoupon = 0;
            trancheCashflow.Interest = interest;
            trancheCashflow.Coupon = effCoupon;
            trancheCashflow.EffectiveCoupon = effCoupon;
            return;
        }

        trancheCashflow.Coupon = coupon;
        trancheCashflow.EffectiveCoupon = coupon;
        trancheCashflow.Interest = balance * coupon * .01 * frac;
        trancheCashflow.Interest += trancheCashflow.InterestShortfallPayback;

        if (Tranche.CouponTypeEnum == CouponType.Floating)
        {
            trancheCashflow.IndexValue =
                rateProvider.GetRate(FloaterIndex(), trancheCashflow.CashflowDate) * ResetSlope();
            trancheCashflow.FloaterIndex = FloaterIndex().ToString();
            trancheCashflow.FloaterMargin = FloaterSpread();
        }
    }

    public virtual void PayInterest(TrancheCashflow trancheCashflow, IRateProvider rateProvider,
        IAssumptionMill assumps, IEnumerable<DynamicTranche> allTranches, double interest)
    {
        // get days from last accrual period
        var frac = YearFraction(trancheCashflow.CashflowDate);
        var balance = TrancheBalance(trancheCashflow);
        trancheCashflow.ResetSlope = ResetSlope();
        trancheCashflow.AccrualDays = AccuralDays(trancheCashflow.CashflowDate);
        var coupon = Coupon(rateProvider, trancheCashflow.CashflowDate, allTranches);
        trancheCashflow.Coupon = coupon;
        var effCoupon = interest / (balance * .01 * frac);
        // Guard a zero/near-zero face (IO notional before it's set, paid-off
        // tranche) — interest / 0 is Infinity/NaN, reported as an effective coupon of 0.
        if (double.IsNaN(effCoupon) || double.IsInfinity(effCoupon))
            effCoupon = 0;
        trancheCashflow.EffectiveCoupon = effCoupon;
        trancheCashflow.Interest = interest;
        trancheCashflow.Interest += trancheCashflow.InterestShortfallPayback;

        if (Tranche.CouponTypeEnum == CouponType.ExcessInterest ||
            Tranche.CouponTypeEnum == CouponType.Residual)
        {
            // Non-coupon-bearing strips (XS sweep / R residual): no stated coupon due, so
            // never accrue an interest shortfall against a phantom expected coupon.
            trancheCashflow.Coupon = effCoupon;
            trancheCashflow.EffectiveCoupon = effCoupon;
        }
        else
        {
            // Net of any Modification Loss Amount allocated against this period's Interest
            // Accrual Amount. That allocation permanently reduces what is DUE, so the unpaid
            // remainder must be measured against the reduced amount — booking it against the
            // gross coupon would record the modification as a shortfall the deal still owes and
            // repay it out of ordinary interest on a later Payment Date, turning a loss into a
            // timing difference. A Modification Loss Amount is reversed only by a Modification
            // Gain Amount, down its own priority list.
            var expectedInterest = DynamicClass.NetOfModification(balance * coupon * .01 * frac,
                trancheCashflow);
            trancheCashflow.InterestShortfall = Math.Max(0, expectedInterest - interest);
            // ...and book the REPAYMENT. `DynamicClass.PayInterest` / `InterestDue` size this
            // class's ask as `this period's accrual + AccumInterestShortfall`, so anything paid
            // ABOVE the accrual is by construction a repayment of the carried shortfall and has
            // to reduce it. Booking only the new shortfall left the accumulator monotonically
            // rising: it was paid out in full every period and never fell, so a shortfall was
            // repaid again and again out of the cash below it (#4860).
            //
            // The sharpest case is a class written down to its FULL face — accrual 0, balance 0,
            // and a frozen accumulator it keeps drawing forever. Measured on AMMC CLO 33: class
            // C took 9,445,414 over 51 periods on a zero balance and D1 931,220, together 13% of
            // the deal's interest going to classes that no longer existed.
            //
            // Clamped to the accumulator so it cannot go negative, which would turn an
            // overpayment into a phantom credit the class draws on later.
            var shortfallRepaid = Math.Min(
                Math.Max(0, interest - expectedInterest), trancheCashflow.AccumInterestShortfall);
            trancheCashflow.AccumInterestShortfall +=
                trancheCashflow.InterestShortfall - shortfallRepaid;
        }

        if (Tranche.CouponTypeEnum == CouponType.Floating)
        {
            trancheCashflow.IndexValue = rateProvider.GetRate(FloaterIndex(), trancheCashflow.CashflowDate);
            trancheCashflow.FloaterIndex = FloaterIndex().ToString();
            trancheCashflow.FloaterMargin = FloaterSpread();
        }
    }

    /// <summary>
    ///     Book a period's coupon accrual for a class that receives NOTHING.
    ///
    ///     The five-argument <see cref="PayInterest(TrancheCashflow,IRateProvider,IAssumptionMill,IEnumerable{DynamicTranche},double)" />
    ///     is the only place an interest shortfall is recorded, and the interest sweep
    ///     skips that call entirely when no funds reach the class. A class paid a
    ///     PARTIAL coupon therefore booked its shortfall while a class paid nothing
    ///     booked none, and its row kept the <see cref="TrancheCashflow" /> defaults:
    ///     Coupon 0, InterestShortfall 0, AccumInterestShortfall frozen at the carried
    ///     forward value while the class was still outstanding and unpaid (#58).
    ///     Whether an unpaid coupon is recorded must not depend on whether a dollar
    ///     happened to arrive.
    ///
    ///     Cash-neutral by construction: this pays nothing and consumes nothing. It
    ///     only stamps the row's stated coupon and accrues the full period's interest
    ///     as shortfall.
    ///
    ///     Nothing is written when the accrual is zero, so a retired (zero-face) class
    ///     is left exactly as it was. ExcessInterest (XS) and Residual (R) strips have
    ///     no stated coupon due and never accrue — the same carve-out the paid path
    ///     applies.
    /// </summary>
    public virtual void AccrueUnpaidInterest(TrancheCashflow trancheCashflow, IRateProvider rateProvider,
        IEnumerable<DynamicTranche> allTranches)
    {
        if (Tranche.CouponTypeEnum == CouponType.ExcessInterest ||
            Tranche.CouponTypeEnum == CouponType.Residual)
            return;

        var frac = YearFraction(trancheCashflow.CashflowDate);
        var balance = TrancheBalance(trancheCashflow);
        var coupon = Coupon(rateProvider, trancheCashflow.CashflowDate, allTranches);

        // IsInterest classes carry a dollar amount out of Coupon(), not a rate —
        // mirror the accrual the paid path uses for each shape.
        var accrual = IsInterest ? coupon : balance * coupon * .01 * frac;
        // Same netting as the paid path: only the part of the coupon the modification did NOT
        // extinguish is a shortfall the deal still owes.
        accrual = NetOfModification(accrual, trancheCashflow);
        if (accrual <= 0)
            return;

        trancheCashflow.ResetSlope = ResetSlope();
        trancheCashflow.AccrualDays = AccuralDays(trancheCashflow.CashflowDate);
        trancheCashflow.Coupon = IsInterest ? 0 : coupon;
        trancheCashflow.EffectiveCoupon = 0;
        trancheCashflow.InterestShortfall = accrual;
        trancheCashflow.AccumInterestShortfall += accrual;

        if (Tranche.CouponTypeEnum == CouponType.Floating)
        {
            trancheCashflow.IndexValue = rateProvider.GetRate(FloaterIndex(), trancheCashflow.CashflowDate);
            trancheCashflow.FloaterIndex = FloaterIndex().ToString();
            trancheCashflow.FloaterMargin = FloaterSpread();
        }
    }

    public virtual void PaybackInterestShortfall(TrancheCashflow trancheCashflow, double interestShortfallPayback)
    {
        var balance = TrancheBalance(trancheCashflow);
        var frac = YearFraction(trancheCashflow.CashflowDate);
        trancheCashflow.Interest += interestShortfallPayback;
        trancheCashflow.InterestShortfallPayback += interestShortfallPayback;
        trancheCashflow.AccumInterestShortfall -= interestShortfallPayback;
        var effCoupon = trancheCashflow.Interest / (balance * .01 * frac);
        // A class written down to zero can still be owed a shortfall (termination pays it) —
        // interest / 0 is Infinity, which does not serialize.
        if (double.IsNaN(effCoupon) || double.IsInfinity(effCoupon))
            effCoupon = 0;
        trancheCashflow.EffectiveCoupon = effCoupon;
    }

    public virtual double Interest(TrancheCashflow trancheCashflow, IRateProvider rateProvider,
        IEnumerable<DynamicTranche> allTranches)
    {
        var coupon = Coupon(rateProvider, trancheCashflow.CashflowDate, allTranches);
        var balance = TrancheBalance(trancheCashflow);
        var frac = YearFraction(trancheCashflow.CashflowDate);
        var interest = balance * coupon * .01 * frac;
        return interest;
    }

    public double Coupon(IRateProvider rateProvider, DateTime cfDate, IEnumerable<DynamicTranche> allTranches)
    {
        double coupon;
        if (Tranche.CouponTypeEnum == CouponType.Fixed)
        {
            coupon = Tranche.FixedCoupon;
        }
        else if (Tranche.CouponTypeEnum == CouponType.Floating)
        {
            var floaterIndex = FloaterIndex();
            var index = rateProvider.GetRate(floaterIndex, cfDate);
            var margin = FloaterSpread();
            coupon = margin + index * ResetSlope();

            if (Tranche.Cap > 0)
                coupon = Math.Min(Tranche.Cap, coupon);

            coupon = Math.Max(Tranche.Floor, coupon);
        }
        else if (Tranche.CouponTypeEnum == CouponType.None)
        {
            coupon = 0;
        }
        else if (Tranche.CouponTypeEnum == CouponType.TrancheWac)
        {
            var allTransList = allTranches.ToList();
            var wacTranches = ParseCouponFormula(Tranche.CouponFormula, allTransList)
                .Where(wc => wc.Cashflows.ContainsKey(cfDate)).ToList();
            var product = wacTranches.Sum(wacTran =>
                wacTran.Cashflows[cfDate].BeginBalance * wacTran.Cashflows[cfDate].Coupon);
            var totalBal = wacTranches.Sum(wacTran => wacTran.Cashflows[cfDate].BeginBalance);
            var wac = product / totalBal;
            if (double.IsNaN(wac))
                wac = 0;
            coupon = wac;
        }
        else if (Tranche.CouponTypeEnum == CouponType.Formula)
        {
            FormulaExecutor.ResetTrancheFormulas(this, rateProvider, cfDate, allTranches);
            var functionName = RulesBuilder.GetTrancheCpnFormulaName(Tranche);
            coupon = FormulaExecutor.EvaluateDouble(functionName);
        }
        else if (Tranche.CouponTypeEnum == CouponType.ExcessInterest ||
                 Tranche.CouponTypeEnum == CouponType.Residual)
        {
            // Neither the excess-spread strip (XS) nor the REMIC residual (R) carries a
            // stated coupon: XS sweeps whatever interest is left; R is the non-economic
            // catch-all. Both resolve to a 0 rate here.
            coupon = 0;
        }
        else
        {
            throw new DealModelingException(Tranche.DealName,
                $"Coupon type {Tranche.CouponTypeEnum} for {Tranche.TrancheName} is unknown!");
        }

        return coupon;
    }

    public virtual IList<DynamicTranche> ParseCouponFormula(string couponFormula,
        IEnumerable<DynamicTranche> allTranches)
    {
        var tranches = couponFormula.Split(',').Select(t => t.Trim()).Distinct().ToList();
        var results = allTranches.Where(tran => tranches.Contains(tran.Tranche.TrancheName)).ToList();
        if (tranches.Count != results.Count)
            throw new DealModelingException(Tranche.DealName,
                $"Tranche {Tranche.TrancheName} has a WAC formula {couponFormula} but one of the tranches do not exist!");
        return results;
    }

    public override DateTime AdjustedCashflowDate(DateTime cashflowDate)
    {
        return AdjustCashflowDate(cashflowDate, Calendar, Tranche.BusinessDayConvention, DayCounter, Tranche.PayDay,
            Tranche.FirstPayDate);
    }

    public static DateTime AdjustCashflowDate(DateTime cashflowDate, Calendar calendar, string businessDayConv,
        DayCounter dayCounter, int payDay, DateTime firstPayDate)
    {
        DateTime adjCashflowDate;
        var c = CalendarFactory.GetBusinessDayConvention(businessDayConv);

        // interest always accrues the same for 30/360
        if (dayCounter is Thirty360Us || dayCounter is Thirty360E)
            adjCashflowDate = new DateTime(cashflowDate.Year, cashflowDate.Month, payDay);
        else
            adjCashflowDate = calendar.Adjust(cashflowDate, payDay, c);

        if (adjCashflowDate < firstPayDate)
            adjCashflowDate = firstPayDate;
        return adjCashflowDate;
    }

    public virtual int AccuralDays(DateTime cashflowDate)
    {
        var prevDate = PreviousPayDate(cashflowDate);
        var accDays = DayCounter.DayCount(prevDate, AccrualEnd(prevDate, cashflowDate));
        return accDays;
    }

    /// <summary>
    ///     The end of the accrual period that starts on <paramref name="start" /> and is paid on
    ///     <paramref name="cashflowDate" />. Every period but the first is counted Payment Date to
    ///     Payment Date, both ends the same delay late. The first starts on the document's own date
    ///     where the class states it, so it ends on the document's too: <c>PayDelay</c> days before the
    ///     Payment Date (June 1 to July 1, paid July 25 with a delay of 24: 30 days, not 54).
    /// </summary>
    private DateTime AccrualEnd(DateTime start, DateTime cashflowDate)
    {
        if (!Tranche.StatesAccrualStart || Tranche.PayDelay <= 0 || start != Tranche.FirstSettleDate)
            return cashflowDate;

        // Back from the Payment Date as scheduled: a holiday moves the payment, not the period.
        var payDay = Math.Min(Tranche.PayDay, DateTime.DaysInMonth(cashflowDate.Year, cashflowDate.Month));
        var end = PayDelay.Before(new DateTime(cashflowDate.Year, cashflowDate.Month, payDay), Tranche.PayDelay, DayCounter);
        if (end <= start)
            throw new DealModelingException(Tranche.DealName,
                $"Tranche {Tranche.TrancheName} states its first accrual period from {start:yyyy-MM-dd}, and its payment " +
                $"on {cashflowDate:yyyy-MM-dd} is for the period that ends {Tranche.PayDelay} days before it, {end:yyyy-MM-dd}. " +
                "firstSettleDate is the date the document's first accrual period begins.");
        return end;
    }

    public virtual DateTime PreviousPayDate(DateTime cashflowDate)
    {
        var busDayConv = CalendarFactory.GetBusinessDayConvention(Tranche.BusinessDayConvention);
        // One distribution period back: a month for a monthly deal, three for a quarterly one.
        // Hard-coded to one month before, so a quarterly note accrued only the period's last month.
        var monthsBack = PayCalendar.MonthsPerPeriod(Tranche.PayFrequency);
        var datePrev = Calendar.AdvanceMonth(cashflowDate, Tranche.PayDay, -monthsBack, busDayConv);
        if (datePrev < Tranche.FirstSettleDate || Tranche.FirstPayDate > datePrev)
            datePrev = Tranche.FirstSettleDate;

        // For 30/360, normalize to PayDay for regular periods.
        // But for the first period (when datePrev == FirstSettleDate and settlement
        // day differs from PayDay), use the actual settlement date to get correct
        // short first-period accrual (e.g., Jan 22 to Feb 15 = 23 days, not 30).
        if (DayCounter is Thirty360Us || DayCounter is Thirty360E)
        {
            if (datePrev == Tranche.FirstSettleDate && datePrev.Day != Tranche.PayDay)
                return datePrev;
            return new DateTime(datePrev.Year, datePrev.Month, Tranche.PayDay);
        }

        return datePrev;
    }

    public virtual double YearFraction(DateTime cashflowDate)
    {
        var datePrev = PreviousPayDate(cashflowDate);
        var frac = DayCounter.YearFraction(datePrev, AccrualEnd(datePrev, cashflowDate));
        return frac;
    }

    /// <summary>
    ///     The year fraction from the end of this note's accrual period to its Payment Date on
    ///     <paramref name="cashflowDate" /> — the part of the next period already run on the day it is
    ///     paid: <c>PayDelay</c> days back from the Payment Date, on the note's own day counter. Zero
    ///     for a note with no delay. Read only by a call that pays the month of redemption.
    /// </summary>
    public virtual double RedemptionMonthYearFraction(DateTime cashflowDate)
    {
        if (Tranche.PayDelay <= 0)
            return 0;
        var payDate = AdjustedCashflowDate(cashflowDate);
        return DayCounter.YearFraction(payDate.AddDays(-Tranche.PayDelay), payDate);
    }

    public virtual double TrancheBalance(TrancheCashflow cashflow)
    {
        return cashflow.BeginBalance;
    }

    public virtual double ResetSlope()
    {
        var resetSlope = Tranche.ResetSlope;
        if (double.IsNaN(resetSlope) || Math.Abs(resetSlope) < double.Epsilon)
            resetSlope = 1;
        return resetSlope;
    }

    public virtual double FloaterSpread()
    {
        return Tranche.FloaterSpread * .01;
    }

    public virtual MarketDataInstEnum FloaterIndex()
    {
        return Tranche.FloaterIndexEnum;
    }

    public override double CreditSupport(DateTime cashflowDate)
    {
        if (cashflowDate == DateTime.MinValue)
            return 0;
        return ClassReference.Cashflows.Single(cf => cf.Key == cashflowDate).Value.CreditSupport;
    }
}
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Util.Calender.DayCounters;
using GraamFlows.Util.MathUtil;
using GraamFlows.Util.Solvers1D;
using GraamFlows.Util.TermStructure;

namespace GraamFlows.Util.Finance;

public class Cashflow
{
    private readonly IMarketRates _marketRates;

    public Cashflow(ICashflowStream cashflowStream, IMarketRates marketRates)
    {
        CashFlowStream = cashflowStream;
        _marketRates = marketRates;
    }

    private ICashflowStream CashFlowStream { get; }

    public double PriceFromSpread(CurveType curveType, double spread = 0)
    {
        var curve = GetCurve(curveType);
        return PriceFromSpread(curve, spread);
    }

    public double PriceFromSpread(string curveName, double spread = 0)
    {
        var curve = GetCurve(curveName);
        return PriceFromSpread(curve, spread);
    }

    public double PriceFromSpread(ITermStructure curve, double spread = 0)
    {
        var s = spread * .0001;
        return NPV(CashFlowStream, cf => curve.GetRate(CashFlowStream.DayCounter, cf.CashflowDate),
            CashFlowStream.SettleDate, s);
    }

    public double SpreadFromPrice(CurveType curveType, double price)
    {
        var curve = GetCurve(curveType);
        return SpreadFromPriceInternal(curve, price);
    }

    public double SpreadFromPrice(string curveType, double price)
    {
        var curve = GetCurve(curveType);
        return SpreadFromPriceInternal(curve, price);
    }

    public double ModifiedDuration(CurveType curveType, double initPrice, double initSpread, double shockSize)
    {
        var curve = GetCurve(curveType);
        return ModifiedDuration(curve, initPrice, initSpread, shockSize);
    }

    public double ModifiedDuration(string curveType, double initPrice, double initSpread, double shockSize)
    {
        var curve = GetCurve(curveType);
        return ModifiedDuration(curve, initPrice, initSpread, shockSize);
    }

    public double ModifiedDuration(ITermStructure curve, double initPrice, double initSpread, double shockSize)
    {
        if (initSpread <= -10000)
            return 0;
        var pxu = PriceFromSpread(curve, initSpread + shockSize / 2);
        var pxd = PriceFromSpread(curve, initSpread - shockSize / 2);
        var dur = (pxd - pxu) / initPrice / (shockSize * .0001);
        return dur;
    }

    private double SpreadFromPriceInternal(ITermStructure termStructure, double price)
    {
        // Check if there are any cashflows after settle date
        var futureCashflows = CashFlowStream.Cashflows
            .Where(cf => cf.CashflowDate >= CashFlowStream.SettleDate && cf.Cashflow > 0)
            .ToList();

        if (!futureCashflows.Any())
        {
            var lastCfDate = CashFlowStream.Cashflows.Any()
                ? CashFlowStream.Cashflows.Max(cf => cf.CashflowDate).ToString("yyyy-MM-dd")
                : "none";
            throw new InvalidOperationException(
                $"No cashflows after settle date {CashFlowStream.SettleDate:yyyy-MM-dd}. " +
                $"Last cashflow date: {lastCfDate}. " +
                $"Adjust settle date to be on or before the first cashflow date.");
        }

        try
        {
            var solver = new Brent();
            solver.SetMaxEvaluations(1000);
            var objFunction = new SimpleRealFunction1D(n =>
            {
                return NPV(CashFlowStream, cf => termStructure.GetRate(CashFlowStream.DayCounter, cf.CashflowDate),
                    CashFlowStream.SettleDate, n) - price;
            });
            var spread = solver.Solve(objFunction, .0000001, .10, -1, 10);
            return spread * 10000;
        }
        catch (Exception)
        {
            return -10000;
        }
    }

    private ITermStructure GetCurve(CurveType curveType)
    {
        if (curveType == CurveType.DiscountMargin)
        {
            var rates = CashFlowStream.Cashflows.Select(cf => new InterestRate(
                CashFlowStream.DayCounter.YearFraction(CashFlowStream.SettleDate, cf.CashflowDate), cf.IndexValue * .01,
                CashFlowStream.DayCounter, CompoundingTypeEnum.Simple /*Simple compounding for DM calc*/,
                CashFlowStream.Frequency));
            var ts = new TermStructure.TermStructure(CashFlowStream.SettleDate, rates);
            return ts;
        }

        return _marketRates.GetTermStructure(curveType);
    }

    private ITermStructure GetCurve(string curve)
    {
        return _marketRates.TermStructure[curve];
    }

    public double YieldFromPrice(double price)
    {
        // Check if there are any cashflows after settle date
        var futureCashflows = CashFlowStream.Cashflows
            .Where(cf => cf.CashflowDate >= CashFlowStream.SettleDate && cf.Cashflow > 0)
            .ToList();

        if (!futureCashflows.Any())
        {
            var lastCfDate = CashFlowStream.Cashflows.Any()
                ? CashFlowStream.Cashflows.Max(cf => cf.CashflowDate).ToString("yyyy-MM-dd")
                : "none";
            throw new InvalidOperationException(
                $"No cashflows after settle date {CashFlowStream.SettleDate:yyyy-MM-dd}. " +
                $"Last cashflow date: {lastCfDate}. " +
                $"Adjust settle date to be on or before the first cashflow date.");
        }

        var solver = new Brent();
        solver.SetMaxEvaluations(1000);
        var objFunction = new SimpleRealFunction1D(n =>
        {
            var rate = new InterestRate(n, CashFlowStream.DayCounter, CashFlowStream.Compounding,
                CashFlowStream.Frequency);
            return NPV(CashFlowStream, cf => rate, CashFlowStream.SettleDate) - price;
        });
        try
        {
            // An ordinary yield is solved in the range it always was, on the same path, so its
            // answer is unchanged to the last digit. Only a price the cashflows are still worth
            // more than at 1,000% is searched above it, and only one they are worth less than at
            // -100% is searched below it.
            if (objFunction.Value(MinSolvedYield) < 0)
                return YieldBelowMinusHundred(objFunction) * 100;
            if (objFunction.Value(OrdinaryMaxYield) <= 0)
                return solver.Solve(objFunction, .0000001, .10, MinSolvedYield, OrdinaryMaxYield) * 100;
            var wide = new Brent();
            wide.SetMaxEvaluations(1000);
            return wide.Solve(objFunction, .0000001, OrdinaryMaxYield * 2, OrdinaryMaxYield,
                MaxSolvedYield) * 100;
        }
        catch (Exception ex)
        {
            // This used to return -100, which a caller cannot tell from a real -100% yield: a
            // residual paying 37x its face at a price of 100 was shown as yielding -100%.
            throw new InvalidOperationException(UnsolvedYieldReason(price, objFunction), ex);
        }
    }

    /// <summary>
    ///     The yield, as a rate, of a price the cashflows are worth less than at -100%. The rate is
    ///     nominal, so it runs on below -100% wherever it compounds more than once a year: a
    ///     semiannual -120% is a loss of 60% every half year. It ends at -100% a PERIOD, which is
    ///     minus the frequency (-200% semiannual, -1,200% monthly).
    ///
    ///     The search halves what is left of a period's value until the cashflows are worth the
    ///     price, then solves inside that last halving, so it never values them at a rate so near
    ///     the floor that their price overflows.
    /// </summary>
    private double YieldBelowMinusHundred(SimpleRealFunction1D priceLessTarget)
    {
        var above = MinSolvedYield;
        for (var kept = PeriodValueKept(MinSolvedYield) / 2; kept >= LeastPeriodValueKept; kept /= 2)
        {
            var below = CompoundingPeriods * (kept - 1);
            if (priceLessTarget.Value(below) >= 0)
            {
                var solver = new Brent();
                solver.SetMaxEvaluations(1000);
                return solver.Solve(priceLessTarget, .0000001, (below + above) / 2, below, above);
            }

            above = below;
        }

        throw new InvalidOperationException("no yield above the floor");
    }

    /// <summary>
    ///     How many times a year the yield compounds. A simple or continuous rate has no floor of its
    ///     own to run to, and an annual one's is -100%, so neither is searched below -100%.
    /// </summary>
    private int CompoundingPeriods =>
        CashFlowStream.Compounding is CompoundingTypeEnum.Compounded or CompoundingTypeEnum.SimpleThenCompounded
            ? Math.Max((int)CashFlowStream.Frequency, 1)
            : 1;

    /// <summary>The share of its value a dollar keeps over one compounding period at a yield.</summary>
    private double PeriodValueKept(double yield) => 1 + yield / CompoundingPeriods;

    /// <summary>The lowest yield searched, as a rate: a period that keeps a billionth of its value.</summary>
    private double LowestSolvedYield =>
        CompoundingPeriods > 1 ? CompoundingPeriods * (LeastPeriodValueKept - 1) : MinSolvedYield;

    private const double LeastPeriodValueKept = 1e-9;

    // The yields YieldFromPrice searches first, as rates: -100% to 10,000,000%. An interest-only class
    // on a large notional priced at a fraction of a point prints yields in the thousands of
    // percent; above 1,000% they were refused rather than solved. Below 1,000% (OrdinaryMaxYield)
    // the search is the one it always was; above it, it runs to MaxSolvedYield, past which a yield
    // is still refused by name.
    private const double MinSolvedYield = -1;
    private const double OrdinaryMaxYield = 10;
    private const double MaxSolvedYield = 100000;

    private string UnsolvedYieldReason(double price, SimpleRealFunction1D priceLessTarget)
    {
        var quoted = $"A price of {price:N3} (per 100 of the {CashFlowStream.Balance:N0} balance)";
        var worthAtMax = priceLessTarget.Value(MaxSolvedYield) + price;
        if (worthAtMax > price)
            return $"{quoted} yields more than {MaxSolvedYield * 100:N0}%, the highest yield the solver searches: " +
                   $"discounted at {MaxSolvedYield * 100:N0}% these cashflows are still worth {worthAtMax:N3}.";
        var worthAtMin = priceLessTarget.Value(LowestSolvedYield) + price;
        if (worthAtMin < price)
            return $"{quoted} yields less than {LowestSolvedYield * 100:N0}%, the lowest yield the solver searches: " +
                   $"discounted at {LowestSolvedYield * 100:N0}% these cashflows are worth only {worthAtMin:N3}.";
        return $"{quoted}: no yield between {LowestSolvedYield * 100:N0}% and {MaxSolvedYield * 100:N0}% was solved.";
    }

    public double WeightedAverageLife()
    {
        var dayCount = new ActualActualISDA();
        var cashflows = CashFlowStream.Cashflows
            .Where(cf => cf.CashflowDate >= CashFlowStream.SettleDate && cf.Principal >= 0).Select(cf => new
            {
                Period = dayCount.YearFraction(CashFlowStream.SettleDate, cf.CashflowDate),
                Cashflow = CashFlowStream.IsIo ? cf.PrevBalance - cf.Balance : cf.Principal
            }).ToList();

        var totalCf = cashflows.Sum(cf => cf.Cashflow);
        if (totalCf < .01)
            return 0;

        var wal = cashflows.Sum(cf => cf.Cashflow * cf.Period) / totalCf;
        return wal;
    }

    public double BalanceWeightedAverageLife()
    {
        var dayCount = new Thirty360Us();
        var cashflows = CashFlowStream.Cashflows
            .Where(cf => cf.CashflowDate >= CashFlowStream.SettleDate && cf.Principal >= 0).Select(cf => new
            {
                Period = dayCount.YearFraction(CashFlowStream.SettleDate, cf.CashflowDate),
                Cashflow = cf.PrevBalance - cf.Balance
            }).ToList();

        var totalCf = cashflows.Sum(cf => cf.Cashflow);
        if (totalCf < .01)
            return 0;

        var wal = cashflows.Sum(cf => cf.Cashflow * cf.Period) / totalCf;
        return wal;
    }

    /// <summary>
    ///     The average life of the balance's net reductions: each fall of the balance (or notional) from
    ///     one payment date to the next, times the 30/360 years from settlement to that date, over the sum
    ///     of the falls. A rise counts as no reduction, where <see cref="BalanceWeightedAverageLife" />
    ///     nets it off; the two are equal for a balance that never rises.
    /// </summary>
    public double NetReductionWeightedAverageLife()
    {
        var dayCount = new Thirty360Us();
        double weighted = 0, total = 0;
        foreach (var cf in CashFlowStream.Cashflows.Where(cf => cf.CashflowDate >= CashFlowStream.SettleDate))
        {
            var reduction = Math.Max(0, cf.PrevBalance - cf.Balance);
            weighted += reduction * dayCount.YearFraction(CashFlowStream.SettleDate, cf.CashflowDate);
            total += reduction;
        }

        return total < .01 ? 0 : weighted / total;
    }

    public double[] PrinWindowMos()
    {
        var prinWin = PrinWindowYear();
        prinWin[0] *= 12.0;
        prinWin[1] *= 12.0;
        return prinWin;
    }

    public double[] PrinWindowYear()
    {
        var result = new double[2];
        var firstPrinDate = FirstPrinDate();
        if (firstPrinDate == DateTime.MinValue)
            return result;

        var lastPrinDate = LastPrinDate();

        var daysFromFirstCf =
            Math.Max(0, CashFlowStream.DayCounter.YearFraction(CashFlowStream.SettleDate, firstPrinDate));
        var daysFromLastCf =
            Math.Max(0, CashFlowStream.DayCounter.YearFraction(CashFlowStream.SettleDate, lastPrinDate));
        result[0] = daysFromFirstCf;
        result[1] = daysFromLastCf;
        return result;
    }

    public DateTime[] PrinWindowDate()
    {
        var result = new DateTime[2];
        var firstPrinDate = FirstPrinDate();
        if (firstPrinDate == DateTime.MinValue)
            return result;

        var lastPrinDate = LastPrinDate();
        result[0] = firstPrinDate;
        result[1] = lastPrinDate;
        return result;
    }

    public DateTime FirstPrinDate()
    {
        if (!CashFlowStream.Cashflows.Any())
            return DateTime.MinValue;

        if (!CashFlowStream.Cashflows.Any(cf => cf.Principal > 0))
            return DateTime.MinValue;

        var firstPrinDate = CashFlowStream.Cashflows.First(cf => cf.Principal > 0).CashflowDate;
        return firstPrinDate;
    }

    public DateTime LastPrinDate()
    {
        if (!CashFlowStream.Cashflows.Any())
            return DateTime.MinValue;

        if (!CashFlowStream.Cashflows.Any(cf => cf.Principal > 0))
            return DateTime.MinValue;

        var lastPrinDate = CashFlowStream.Cashflows.Last(cf => cf.Principal > 0).CashflowDate;
        return lastPrinDate;
    }

    public double PriceFromYield(double yield)
    {
        var rate = new InterestRate(yield * .01, CashFlowStream.DayCounter, CashFlowStream.Compounding,
            CashFlowStream.Frequency);
        var price = NPV(CashFlowStream, cf => rate, CashFlowStream.SettleDate);
        return price;
    }

    private DateTime BeforeDelay(DateTime date) =>
        PayDelay.Before(date, CashFlowStream.PayDelay, CashFlowStream.DayCounter);

    public double AccruedAmount()
    {
        var firstCashflow = CashFlowStream.Cashflows.FirstOrDefault(cf => cf.CashflowDate >= CashFlowStream.SettleDate);

        if (firstCashflow == null)
            return 0;

        if (CashFlowStream.StartAccrualPeriod == DateTime.MinValue)
            return 0;

        var startAccPeriod = BeforeDelay(CashFlowStream.StartAccrualPeriod);
        var cfDate = BeforeDelay(firstCashflow.CashflowDate);

        if (startAccPeriod >= CashFlowStream.SettleDate)
            return 0;

        var accDays = CashFlowStream.DayCounter.DayCount(startAccPeriod, CashFlowStream.SettleDate);
        var accPeriod = CashFlowStream.DayCounter.DayCount(startAccPeriod, cfDate);
        // The coupon's interest alone: a prepayment penalty paid with the first payment is cash to
        // the holder, never interest that accrued before settlement (an IO paid its trust's
        // penalties would otherwise be bought at a price scaled by them).
        var interest = firstCashflow.Interest - firstCashflow.PrepaymentPenalty;

        var accAmt = (double)accDays / accPeriod * interest;
        var accPx = 100 * accAmt / CashFlowStream.Balance;
        return accPx;
    }

    public static double NPV(ICashflowStream cashflowStream, Func<ICashflow, IInterestRate> intRateFunc,
        DateTime settlementDate, double s = 0)
    {
        if (!cashflowStream.Cashflows.Any())
            return 0.0;

        var npv = 0.0;
        var discount = 1.0;
        var lastDate = settlementDate;
        foreach (var cashflow in cashflowStream.Cashflows)
        {
            var cfDate = cashflow.CashflowDate;
            if (cfDate < settlementDate)
                continue;

            var ncf = cashflow.Cashflow / cashflowStream.Balance;
            if (cfDate != settlementDate) // dont discount if cashflow is happening on settlment date
            {
                var intRate = intRateFunc.Invoke(cashflow);
                var b = intRate.DiscountFactor(lastDate, cfDate, s);
                discount *= b;
            }

            lastDate = cfDate;
            // A period with no cash adds nothing to the value, so it is not added: at -100% on
            // Annual compounding its discount factor is 1/0 = infinity, and 0 x infinity is NaN,
            // which made the whole NPV NaN and left the yield solver unable to bracket any price
            // (a bond paid off before its last period). The discount chain above still runs
            // through the period, so every later period is discounted exactly as before.
            if (ncf != 0)
                npv += ncf * discount;
        }

        return npv * 100;
    }

    public static void PVCF(ICashflowStream cashflowStream, IDayCounter dayCounter,
        Func<ICashflow, IInterestRate> intRateFunc, DateTime settlementDate, out double[] pv, out double[] t)
    {
        if (!cashflowStream.Cashflows.Any())
        {
            pv = new double[0];
            t = new double[0];
            return;
        }

        var pvList = new List<double>();
        var tList = new List<double>();
        var discount = 1.0;
        var lastDate = settlementDate;

        foreach (var cashflow in cashflowStream.Cashflows)
        {
            var cfDate = cashflow.CashflowDate;
            if (cfDate < settlementDate)
            {
                pvList.Add(0);
                tList.Add(0);
                continue;
            }

            double term = 0;
            if (cfDate != settlementDate)
            {
                var intRate = intRateFunc.Invoke(cashflow);
                var b = intRate.DiscountFactor(lastDate, cfDate, 0);
                discount *= b;
                term = dayCounter.YearFraction(lastDate, cfDate);
            }

            pvList.Add(cashflow.Cashflow * discount);
            tList.Add(term);
            lastDate = cfDate;
        }

        pv = pvList.ToArray();
        t = tList.ToArray();
    }
}
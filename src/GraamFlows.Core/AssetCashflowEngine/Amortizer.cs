using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.AssetCashflowEngine;

/// <summary>
///     High-performance asset cashflow generator. Uses a struct-of-arrays layout
///     (AssetDataArrays) over the asset set — "parallel arrays" in the data-structure
///     sense, not thread-level parallelism. Execution is a single sequential pass per
///     asset group. Modeled after the Haxe runner for cache locality and minimal allocations.
/// </summary>
public static class Amortizer
{
    /// <summary>
    ///     Generate aggregated cashflows for a group of assets using array-based processing.
    ///
    ///     Assumption arrays are jagged 2-D: outer index is asset (matches <see cref="AssetDataArrays"/>
    ///     ordering), inner index is period. Uniform-per-group assumptions are expressed by passing
    ///     the same row reference (or value-identical rows) for every asset. Per-asset assumptions
    ///     (graam-flows#5) are expressed by giving each asset a distinct row.
    /// </summary>
    /// <param name="absTime">Optional ABS prepay rate matrix. When provided, prepay is calculated as
    /// absTime[assetIndex][period] * originalBalance instead of smmTime[assetIndex][period] * currentBalance.
    /// This matches the ABS convention where prepay is expressed as a percentage of original balance
    /// per period.</param>
    /// <param name="origMdrTime">Optional ORIGMDR default matrix (per-asset, monthly fraction of
    /// original balance). When an asset's inner array is non-null, that period's default is
    /// origMdrTime[assetIndex][period] * originalBalance (capped at the performing balance) instead
    /// of mdrTime[assetIndex][period] * currentBalance (percent-of-original default basis).</param>
    /// <param name="recoveryLag">Optional per-asset recovery lag in months (graam-harmony #3449).
    /// When an asset's lag is &gt; 0, the recovery on a period-t default is placed at period
    /// t + lag (the liquidation timeline) instead of period t. Recoveries whose lagged period falls
    /// beyond the projection horizon are truncated. Null (or all-zero) preserves same-period recovery.</param>
    /// <param name="monthsPerPeriod">Number of calendar months each projection period spans
    /// (12 / payment frequency): 1 = monthly (default), 3 = quarterly, etc. Scales per-period
    /// interest/service-fee accrual, seasoning, and the amortization-schedule term. At the default
    /// of 1 every factor reduces to identity, so the monthly path is byte-for-byte unchanged.</param>
    /// <param name="actual360Fractions">Per-period Actual/360 year fractions (actual days / 360),
    /// indexed like the assumption arrays. Required when any asset accrues
    /// <see cref="AccrualBasis.Actual360" />: such an asset's period interest is
    /// annual rate × fraction × balance instead of annual rate / 12 × balance. The scheduled
    /// payment stays on the nominal monthly rate, so a level-pay Actual/360 loan pays more interest
    /// and less principal in a long month, as such loans do. Ignored for 30/360 assets.</param>
    /// <param name="firstProjDate">The date of period 0 (period p covers the month ending on
    /// firstProjDate + p months). Needed to place an asset's payment DATES: an asset that states its
    /// next payment date (<see cref="AssetDataArrays.NextPaymentDate" />) is paid, on each payment
    /// row, the interest accrued from its previous payment date to this one; what accrues after the
    /// payment date in the row is carried to the next payment (on the balance left after the row's
    /// prepayments and defaults, which leave on the payment date). Without it such an asset was paid
    /// interest to the ROW's date — up to a month of interest early on every payment.</param>
    /// <param name="interestAccrualStart">The date the collateral starts accruing interest for the
    /// pool's owner (a deal's Closing Date). Interest an asset accrued before it was paid for at
    /// purchase and is not Interest Proceeds (a CLO's Principal Financed Accrued Interest), so it is
    /// not projected: a period that straddles the date earns only its days after it. Null: interest
    /// accrues from the start of period 0.</param>
    /// <param name="interestReserve">Hold the CMBS interest reserve on the Actual/360 assets: one
    /// day's net interest is withheld from each such asset's January payment (except in a leap
    /// year) and its February payment, and everything withheld is paid out with March's (or with
    /// the group's last period, if that comes first). The net interest a pooling and servicing
    /// agreement distributes is then that of a 30-day month in January, February and March, as
    /// its 30/360-equivalent Net Mortgage Rate says. Periods are placed by
    /// <paramref name="firstProjDate" />, so it is required with this.</param>
    public static CashflowResultArrays GenerateCashflows(
        AssetDataArrays assetData,
        int startTime,
        int endTime,
        double[][] smmTime,
        double[][] mdrTime,
        double[][] sevTime,
        double[][] delTime,
        double[][] delAdvIntTime,
        double[][] delAdvPrinTime,
        double[][] forbRecovPpayTime,
        double[][] forbRecovMaturityTime,
        double[][] forbRecovDefaultTime,
        double[][] allMarketRates,
        double[][]? absTime = null,
        double[][]? origMdrTime = null,
        int[]? recoveryLag = null,
        int monthsPerPeriod = 1,
        double[]? actual360Fractions = null,
        DateTime? firstProjDate = null,
        DateTime? interestAccrualStart = null,
        bool interestReserve = false,
        bool[]? delinqOnOriginal = null,
        double[]?[]? penaltyPctTime = null)
    {
        if (monthsPerPeriod < 1) monthsPerPeriod = 1;
        if (interestReserve && firstProjDate == null && assetData.Actual360.Any(a => a))
            throw new ArgumentException("The interest reserve places its months by the first projection date.",
                nameof(firstProjDate));
        if (actual360Fractions == null && assetData.Actual360.Any(a => a))
            throw new ArgumentException(
                "An asset accrues Actual/360 but no per-period day fractions were supplied.",
                nameof(actual360Fractions));
        if (actual360Fractions != null && monthsPerPeriod != 1 && assetData.Actual360.Any(a => a))
            throw new NotSupportedException(
                "Actual/360 accrual is defined on monthly projection periods only.");
        if (monthsPerPeriod != 1 && assetData.PaymentMonths.Any(m => m > 1))
            throw new NotSupportedException(
                "A less-than-monthly asset's payment calendar is defined on monthly projection periods only.");
        if (monthsPerPeriod != 1 && penaltyPctTime != null && penaltyPctTime.Any(p => p != null))
            throw new NotSupportedException(
                "A prepayment penalty schedule is defined on monthly projection periods only.");
        if (monthsPerPeriod != 1 && assetData.ScheduledPayments.Any(s => s != null))
            throw new NotSupportedException(
                "A stated payment schedule is defined on monthly projection periods only.");

        // Per-period rate divisor. Monthly is annualPct / 1200 (= /100 /12);
        // a longer period accrues over more months, so divide by 1200/mpp.
        // At mpp = 1 this is exactly 1200.0 — the monthly path is unchanged.
        var rateDivisor = 1200.0 / monthsPerPeriod;

        var maxPeriods = Math.Min(endTime - startTime + 1, 720);
        var results = new CashflowResultArrays(maxPeriods);
        // Net interest withheld into the interest reserve, by period (null: no reserve).
        var reserveDeposits = interestReserve ? new double[maxPeriods] : null;

        // Local references to input arrays for faster access
        var rawOriginalDate = assetData.OriginalDate;
        var rawOriginalBalance = assetData.OriginalBalance;
        var rawOriginalInterestRate = assetData.OriginalInterestRate;
        var rawCurrentInterestRate = assetData.CurrentInterestRate;
        var rawOriginalAmortizationTerm = assetData.OriginalAmortizationTerm;
        var rawCurrentBalance = assetData.CurrentBalance;
        var rawServiceFee = assetData.ServiceFee;
        var rawDebtService = assetData.DebtService;
        var rawAmortizationType = assetData.AmortizationType;
        var rawInitialAdjustmentPeriod = assetData.InitialAdjustmentPeriod;
        var rawAdjustmentPeriod = assetData.AdjustmentPeriod;
        var rawIndexName = assetData.IndexName;
        var rawIndexMargin = assetData.IndexMargin;
        var rawLifeAdjustmentCap = assetData.LifeAdjustmentCap;
        var rawLifeAdjustmentFloor = assetData.LifeAdjustmentFloor;
        var rawInitialAdjustmentCap = assetData.InitialAdjustmentCap;
        var rawSubsequentAdjustmentCap = assetData.SubsequentAdjustmentCap;
        var rawInitialAdjustmentFloor = assetData.InitialAdjustmentFloor;
        var rawSubsequentAdjustmentFloor = assetData.SubsequentAdjustmentFloor;
        var rawIndexLookbackRows = assetData.IndexLookbackRows;
        var rawRateRounding = assetData.RateRounding;
        var rawServiceFeeDollars = assetData.ServiceFeeDollars;
        var rawIOTerm = assetData.IOTerm;
        var rawBalloonAmortTerm = assetData.BalloonAmortizationTerm;
        var rawForbearanceAmt = assetData.ForbearanceAmt;
        var rawStepDatesCount = assetData.StepDatesCount;
        var rawStepDatesList = assetData.StepDatesList;
        var rawStepRatesList = assetData.StepRatesList;

        // Local references to output arrays
        var resultBeginBalance = results.BeginBalance;
        var resultBalance = results.Balance;
        var resultScheduledPrincipal = results.ScheduledPrincipal;
        var resultUnscheduledPrincipal = results.UnscheduledPrincipal;
        var resultPrepaymentPenalty = results.PrepaymentPenalty;
        var resultInterest = results.Interest;
        var resultNetInterest = results.NetInterest;
        var resultServiceFee = results.ServiceFee;
        var resultDefaultedPrincipal = results.DefaultedPrincipal;
        var resultRecoveryPrincipal = results.RecoveryPrincipal;
        var resultDelinqBalance = results.DelinqBalance;
        var resultUnAdvancedPrincipal = results.UnAdvancedPrincipal;
        var resultUnAdvancedInterest = results.UnAdvancedInterest;
        var resultAdvancedPrincipal = results.AdvancedPrincipal;
        var resultAdvancedInterest = results.AdvancedInterest;
        var resultForbearanceRecovery = results.ForbearanceRecovery;
        var resultForbearanceLiquidated = results.ForbearanceLiquidated;
        var resultAccumForbearance = results.AccumForbearance;
        var resultWAM = results.WAM;
        var resultWALA = results.WALA;

        var assetCount = assetData.AssetCount;
        var nextAssetStepDatesIndex = 0;

        for (var assetIndex = 0; assetIndex < assetCount; assetIndex++)
        {
            var balance = rawCurrentBalance[assetIndex];
            var cashflowBalance = balance;
            var cashflowPrevBalance = balance;
            var ioTerm = rawIOTerm[assetIndex];
            // A balloon loan amortizes on a schedule longer than its term; its level payment is
            // computed over that schedule and the remainder repays at maturity (age >= term).
            var balloonAmortTerm = rawBalloonAmortTerm[assetIndex];
            var serviceFee = rawServiceFee[assetIndex] / rateDivisor;
            // Principal-repayment style (0 = Amortizing, 1 = Bullet, 2 = PIK).
            var amortType = rawAmortizationType[assetIndex];
            var isBullet = amortType == (int)AmortizationType.Bullet;
            var isPik = amortType == (int)AmortizationType.Pik;
            var accruesActual360 = assetData.Actual360[assetIndex];
            // A less-than-monthly asset accrues every month but is PAID on its payment rows
            // (PaymentSchedule); its hazards were concentrated onto those rows by the caller.
            var payEvery = assetData.PaymentMonths[assetIndex];
            var firstPayAbsT = assetData.FirstPaymentAbsT[assetIndex];
            // How many payments each row collects, for a stated calendar (null: every payEvery rows).
            var payRows = assetData.PaymentRowCounts[assetIndex];
            int PaymentsIn(int t, int p) => payRows != null
                ? (p >= 0 && p < payRows.Length ? payRows[p] : 0)
                : (t >= firstPayAbsT && (t - firstPayAbsT) % payEvery == 0 ? 1 : 0);
            double accruedInterest = 0, accruedNetInterest = 0, accruedServiceFee = 0;
            // The asset's own scheduled payments by projection row (StatedPayments), or null: they
            // replace the level payment, and the asset ends with the last of them.
            var statedPayments = assetData.ScheduledPayments[assetIndex];
            // The percent of a voluntary prepayment paid as a penalty, by row (PrepaymentPenalties), or null.
            var penaltyPct = penaltyPctTime?[assetIndex];
            // Pay-date accrual: the asset states its next payment date, so each payment pays the
            // interest accrued to that DATE. `unpaid` holds the accrual not yet paid, by span.
            var statedNextPayment = assetData.NextPaymentDate[assetIndex];
            var accruesToPayDate = statedNextPayment != null && firstProjDate != null;
            var unpaid = accruesToPayDate ? new List<(DateTime From, DateTime To, double I, double N, double F)>() : null;
            // A stated maturity date: the last payment pays the interest accrued only up to it.
            var maturityDate = firstProjDate != null ? assetData.MaturityDate[assetIndex] : null;
            var paymentsMade = 0;
            // The coupon the accrual carried past a payment date was booked at; a floating coupon
            // resets ON the payment date, so the carried days take the next row's coupon.
            double? carriedAtRate = null;

            // PIK + delinquency is unsupported: the delinquency-advance formulas
            // assume a cash coupon, but a PIK coupon is capitalized (cash interest
            // is zeroed), so a non-zero delinqRate would emit spurious negative
            // UnAdvancedInterest instead of servicer advances. Fail fast rather
            // than produce bad numbers.
            if (isPik)
            {
                var delRow = delTime[assetIndex];
                for (var p = 0; p < delRow.Length; p++)
                    if (delRow[p] > 0)
                        throw new InvalidOperationException(
                            $"Asset at index {assetIndex}: PIK assets do not support delinquency " +
                            $"assumptions (delinqRate {delRow[p]:0.####} at period {p}). Remove the " +
                            "delinquency assumption for PIK collateral.");
            }

            var rateSteps = rawStepDatesCount[assetIndex];
            var nextRateStepDate = 100000;
            var forbearanceAmt = rawForbearanceAmt[assetIndex];
            var assetRecoveryLag = recoveryLag?[assetIndex] ?? 0;
            var assetStepDatesIndex = nextAssetStepDatesIndex;

            var origBalance = rawOriginalBalance[assetIndex];
            var term = rawOriginalAmortizationTerm[assetIndex];
            var annRatePct = rawCurrentInterestRate[assetIndex] > 0
                ? rawCurrentInterestRate[assetIndex]
                : rawOriginalInterestRate[assetIndex];
            var rate = annRatePct / rateDivisor;
            var debtService = rawDebtService[assetIndex];
            // A stated principal amount (IAsset.ScheduledPrincipal) replaces the level payment.
            var fixedPrincipal = assetData.ScheduledPrincipal[assetIndex];
            var adjustmentPeriod = rawAdjustmentPeriod[assetIndex];
            var initialAdjustmentPeriod = rawInitialAdjustmentPeriod[assetIndex];
            var currentAdjustmentPeriod = -1;
            // The asset's first reset is still ahead of it: that reset takes the initial caps.
            var firstResetAhead = false;
            var marketRates = rawIndexName[assetIndex] > 0 && allMarketRates != null
                ? allMarketRates[rawIndexName[assetIndex]]
                : null;

            var age = startTime - rawOriginalDate[assetIndex] - monthsPerPeriod;
            var hasCashflow = true;
            double scheduledPayment = 0;
            double interestPaid = 0, principal = 0, unadvPrincipal = 0, unadvInterest = 0;

            if (age < 0) age = 0;

            if (rateSteps > 0)
            {
                nextAssetStepDatesIndex += rateSteps;
                nextRateStepDate = rawStepDatesList[assetStepDatesIndex] + 1;
                // A step dated d is paid from the row at d + 1, so only a step dated BEFORE the
                // projection start is past (the asset's current rate already carries it). A step
                // dated at the start month is paid from the second row, as any later step is.
                while (assetStepDatesIndex < nextAssetStepDatesIndex &&
                       rawStepDatesList[assetStepDatesIndex] < startTime)
                {
                    assetStepDatesIndex++;
                    if (assetStepDatesIndex < nextAssetStepDatesIndex)
                        nextRateStepDate = rawStepDatesList[assetStepDatesIndex] + 1;
                }
            }

            // Remove forbearance from balance
            if (forbearanceAmt > 0)
            {
                cashflowBalance -= forbearanceAmt;
                balance = cashflowBalance;
            }

            // Calculate initial scheduled payment. `age` is the payments already made, so at
            // age == ioTerm the interest-only period has ended and the next payment amortizes.
            if (ioTerm > 0 && age < ioTerm)
                scheduledPayment = Math.Round(balance * rate * 100.0) / 100.0;
            else if (debtService > 0)
                scheduledPayment = debtService;
            else
            {
                // No debtService and no original balance supplied — amortize off
                // the current balance rather than AmortizingPayment(0, …) = 0,
                // which would yield a sub-interest payment and capitalize interest
                // into principal every period (the pool balance grows). The engine
                // models no negative-amortization product, so a zero original
                // balance is a misconfiguration; fall back to the current balance.
                var amortBalance = origBalance > 0 ? origBalance : balance;
                scheduledPayment = balloonAmortTerm > 0
                    // On its own schedule, from the CURRENT balance over the amortizing months
                    // still to run (those already paid since the IO period ended are gone).
                    ? Math.Round(AmortizingPayment(balance, rate,
                        RemainingPeriods(balloonAmortTerm - Math.Max(0, age - ioTerm), monthsPerPeriod)) * 100.0) / 100.0
                    : Math.Round(
                        // Nothing is repaid in an interest-only period: the original balance amortizes
                        // over the months after it.
                        AmortizingPayment(amortBalance, rate,
                            RemainingPeriods(ioTerm > 0 && ioTerm < term ? term - ioTerm : term, monthsPerPeriod)) * 100.0) / 100.0;
            }

            for (var absT = startTime; absT <= endTime; absT++)
            {
                if (balance <= 0 || !hasCashflow)
                    break;

                var period = absT - startTime;
                if (period >= maxPeriods)
                    break;

                // Get assumption values for this asset at this period. Outer
                // index is asset (per graam-flows#5: per-asset assumptions);
                // inner index is period.
                // Clamp hazards to [0, 1]. A monthly SMM/MDR outside this range
                // is a misconfiguration, and unclamped it lets the per-period
                // principal reductions (schedPrinMdr + defPrin + unschedPrin)
                // exceed the performing balance, driving `balance` negative.
                var smm = Math.Clamp(smmTime[assetIndex][period], 0.0, 1.0);
                var mdr = Math.Clamp(mdrTime[assetIndex][period], 0.0, 1.0);
                var sev = sevTime[assetIndex][period];
                var del = delTime[assetIndex][period];
                var delAdvInt = delAdvIntTime[assetIndex][period];
                var delAdvPrin = delAdvPrinTime[assetIndex][period];
                var forbRecovPpay = forbRecovPpayTime[assetIndex][period];
                var forbRecovMaturity = forbRecovMaturityTime[assetIndex][period];
                var forbRecovDefault = forbRecovDefaultTime[assetIndex][period];

                // Interest the period's stated payment fell short of, accreted into the balance.
                double accretion = 0;
                // This period paid the asset's stated principal amount (not its maturity balloon).
                var paysFixedPrincipal = false;

                // FRM cashflow generation
                if (statedPayments == null ? age > term : period >= statedPayments.Length)
                {
                    hasCashflow = false;
                }
                else
                {
                    age += monthsPerPeriod;

                    // Step rate adjustment
                    if (absT == nextRateStepDate && assetStepDatesIndex < nextAssetStepDatesIndex)
                    {
                        annRatePct = rawStepRatesList[assetStepDatesIndex];
                        assetStepDatesIndex++;
                        if (assetStepDatesIndex < nextAssetStepDatesIndex)
                            nextRateStepDate = rawStepDatesList[assetStepDatesIndex] + 1;

                        rate = annRatePct / rateDivisor;
                        scheduledPayment = Math.Round(
                            AmortizingPayment(cashflowBalance, rate,
                                RemainingPeriods(term - (age - monthsPerPeriod), monthsPerPeriod)) * 100.0) / 100.0;
                    }

                    // ARM adjustment
                    if (initialAdjustmentPeriod > 0)
                    {
                        if (currentAdjustmentPeriod == -1)
                        {
                            // `age - 1` is the payments made before this row: the first
                            // initialAdjustmentPeriod of them are at the initial rate, then each
                            // adjustmentPeriod at one rate. Both counts run on it, so a loan that starts
                            // past its first reset resets in the months it would have, run from its
                            // first payment. Starting ON a later reset, its stated rate is the new one.
                            firstResetAhead = age - 1 <= initialAdjustmentPeriod;
                            currentAdjustmentPeriod = firstResetAhead
                                ? initialAdjustmentPeriod - (age - 1)
                                : adjustmentPeriod - (age - 1 - initialAdjustmentPeriod) % adjustmentPeriod;
                        }

                        // An asset paid to its payment dates is fixed for each interest period: its
                        // coupon resets ON a payment date, so in the row after a payment row (the
                        // days carried past the payment date take the new coupon). Its current
                        // coupon holds until its first payment.
                        var resets = accruesToPayDate
                            ? PaymentsIn(absT - 1, period - 1) > 0
                            : currentAdjustmentPeriod == 0;
                        if (resets)
                        {
                            currentAdjustmentPeriod = adjustmentPeriod;

                            var prevRate = annRatePct;
                            // The index is read the stated lookback before the reset; unstated, the
                            // previous row's. The curve starts at the first row, so a reset there
                            // reads the first row's.
                            var lookbackRows = rawIndexLookbackRows[assetIndex];
                            var indexRate = lookbackRows < 0
                                ? (marketRates != null ? marketRates[Math.Max(period - 1, 0)] : 0)
                                : (marketRates != null ? marketRates[Math.Max(period - lookbackRows, 0)] : 0);
                            var mortgageRate = rawIndexMargin[assetIndex] + indexRate;

                            var rounding = rawRateRounding[assetIndex];
                            if (rounding > 0)
                                mortgageRate = Math.Round(mortgageRate / rounding, MidpointRounding.AwayFromZero) *
                                               rounding;

                            // A hybrid ARM's first reset has its own caps (initial vs subsequent), and
                            // each limits a fall as well as a rise. Unstated, every reset takes the
                            // periodic cap and a fall is limited only by the life floor.
                            var isFirstReset = firstResetAhead;
                            firstResetAhead = false;
                            var riseCap = isFirstReset
                                ? rawInitialAdjustmentCap[assetIndex]
                                : rawSubsequentAdjustmentCap[assetIndex];
                            var fallCap = isFirstReset
                                ? rawInitialAdjustmentFloor[assetIndex]
                                : rawSubsequentAdjustmentFloor[assetIndex];

                            if (mortgageRate - prevRate > riseCap)
                                mortgageRate = prevRate + riseCap;

                            if (prevRate - mortgageRate > fallCap)
                                mortgageRate = prevRate - fallCap;

                            if (mortgageRate > rawLifeAdjustmentCap[assetIndex])
                                mortgageRate = rawLifeAdjustmentCap[assetIndex];

                            if (mortgageRate < rawLifeAdjustmentFloor[assetIndex])
                                mortgageRate = rawLifeAdjustmentFloor[assetIndex];

                            annRatePct = mortgageRate;
                            rate = annRatePct / rateDivisor;
                            scheduledPayment = Math.Round(
                                AmortizingPayment(cashflowBalance, rate,
                                    RemainingPeriods(term - (age - monthsPerPeriod), monthsPerPeriod)) * 100.0) / 100.0;
                        }

                        currentAdjustmentPeriod--;
                    }

                    interestPaid = accruesActual360
                        ? annRatePct / 100.0 * actual360Fractions![period] * cashflowBalance
                        : rate * cashflowBalance;

                    if (age <= ioTerm)
                    {
                        cashflowPrevBalance = cashflowBalance;
                        if (age >= term)
                        {
                            // Interest-only to maturity: the loan repays ON its maturity date. This
                            // branch used to pay only interest here and let the balance fall through
                            // to the next period's balloon — every IO-to-maturity loan (a bullet sent
                            // as IO) repaid one month late.
                            principal = cashflowBalance;
                            cashflowBalance = 0;
                            hasCashflow = false;
                        }
                        else
                        {
                            principal = 0;
                            if (age == ioTerm)
                                // The IO period ends: amortize over the months to maturity — or, for a
                                // balloon loan, over its own (longer) schedule, leaving a balloon.
                                scheduledPayment = Math.Round(
                                    AmortizingPayment(cashflowBalance, rate,
                                        RemainingPeriods(balloonAmortTerm > 0 ? balloonAmortTerm : term - age,
                                            monthsPerPeriod)) * 100.0) / 100.0;
                        }
                    }
                    else if (isPik)
                    {
                        // PIK: capitalize the coupon into the (contractual) balance
                        // instead of paying it in cash; principal repays only at
                        // maturity (balloon). cashflowPrevBalance is captured BEFORE
                        // capitalization so dqFactor stays consistent with the
                        // performing balance. The cash coupon is zeroed and the
                        // accrued amount is added back to the performing balance
                        // below (see capitalizedInterest).
                        cashflowPrevBalance = cashflowBalance;
                        cashflowBalance += interestPaid;
                        principal = age < term ? 0 : cashflowBalance;
                        cashflowBalance -= principal;

                        if (cashflowBalance <= 0)
                        {
                            cashflowBalance = 0;
                            hasCashflow = false;
                        }
                    }
                    else if (statedPayments != null)
                    {
                        // A stated schedule: the period pays its stated amount, interest first. A
                        // payment below the interest (nothing due this month) pays what it can as
                        // interest and accretes the rest into the balance, where a level payment's
                        // shortfall is clamped away below. The last stated payment repays whatever
                        // balance is left.
                        var owed = cashflowBalance + interestPaid;
                        var payment = period >= statedPayments.Length - 1
                            ? owed
                            : Math.Min(statedPayments[period], owed);
                        var cashInterest = Math.Min(payment, interestPaid);
                        accretion = interestPaid - cashInterest;
                        principal = payment - cashInterest;
                        interestPaid = cashInterest;

                        cashflowPrevBalance = cashflowBalance;
                        cashflowBalance += accretion - principal;

                        if (cashflowBalance <= 0 || period >= statedPayments.Length - 1)
                        {
                            cashflowBalance = 0;
                            hasCashflow = false;
                        }
                    }
                    else
                    {
                        // Bullet forces an interest-only scheduled payment until
                        // maturity, so (payment − interest) yields zero scheduled
                        // principal and the residual balloons at maturity via the
                        // age >= term branch. Amortizing keeps its level-pay
                        // scheduledPayment (unchanged).
                        var actualPayment = age < term
                            ? (isBullet ? interestPaid : scheduledPayment)
                            : cashflowBalance + interestPaid;
                        // Backstop: scheduled principal can never be negative. A
                        // payment below the period's interest would capitalize
                        // interest into principal (balance grows) — the engine has
                        // no negative-amortization product, so a sub-interest
                        // payment is always a misconfiguration. Clamp at zero. For
                        // a normal amortizing payment (payment > interest) the Max
                        // is a no-op, so well-formed loans are unaffected.
                        principal = Math.Min(Math.Max(actualPayment - interestPaid, 0), cashflowBalance);
                        if (fixedPrincipal > 0 && age < term)
                        {
                            // Interest on the balance and the stated principal, not a level payment.
                            principal = Math.Min(fixedPrincipal, cashflowBalance);
                            paysFixedPrincipal = true;
                        }

                        cashflowPrevBalance = cashflowBalance;
                        cashflowBalance -= principal;

                        if (cashflowBalance <= 0)
                        {
                            cashflowBalance = 0;
                            hasCashflow = false;
                        }
                    }
                }

                // Dynamic asset calculations
                var beginBalance = balance;
                var schedBal = balance;

                // dqFactor re-scales the contractual schedule (interestPaid,
                // principal — tracked on cashflowBalance, which sees only
                // scheduled amortization) onto the actual performing balance
                // (schedBal, net of prior defaults/prepays).
                var dqFactor = cashflowPrevBalance > 0
                    ? schedBal / cashflowPrevBalance
                    : 1.0;
                if (double.IsNaN(dqFactor) || double.IsInfinity(dqFactor)) dqFactor = 1.0;

                // A stated schedule's accreted interest joins the balance BEFORE the period's
                // prepayments and defaults are taken, so they take their share of it too: the
                // performing balance stays the same fraction of the contractual one, and every later
                // stated payment is scaled by exactly the survival (dqFactor above).
                schedBal += accretion * dqFactor;

                var interest = interestPaid * dqFactor;
                var schedPrin = principal * dqFactor;
                // A stated principal amount is the loan's own dollar figure: a prepayment that lowered
                // the performing balance does not lower it, so it is not scaled by survival.
                if (paysFixedPrincipal)
                    schedPrin = Math.Min(fixedPrincipal, schedBal);

                // PIK: the period coupon is not paid in cash — it is capitalized
                // into the balance. Zero the cash interest and remember the accrued
                // amount so it can be added back to the performing balance below,
                // mirroring the contractual capitalization done above. Non-PIK
                // assets leave capitalizedInterest at zero (no-op).
                var capitalizedInterest = 0.0;
                if (isPik)
                {
                    capitalizedInterest = interest;
                    interest = 0.0;
                }

                // Reference calc standard (graam-harmony #3449), reconciled to the
                // byte-validated reference-engine oracle:
                //   * default is assessed on the BEGIN performing balance
                //     (defPrin = mdr · schedBal), and
                //   * scheduled principal is haircut by (1 − mdr).
                // Both are the ORIGINAL engine behavior; the oracle confirmed them
                // correct, so an earlier revision that moved default onto
                // schedBal − schedPrin and dropped the haircut was reverted.
                // The one genuine loss-path fix retained here is prepay/default
                // PARALLELISM: prepay is taken off the balance after (full)
                // scheduled principal WITHOUT subtracting the period's default.
                var balPost = Math.Max(schedBal - schedPrin, 0.0);

                // ORIGMDR: default dollars are a fraction of the ORIGINAL balance,
                // not the current performing balance. Capped at the performing
                // (begin) balance and re-expressed as an effective current-balance
                // hazard so every downstream use of `mdr` (scheduled-principal
                // haircut, forbearance writedown, defPrin) stays consistent.
                // Shariff 7/21/26 ORIGMDR likely should not be calculated in the
                // amortizer. MDR should be calculated from ORIGMDR upstream.
                if (origMdrTime?[assetIndex] != null)
                {
                    var origDefaultDollars = Math.Min(origMdrTime[assetIndex][period] * origBalance, schedBal);
                    mdr = schedBal > 0 ? origDefaultDollars / schedBal : 0.0;
                }

                var defPrin = mdr * schedBal;

                var schedPrinMdr = schedPrin * (1 - mdr);

                // DELINQUENCY IS INERT AT THE COLLATERAL LEVEL (graam-harmony #4481 §1.1).
                // A delinquent-but-not-defaulted loan is assumed to cure and pay in
                // full, so neither scheduled principal nor interest is docked by `del`.
                // Loss comes only from the default assumption (CDR/MDR + severity).
                //
                // This engine used to dock BOTH permanently:
                //     schedPrinMdr -= schedPrinMdr * del * (1 - delAdvPrin);
                //     interest     -= interest * del * (1 - delAdvInt) - ...;
                // which left the performing balance permanently above the contractual
                // schedule. At maturity that residual was then booked as a DEFAULT (see
                // the block deleted below), so a dq=4 / cdr=0 run reported ~2.9MM of
                // "defaults" — and, with any non-zero severity, a fabricated credit loss
                // on a run with no default assumption at all.
                //
                // `unadvInterest` / `unadvPrincipal` survive as REPORTING-ONLY disclosure
                // of the delinquent P&I a servicer would have to advance. Neither feeds
                // cash. #4481 §1.3 makes advancing a real timing overlay on the default
                // pipeline, which needs the liquidation pipeline (§2) to exist first.
                // The servicing fee accrues on the loan's own basis: an Actual/360 loan's fee
                // strip earns the period's actual days, like its coupon. Taken at 1/12 while the
                // coupon earned days/360, the net rate of a 31-day month was overstated by
                // fee / 30 (and understated in February).
                var periodServiceFee = (beginBalance + forbearanceAmt) * (accruesActual360
                    ? rawServiceFee[assetIndex] / 100.0 * actual360Fractions![period]
                    : serviceFee);
                // A dollar fee per loan (IAsset.ServiceFeeAmount) on the loans still outstanding (the
                // survival factor, dqFactor), capped at the interest the period pays after the percent
                // fee. It joins the servicing fee, so it comes off net interest as that fee does.
                var feeDollars = rawServiceFeeDollars[assetIndex];
                if (feeDollars > 0)
                    periodServiceFee += Math.Min(feeDollars * monthsPerPeriod * dqFactor,
                        Math.Max(interest - periodServiceFee, 0.0));
                unadvPrincipal = schedPrinMdr * del * (1 - delAdvPrin);
                unadvInterest = (interest - periodServiceFee) * del * (1 - delAdvInt);

                var defaultedPrincipal = defPrin;
                var recoveryPrincipal = defaultedPrincipal - defaultedPrincipal * sev;

                // Prepayment (unscheduled principal), assessed in PARALLEL with
                // default off the balance after (full) scheduled principal — the
                // period's default is NOT subtracted from the base (the
                // oracle-confirmed prepay/default parallelism).
                //   ABS : rate · original balance, capped at the balance left after
                //         scheduled principal and defaults (dollar-based auto-ABS,
                //         capacity-limited so defaults take priority).
                //   SMM : smm · (schedBal − schedPrin), capped at what the period's default and
                //         scheduled principal leave: min(smm · (b − sched), b − default − sched·(1 − mdr)).
                //         The cap binds only when smm > 1 − mdr (a 100% prepayment month, e.g. a
                //         hybrid ARM paid in full at its reset), where the uncapped prepay would pay
                //         out the period's defaulted balance a second time as principal. Measured
                //         against the reference engine at SMM 50 / 99.5 / 99.8 / 100%: the month keeps
                //         its default and prepays the rest, so scheduled + prepaid + defaulted equals
                //         the beginning balance exactly.
                double unschedPrin;
                if (absTime != null)
                {
                    var absRate = absTime[assetIndex][period];
                    var maxPrepay = Math.Max(balPost - defPrin, 0.0);
                    unschedPrin = Math.Min(absRate * rawOriginalBalance[assetIndex], maxPrepay);
                }
                else
                {
                    unschedPrin = Math.Min(smm * balPost, Math.Max(schedBal - defPrin - schedPrinMdr, 0.0));
                }
                var unscheduledPrincipal = unschedPrin;
                // The penalty is on the voluntary prepayment only: the rate's principal, struck here
                // before any balloon, clean-up or end-of-projection balance joins the period's
                // unscheduled principal below. A default never pays it.
                var prepaymentPenalty = penaltyPct != null && period < penaltyPct.Length
                    ? unschedPrin * penaltyPct[period] / 100.0
                    : 0.0;

                // capitalizedInterest is zero for every non-PIK asset, so this
                // reduces to the original balance recurrence. For PIK it grows the
                // performing balance by the (already-zeroed) cash coupon, matching
                // the contractual capitalization applied to cashflowBalance above.
                balance = schedBal - schedPrinMdr - defPrin - unschedPrin + capitalizedInterest;
                // Non-negative guard: reachable only under hazard misconfiguration
                // (e.g. mdr = 1). Well-formed inputs never trip it, so it does not
                // affect the tie-out.
                if (balance < 0) balance = 0;
                var dqBal = balance * del;
                // % of original balance (DelinqRateTypeEnum.PctOrigBal): the delinquent dollars are
                // del x the original balance, capped at what is left. The P&I disclosure lines read
                // the effective share of the current balance, so they agree with DelinqBalance. Cash
                // is untouched either way (#4481 §1.1 above).
                if (delinqOnOriginal?[assetIndex] == true)
                {
                    dqBal = Math.Min(del * (origBalance > 0 ? origBalance : balance), balance);
                    del = balance > 0 ? dqBal / balance : 0.0;
                    unadvPrincipal = schedPrinMdr * del * (1 - delAdvPrin);
                    unadvInterest = (interest - periodServiceFee) * del * (1 - delAdvInt);
                }

                // Cleanup near maturity
                double cleanup = 0;
                if (balance < 4 && balance > 0 &&
                    rawOriginalDate[assetIndex] + rawOriginalAmortizationTerm[assetIndex] - absT < 3)
                {
                    cleanup = balance;
                    balance = 0;
                }

                // A loan ends once less than $1 of it is left, and pays that with the month's principal.
                // It used to end without paying it: the class it backed kept the balance, and earned
                // interest on it, to the end of the run.
                if (balance < 1 && balance > 0)
                {
                    cleanup = balance;
                    balance = 0;
                    hasCashflow = false;
                }

                var scheduledPrincipalOut = schedPrinMdr + cleanup;
                // The servicing fee is no longer docked by delinquency either — same
                // rule as P&I above (#4481 §1.1): the loan cures, the servicer is paid.
                var effectiveServiceFee = periodServiceFee;
                var netInterest = interest - effectiveServiceFee;

                // Forbearance handling
                double forbearanceRecovery = 0;
                double forbearanceLiquidated = 0;
                if (forbearanceAmt > 0)
                {
                    var beginForbearanceAmt = forbearanceAmt;
                    var forbRecov = forbearanceAmt * smm;
                    var forbearanceWritedown = forbearanceAmt * mdr;
                    forbearanceAmt -= forbRecov + forbearanceWritedown;

                    forbRecov *= forbRecovPpay >= 0 ? forbRecovPpay : 1;
                    forbRecov += forbearanceWritedown * (forbRecovDefault >= 0 ? forbRecovDefault : 1 - sev);

                    if (!hasCashflow && forbearanceAmt > 0)
                    {
                        var forbearanceRecoveryMaturity = forbearanceAmt * forbRecovMaturity;
                        forbRecov += forbearanceRecoveryMaturity;
                        forbearanceAmt = 0;
                    }

                    forbearanceRecovery = forbRecov;
                    forbearanceLiquidated = beginForbearanceAmt - forbearanceAmt;
                }

                // The maturity/balloon default of the residual balance is GONE
                // (graam-harmony #4481 §1.1). It read:
                //
                //     if (!hasCashflow && balance > 0 && unadvPrincipal > 0)
                //     { defaultedPrincipal += balance; recoveryPrincipal += balance * (1 - sev); }
                //
                // Its trigger was `unadvPrincipal > 0`, so it only ever fired for
                // delinquency-docked loans — it existed to sweep up the residual the
                // docking above created. With the docking removed the performing
                // balance tracks the contractual schedule and there is no residual to
                // sweep, so the branch is unreachable by construction rather than
                // merely unused. A genuine balloon still repays through the
                // `age >= term` scheduled-principal path, not as a default.
                var delinqBalance = dqBal;

                // Weighted average calculations
                var prevBeginBal = resultBeginBalance[period];
                if (prevBeginBal + beginBalance > 0)
                {
                    resultWALA[period] = (prevBeginBal * resultWALA[period] + beginBalance * age) /
                                         (prevBeginBal + beginBalance);
                    var remainingTerm = statedPayments != null ? statedPayments.Length - 1 - period : term - age;
                    resultWAM[period] = (prevBeginBal * resultWAM[period] + beginBalance * remainingTerm) /
                                        (prevBeginBal + beginBalance);
                }

                // Interest accrued before the accrual start is not the pool's (see the parameter):
                // a period that straddles it earns only its days after it.
                var rowTo = firstProjDate?.AddMonths(period) ?? default;
                var rowFrom = firstProjDate?.AddMonths(period - 1) ?? default;
                if (interestAccrualStart is { } accrualStart && firstProjDate != null && accrualStart > rowFrom)
                {
                    var earned = accrualStart >= rowTo
                        ? 0.0
                        : (rowTo - accrualStart).TotalDays / (rowTo - rowFrom).TotalDays;
                    interest *= earned;
                    netInterest *= earned;
                    effectiveServiceFee *= earned;
                    rowFrom = accrualStart < rowTo ? accrualStart : rowTo;
                }

                // Maturing this row on a stated date: the days after it earn nothing (the loan repaid
                // on it). A date before the row's start (collected after the previous cutoff) leaves
                // the row only what the carried accrual holds up to it.
                var maturesOnDate = maturityDate is { } m && !hasCashflow && m < rowTo;
                if (maturesOnDate && unpaid == null)
                {
                    var matured = maturityDate!.Value;
                    var keep = matured <= rowFrom ? 0.0 : (matured - rowFrom).TotalDays / (rowTo - rowFrom).TotalDays;
                    interest *= keep;
                    netInterest *= keep;
                    effectiveServiceFee *= keep;
                }

                // Less-than-monthly, or paid to its payment date: hold the month's interest until the
                // asset's payment row, or until it pays off / the projection ends, when everything
                // accrued is paid.
                if (payEvery > 1 || accruesToPayDate)
                {
                    if (carriedAtRate is { } booked && booked > 0 && unpaid is { Count: > 0 }
                        && Math.Abs(annRatePct - booked) > 1e-12)
                    {
                        var c = unpaid[0];
                        var k = annRatePct / booked;
                        accruedInterest += c.I * (k - 1);
                        accruedNetInterest += c.I * (k - 1);
                        unpaid[0] = (c.From, c.To, c.I * k, c.N + c.I * (k - 1), c.F);
                    }

                    carriedAtRate = null;
                    accruedInterest += interest;
                    accruedNetInterest += netInterest;
                    accruedServiceFee += effectiveServiceFee;
                    unpaid?.Add((rowFrom, rowTo, interest, netInterest, effectiveServiceFee));
                    var paysOff = balance < 1 || !hasCashflow || absT == endTime || period == maxPeriods - 1;
                    var paymentsHere = accruesToPayDate ? PaymentsIn(absT, period) : 0;
                    var paymentRow = accruesToPayDate
                        ? paymentsHere > 0
                        : PaymentSchedule.IsPaymentPeriod(absT, firstPayAbsT, payEvery);
                    if (paymentRow || paysOff)
                    {
                        interest = accruedInterest;
                        netInterest = accruedNetInterest;
                        effectiveServiceFee = accruedServiceFee;
                        accruedInterest = accruedNetInterest = accruedServiceFee = 0;
                        // The part of the loan that defaults on this payment date does not pay the
                        // coupon due on it: it defaulted instead. Applied to what the payment would
                        // have paid (the accrual up to the payment date); days carried past it already
                        // accrue on the balance the default left. Paid-per-period assets only — a
                        // monthly asset without a stated calendar keeps its reference-calc standard.
                        var defaulting = beginBalance > 0 ? Math.Clamp(defPrin / beginBalance, 0.0, 1.0) : 0.0;
                        if (unpaid == null)
                        {
                            interest *= 1.0 - defaulting;
                            netInterest *= 1.0 - defaulting;
                            effectiveServiceFee *= 1.0 - defaulting;
                        }
                        else
                        {
                            if (!paysOff)
                            {
                                // Paid to the payment date; the accrual after it waits for the next
                                // payment, on the balance this row's prepayments and defaults left.
                                // Paid to the row's LAST payment date (a row can collect two).
                                var payDate = PaymentSchedule.PaymentDate(statedNextPayment!.Value, payEvery,
                                    firstProjDate!.Value, paymentsMade + Math.Max(paymentsHere, 1) - 1);
                                var remains = beginBalance > 0 ? Math.Clamp(balance / beginBalance, 0.0, 1.0) : 0.0;
                                double tailI = 0, tailN = 0, tailF = 0;
                                foreach (var span in unpaid)
                                {
                                    if (span.To <= payDate || span.To <= span.From) continue;
                                    var after = (span.To - (payDate > span.From ? payDate : span.From)).TotalDays
                                                / (span.To - span.From).TotalDays;
                                    tailI += span.I * after;
                                    tailN += span.N * after;
                                    tailF += span.F * after;
                                }

                                interest = (interest - tailI) * (1.0 - defaulting);
                                netInterest = (netInterest - tailN) * (1.0 - defaulting);
                                effectiveServiceFee = (effectiveServiceFee - tailF) * (1.0 - defaulting);
                                accruedInterest = tailI * remains;
                                accruedNetInterest = tailN * remains;
                                accruedServiceFee = tailF * remains;
                                unpaid.Clear();
                                if (payDate < rowTo)
                                {
                                    unpaid.Add((payDate, rowTo, accruedInterest, accruedNetInterest, accruedServiceFee));
                                    carriedAtRate = annRatePct;
                                }
                            }
                            else
                            {
                                if (maturesOnDate)
                                {
                                    // Paid to the maturity date: the accrual after it never existed.
                                    foreach (var span in unpaid)
                                    {
                                        if (span.To <= maturityDate!.Value || span.To <= span.From) continue;
                                        var after = (span.To - (maturityDate.Value > span.From ? maturityDate.Value : span.From)).TotalDays
                                                    / (span.To - span.From).TotalDays;
                                        interest -= span.I * after;
                                        netInterest -= span.N * after;
                                        effectiveServiceFee -= span.F * after;
                                    }
                                }

                                unpaid.Clear();
                                interest *= 1.0 - defaulting;
                                netInterest *= 1.0 - defaulting;
                                effectiveServiceFee *= 1.0 - defaulting;
                            }

                            if (paymentRow) paymentsMade += Math.Max(paymentsHere, 1);
                        }
                    }
                    else
                    {
                        interest = 0;
                        netInterest = 0;
                        effectiveServiceFee = 0;
                    }
                }

                // The interest reserve (see the parameter): a day of this payment's net interest is
                // withheld; the servicing fee is paid in full.
                if (reserveDeposits != null && accruesActual360 && netInterest > 0 && WithholdsInterestReserve(rowTo))
                {
                    var withheld = netInterest / (actual360Fractions![period] * 360.0);
                    interest -= withheld;
                    netInterest -= withheld;
                    reserveDeposits[period] += withheld;
                }

                // Aggregate results into period arrays
                resultBeginBalance[period] += beginBalance;
                resultBalance[period] += balance;
                resultScheduledPrincipal[period] += scheduledPrincipalOut;
                resultUnscheduledPrincipal[period] += unscheduledPrincipal;
                resultPrepaymentPenalty[period] += prepaymentPenalty;
                resultInterest[period] += interest;
                resultNetInterest[period] += netInterest;
                resultServiceFee[period] += effectiveServiceFee;
                resultDefaultedPrincipal[period] += defaultedPrincipal;
                // Recovery lag (graam-harmony #3449): a period-t default's recovery
                // lands at t + lag (the liquidation timeline). Recoveries whose
                // lagged period falls beyond the projection horizon are truncated.
                var recoveryPeriod = period + assetRecoveryLag;
                if (recoveryPeriod < maxPeriods)
                {
                    resultRecoveryPrincipal[recoveryPeriod] += recoveryPrincipal;
                    // The loan is liquidated when its recovery arrives, and the loss is realized
                    // then: (defaulted − recovered) on the defaulted principal, in one period.
                    // Realized at default instead, the notes were written down by the gross
                    // default and the later recovery was paid out with nothing to offset it.
                    // A recovery past the horizon is truncated, and so is the wait: that default
                    // is liquidated in its own period with no recovery, as before.
                    if (recoveryPeriod != period && defaultedPrincipal != 0)
                    {
                        results.PendingLiquidationChange[period] += defaultedPrincipal;
                        results.PendingLiquidationChange[recoveryPeriod] -= defaultedPrincipal;
                    }
                }
                resultDelinqBalance[period] += delinqBalance;
                resultUnAdvancedPrincipal[period] += unadvPrincipal;
                resultUnAdvancedInterest[period] += unadvInterest;
                // Advanced and unadvanced are now the two halves of one delinquent
                // slice, so `advanced + unadvanced == slice` holds exactly for both
                // P and I. The old form added `unadvPrincipal` back to an already
                // docked `schedPrinMdr`, which double-counted once the docking is
                // gone. Reporting-only either way (#4481 §1.1).
                resultAdvancedPrincipal[period] += schedPrinMdr * del * delAdvPrin;
                resultAdvancedInterest[period] += (interest - effectiveServiceFee) * del * delAdvInt;
                resultForbearanceRecovery[period] += forbearanceRecovery;
                resultForbearanceLiquidated[period] += forbearanceLiquidated;
                resultAccumForbearance[period] += forbearanceAmt;

                // Handle end of projection
                if (absT == endTime && balance > 0)
                {
                    resultUnscheduledPrincipal[period] += balance;
                    balance = 0;
                    break;
                }
            }
        }

        if (reserveDeposits != null)
            ReleaseInterestReserve(reserveDeposits, results, firstProjDate!.Value);

        results.ComputeNumberOfPeriods();
        return results;
    }

    /// <summary>
    ///     Whether the payment in the period dated <paramref name="periodDate" /> funds the interest
    ///     reserve: January's, except in a leap year, and February's. They pay the 31 days of December
    ///     and January; withholding a day from each (from January's alone in a leap year) leaves the
    ///     reserve the days March's payment needs to pay 30 for February's 28 (29).
    /// </summary>
    public static bool WithholdsInterestReserve(DateTime periodDate) =>
        periodDate.Month == 2 || (periodDate.Month == 1 && !DateTime.IsLeapYear(periodDate.Year));

    /// <summary>
    ///     Pay the reserve out: what was withheld is added back to the interest of the next March
    ///     period, or of the group's last period (its final distribution) if that comes first.
    /// </summary>
    private static void ReleaseInterestReserve(double[] deposits, CashflowResultArrays results,
        DateTime firstProjDate)
    {
        var last = Array.FindLastIndex(results.BeginBalance, b => b > 0);
        double held = 0;
        for (var p = 0; p <= last; p++)
        {
            held += deposits[p];
            if (held <= 0 || (firstProjDate.AddMonths(p).Month != 3 && p != last))
                continue;
            results.Interest[p] += held;
            results.NetInterest[p] += held;
            held = 0;
        }
    }

    /// <summary>
    ///     Convert a remaining term expressed in months into a count of whole
    ///     payment periods for the amortization schedule. At monthsPerPeriod = 1
    ///     (monthly) this returns the month count unchanged, so the monthly path
    ///     is byte-for-byte identical. A partial final period rounds up to one
    ///     whole period.
    /// </summary>
    private static int RemainingPeriods(int remainingMonths, int monthsPerPeriod)
    {
        if (monthsPerPeriod <= 1)
            return remainingMonths;
        if (remainingMonths <= 0)
            return 0;
        return (remainingMonths + monthsPerPeriod - 1) / monthsPerPeriod;
    }

    private static double AmortizingPayment(double balance, double monthlyRate, int remainingTerm)
    {
        if (remainingTerm <= 0)
            return balance;
        if (monthlyRate <= 0)
            return balance / remainingTerm;

        return balance * (monthlyRate * Math.Pow(1 + monthlyRate, remainingTerm)) /
               (Math.Pow(1 + monthlyRate, remainingTerm) - 1);
    }
}
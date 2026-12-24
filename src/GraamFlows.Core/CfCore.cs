using GraamFlows.AssetCashflowEngine;
using GraamFlows.Domain;
using GraamFlows.Factories;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.Functions;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Objects.Util;
using GraamFlows.RulesEngine;
using GraamFlows.Util;
using GraamFlows.Waterfall.MarketTranche;
using GraamFlows.Waterfall.Structures;
using Task = System.Threading.Tasks.Task;

namespace GraamFlows;

public class CfCore
{
    public CfCore(DateTime firstProjectionDate, IDeal deal)
    {
        FirstProjectionDate = firstProjectionDate;
        Deal = deal;
        CashflowEngine = WaterfallFactory.GetWaterfall(deal.CashflowEngine);
    }

    public IWaterfall CashflowEngine { get; }

    public IDeal Deal { get; }
    public DateTime FirstProjectionDate { get; }

    public CollateralCashflows GenerateAssetCashflows(IRateProvider rateProvider, IAssumptionMill assumps)
    {
        // Extract pool age offset and WAM if available (for ABS prepayment calculation)
        var dealAssumps = assumps as Assumptions.DealLevelAssumptions;
        var poolAgeOffset = dealAssumps?.PoolAgeOffset ?? 0;
        var wam = dealAssumps?.WeightedAverageRemainingTerm ?? 0;

        var dealCashflows = GenerateAssetCashflows(Deal.Assets, FirstProjectionDate,
            g => Deal.DealTriggers.EarliestMandatoryDateRedemption(g),
            assumps.GetAssumptionsForAsset, rateProvider, assumps.Threads, assumps.DisplayAssetCashflows,
            poolAgeOffset, wam);

        // Revolving / reinvesting collateral pool (graam-flows#49). Additive:
        // only runs when the deal carries a ReinvestmentConfig, so the static
        // (non-reinvesting) path is untouched. Reinvested collateral reuses the
        // deal's assumptions (resolved off a sample template asset).
        if (Deal.InterestDiversion != null)
            throw new NotSupportedException(
                $"Deal {Deal.DealName}: interestDiversion buys collateral with diverted interest, which " +
                "needs the waterfall and the reinvestment loop run to a fixed point " +
                "(CfCore.RunReinvestingWaterfall). This path builds collateral before any waterfall " +
                "runs, so the diverted cash would buy nothing; run the deal through the waterfall " +
                "endpoint with posted collateral.");
        if (Deal.ReinvestmentConfig is { } reinvestCfg && reinvestCfg.Templates.Count > 0)
        {
            var sampleAsset = BuildReinvestAsset(reinvestCfg.Templates[0], 1.0, FirstProjectionDate, rateProvider, 0);
            var reinvestAssumps = assumps.GetAssumptionsForAsset(sampleAsset);
            var basePool = dealCashflows.PeriodCashflows.ToList();
            foreach (var cf in BuildReinvestment(
                         basePool, reinvestCfg, FirstProjectionDate, reinvestAssumps, rateProvider,
                         isPaymentDate: PayCalendar.DistributionDates(Deal)).Cashflows)
                dealCashflows.AddPeriodCashflow(cf);
        }

        // Formulas are interpreted on demand against a per-executor RulesHost, so there is no per-deal
        // assembly to compile ahead of time.
        return dealCashflows;
    }

    public static CollateralCashflows GenerateAssetCashflows(IList<IAsset> assets, DateTime firstProjDate,
        Func<string, DateTime> redempDateFunc,
        Func<IAsset, IAssetAssumptions> assumpFunc, IRateProvider rateProvider, int threads = 1,
        bool displayAssetCf = false, int poolAgeOffset = 0, int wam = 0,
        Func<DateTime, DateTime>? collectionCutoff = null, DateTime? interestAccrualStart = null,
        bool interestReserve = false)
    {
        var groupedAssets = assets.GroupBy(asset => asset.GroupNum);
        var dealCashflows = new CollateralCashflows(displayAssetCf);
        var startTime = DateUtil.CalcAbsT(firstProjDate);

        foreach (var group in groupedAssets)
        {
            var groupNum = group.Key;
            var groupAssets = group.ToList();
            var endDate = redempDateFunc?.Invoke(groupNum) ?? firstProjDate.AddYears(50);
            var endTime = DateUtil.CalcAbsT(endDate);
            var maxPeriods = Math.Min(endTime - startTime + 1, 720);

            // A stated payment schedule replaces the level payment and its calendar; refuse the
            // features it would only half-honour before anything reads them.
            foreach (var a in groupAssets)
                StatedPayments.Validate(a);

            // An asset's payment rows (PaymentSchedule), placed before the arrays read them: every
            // less-than-monthly asset, and a monthly one that states its next payment date (it is
            // paid the interest accrued to that date, so its payment row has to be known).
            foreach (var a in groupAssets.Where(a =>
                         PaymentSchedule.MonthsBetween(a.PaymentFrequency) > 1 || a.NextPaymentDate != null))
                a.FirstPaymentAbsT ??= PaymentSchedule.FirstPaymentAbsT(a, firstProjDate, maxPeriods, collectionCutoff);
            // A stated maturity date is the asset's maturity (sets its term), placed like a payment.
            foreach (var a in groupAssets.Where(a => a.MaturityDate != null))
                PaymentSchedule.ApplyMaturityDate(a, firstProjDate, maxPeriods, collectionCutoff);

            // Convert assets to parallel arrays
            var assetData = new AssetDataArrays(groupAssets);
            // A stated calendar's payments, placed one at a time (the cutoff moves with weekends and
            // holidays); its first payment row is the first of them.
            for (var i = 0; i < groupAssets.Count; i++)
            {
                if (groupAssets[i].NextPaymentDate is not { } stated) continue;
                // With the tape's as-of date, only the asset's payments count (`PaymentSchedule.IsPayment`).
                // Without it the schedule runs on as before: measured against a reference model, dropping
                // only the dates past maturity, without the grid, moved the pool further from it.
                var asOf = groupAssets[i].RemainingTermAsOfDate;
                var counts = PaymentSchedule.PaymentRowCounts(stated, assetData.PaymentMonths[i], firstProjDate,
                    maxPeriods, collectionCutoff, asOf != null ? groupAssets[i].MaturityDate : null, asOf);
                assetData.PaymentRowCounts[i] = counts;
                var first = Array.FindIndex(counts, c => c > 0);
                assetData.FirstPaymentAbsT[i] = startTime + (first >= 0 ? first : maxPeriods);
            }

            // Per-asset assumption resolution (graam-flows#5). Previously this
            // code called assumpFunc only on the first asset and applied those
            // assumptions to every asset in the group. The IAssumptionMill
            // abstraction was already keyed by asset, but the engine was
            // discarding the per-asset signal before the amortizer saw it.
            // Now we resolve each asset's IAssetAssumptions independently and
            // build a per-asset row in each rate matrix. Uniform-per-group
            // callers still work transparently: every row ends up identical
            // (and BuildAssumptionArray is cheap).
            var assetAssumps = new IAssetAssumptions[groupAssets.Count];
            for (var i = 0; i < groupAssets.Count; i++)
                assetAssumps[i] = assumpFunc?.Invoke(groupAssets[i]);

            // PrepaymentType (ABS-vs-SMM-vs-CPR conversion path) and DefaultType
            // (CDR de-annualize vs. MDR direct monthly hazard) are resolved
            // per-asset inside the loop below, off each asset's own
            // IAssetAssumptions. Previously these were resolved once from the
            // first asset and applied to the whole group, which silently
            // mis-converted any asset whose mode differed from asset[0]'s
            // (graam-flows#15). The per-asset loop already exists (graam-flows#5),
            // so per-asset resolution is the natural home. harmony #1226.

            // Build per-asset assumption matrices. Each is jagged double[][]:
            // outer index is asset (aligned to groupAssets / assetData),
            // inner index is period. For ABS prepayment type, use the
            // time-varying ABS-to-SMM conversion (formula docs above on
            // BuildAbsAssumptionArray). All other rate types use the standard
            // annual→monthly conversion.
            var assetCount = groupAssets.Count;
            var smmTime = new double[assetCount][];
            var mdrTime = new double[assetCount][];
            var sevTime = new double[assetCount][];
            var delTime = new double[assetCount][];
            var delAdvIntTime = new double[assetCount][];
            var delAdvPrinTime = new double[assetCount][];
            var forbRecovPpayTime = new double[assetCount][];
            var forbRecovMaturityTime = new double[assetCount][];
            var forbRecovDefaultTime = new double[assetCount][];

            // Recovery lag (months) per asset — recoveries land at t + lag
            // (graam-harmony #3449). Left null when every asset is zero-lag so the
            // amortizer keeps the same-period fast path.
            int[]? recoveryLag = null;

            // Delinquency on the ORIGINAL balance (DelinqRateTypeEnum.PctOrigBal), per asset.
            // Left null when no asset asks for it, so the amortizer keeps the current-balance path.
            bool[]? delinqOnOriginal = null;

            // ORIGMDR default series (monthly fraction of ORIGINAL balance),
            // per-asset. Allocated lazily so groups with no ORIGMDR asset keep
            // the null fast-path in the amortizer. Elements stay null for
            // assets using CDR/MDR.
            double[][]? origMdrTime = null;

            // Prepayment penalty percent by row, per asset (IAsset.PrepaymentPenalties). Elements
            // stay null for assets that state none.
            double[]?[]? penaltyPctTime = null;

            for (var i = 0; i < assetCount; i++)
            {
                var aa = assetAssumps[i];

                // Resolve each asset's prepay/default mode from its own
                // assumptions so a heterogeneous group converts each asset
                // correctly (graam-flows#15).
                var prepaymentType = aa?.PrepaymentType ?? Objects.TypeEnum.PrepaymentTypeEnum.CPR;
                var defaultType = aa?.DefaultType ?? Objects.TypeEnum.DefaultTypeEnum.CDR;

                // Prepay: ABS uses the time-varying ABS→SMM conversion; SMM is a
                // direct monthly hazard (no de-annualization, harmony #1226); PSA is a
                // speed on the standard ramp, read at each asset's own age;
                // CPR/PercentCPR de-annualize the annual rate as before.
                smmTime[i] = prepaymentType switch
                {
                    Objects.TypeEnum.PrepaymentTypeEnum.ABS =>
                        BuildAbsAssumptionArray(aa?.Prepayment, maxPeriods, startTime, poolAgeOffset, wam),
                    Objects.TypeEnum.PrepaymentTypeEnum.SMM =>
                        BuildAssumptionArray(aa?.Prepayment, maxPeriods, startTime, false),
                    Objects.TypeEnum.PrepaymentTypeEnum.PSA =>
                        PsaRamp.MonthlyHazards(aa?.Prepayment, maxPeriods, startTime,
                            PsaRamp.FirstRowAge(groupAssets[i], startTime)),
                    _ => BuildAssumptionArray(aa?.Prepayment, maxPeriods, startTime, true)
                };
                // CPY: the CPR row, held at zero until the asset's call protection ends. Before the
                // payment calendar below concentrates it, as a per-asset CPR vector would be.
                if (prepaymentType == Objects.TypeEnum.PrepaymentTypeEnum.CPY)
                    CallProtection.HoldUntilOpen(smmTime[i], groupAssets[i], startTime);
                // Default: MDR is a direct monthly hazard (no de-annualization,
                // harmony #1226); CDR de-annualizes the annual rate as before.
                // ORIGMDR is a monthly rate on the ORIGINAL balance — also
                // already-monthly (no de-annualization), but applied against
                // original (not current) balance inside the amortizer, so it
                // travels in its own series and mdrTime is zeroed for the asset.
                if (defaultType == Objects.TypeEnum.DefaultTypeEnum.ORIGMDR)
                {
                    origMdrTime ??= new double[assetCount][];
                    origMdrTime[i] = BuildAssumptionArray(aa?.DefaultRate, maxPeriods, startTime, false);
                    mdrTime[i] = new double[maxPeriods];
                }
                else
                {
                    mdrTime[i] = BuildAssumptionArray(aa?.DefaultRate, maxPeriods, startTime,
                        defaultType != Objects.TypeEnum.DefaultTypeEnum.MDR);
                }
                sevTime[i] = BuildAssumptionArray(aa?.Severity, maxPeriods, startTime, false, 100.0);
                var assetLag = aa?.RecoveryLag ?? 0;
                if (assetLag > 0)
                {
                    recoveryLag ??= new int[assetCount];
                    recoveryLag[i] = assetLag;
                }
                delTime[i] = BuildAssumptionArray(aa?.DelinqRate, maxPeriods, startTime, false, 100.0);
                if (aa?.DelinqRateType == Objects.TypeEnum.DelinqRateTypeEnum.PctOrigBal)
                {
                    delinqOnOriginal ??= new bool[assetCount];
                    delinqOnOriginal[i] = true;
                }
                // Advancing is a PERCENT, like severity (:176) and delinquency (:183)
                // above — divisor 100, not 1.0 (graam-harmony #4481 §1). The amortizer
                // consumes these as fractions (`1 - delAdvInt`), so a divisor of 1.0
                // made `advancing = 100` mean 100x rather than 100%: `1 - 100 = -99`.
                // Measured on a 100k/6%/360 loan at dq=5, advancing=100, that reported
                // interest at 5.95x the true coupon, minted advanced P&I at 5x, and
                // paid the loan off at month 333 instead of 360. The only value that
                // meant "advance everything" was `1`.
                delAdvIntTime[i] = BuildAssumptionArray(aa?.DelinqAdvPctInt, maxPeriods, startTime, false, 100.0, 100.0);
                delAdvPrinTime[i] = BuildAssumptionArray(aa?.DelinqAdvPctPrin, maxPeriods, startTime, false, 100.0, 100.0);
                forbRecovPpayTime[i] = BuildForbearanceArray(aa?.ForbearanceRecoveryPrepay, maxPeriods, startTime, -1.0);
                forbRecovMaturityTime[i] = BuildForbearanceArray(aa?.ForbearanceRecoveryMaturity, maxPeriods, startTime, 1.0);
                // The percent of a voluntary prepayment the asset pays as a penalty, by row. Left
                // null when no asset states a schedule, so the amortizer books no penalty.
                if (PrepaymentPenalties.PctByRow(groupAssets[i], startTime, maxPeriods) is { } penaltyPct)
                {
                    penaltyPctTime ??= new double[assetCount][];
                    penaltyPctTime[i] = penaltyPct;
                }
                forbRecovDefaultTime[i] = BuildForbearanceArray(aa?.ForbearanceRecoveryDefault, maxPeriods, startTime, -1.0);

                // A quarterly / semi-annual asset prepays and defaults on its payment rows only; so does
                // a monthly one that states its payment date (from its first payment on).
                var statedCalendar = assetData.NextPaymentDate[i] != null;
                if (assetData.PaymentMonths[i] > 1 || statedCalendar)
                {
                    if (prepaymentType == Objects.TypeEnum.PrepaymentTypeEnum.ABS ||
                        defaultType == Objects.TypeEnum.DefaultTypeEnum.ORIGMDR)
                        throw new NotSupportedException(
                            $"Asset {groupAssets[i].AssetId}: a less-than-monthly payment calendar is not " +
                            "supported with ABS prepayment or ORIGMDR defaults.");
                    // The row the loan matures in (its term from origination), for a stated calendar.
                    int? maturityRow = statedCalendar
                        ? assetData.OriginalDate[i] + assetData.OriginalAmortizationTerm[i] - startTime
                        : null;
                    // ... and the months of hazard its maturity carries, on the grid its remaining term
                    // is counted on, when the tape's as-of date is given.
                    int? stubMonths = statedCalendar && groupAssets[i].RemainingTermAsOfDate is { } asOf &&
                                      groupAssets[i].MaturityDate is { } maturity
                        ? PaymentSchedule.MaturityStubMonths(groupAssets[i].NextPaymentDate!.Value,
                            assetData.PaymentMonths[i], firstProjDate, maturity, asOf)
                        : null;
                    PaymentSchedule.Concentrate(smmTime[i], startTime, assetData.FirstPaymentAbsT[i],
                        assetData.PaymentMonths[i], statedCalendar, assetData.PaymentRowCounts[i], maturityRow,
                        stubMonths);
                    PaymentSchedule.Concentrate(mdrTime[i], startTime, assetData.FirstPaymentAbsT[i],
                        assetData.PaymentMonths[i], statedCalendar, assetData.PaymentRowCounts[i], maturityRow,
                        stubMonths);
                }
            }

            // Build market rate arrays
            var allMarketRates = BuildMarketRateArrays(rateProvider, firstProjDate, maxPeriods,
                assets.Select(a => a.IndexName));

            // Run the high-performance cashflow generator
            var results = Amortizer.GenerateCashflows(
                assetData,
                startTime,
                endTime,
                smmTime,
                mdrTime,
                sevTime,
                delTime,
                delAdvIntTime,
                delAdvPrinTime,
                forbRecovPpayTime,
                forbRecovMaturityTime,
                forbRecovDefaultTime,
                allMarketRates,
                origMdrTime: origMdrTime,
                recoveryLag: recoveryLag,
                actual360Fractions: assetData.Actual360.Any(a => a)
                    ? AccrualBasisParser.Actual360Fractions(firstProjDate, maxPeriods)
                    : null,
                firstProjDate: firstProjDate,
                interestAccrualStart: interestAccrualStart,
                interestReserve: interestReserve,
                delinqOnOriginal: delinqOnOriginal,
                penaltyPctTime: penaltyPctTime);

            // Convert results to PeriodCashflows and add to deal cashflows
            var periodCashflows = results.ToPeriodCashflows(firstProjDate, groupNum);
            foreach (var periodCf in periodCashflows) dealCashflows.AddPeriodCashflow(periodCf);
        }

        return dealCashflows;
    }

    /// <summary>
    ///     Build assumption array from IAnchorableVector, converting annual rates to monthly if needed.
    /// </summary>
    private static double[] BuildAssumptionArray(IAnchorableVector vector, int maxPeriods, int startTime,
        bool convertToMonthly, double divisor = 100.0, double defaultValue = 0.0)
    {
        var result = new double[maxPeriods];

        for (var period = 0; period < maxPeriods; period++)
        {
            var value = vector?.ValueAt(period, startTime + period) ?? defaultValue;

            if (convertToMonthly)
                // Convert annual rate (CPR/CDR) to monthly rate (SMM/MDR).
                // The de-annualization lives in MathUtil so the >= 100 case returns a
                // saturated 1.0 instead of Math.Pow(negative, 1/12) = NaN, which the
                // amortizer's Math.Clamp(smm, 0, 1) cannot clamp (graam-harmony #4476).
                // The in-range expression is unchanged, so tie-out numbers do not move.
                result[period] = MathUtil.AnnualPercentToMonthlyHazard(value);
            else
                result[period] = value / divisor;
        }

        return result;
    }

    /// <summary>
    ///     Build assumption array for ABS prepayment type using the time-varying ABS-to-SMM conversion.
    ///
    ///     Base formula: SMM = 100 * ABS / (100 - ABS * (n - 1))
    ///
    ///     When WAM (weighted average remaining term) is provided and ABS rate is high (>= 1.5%),
    ///     applies a partial amortization adjustment to prevent the formula from underestimating
    ///     SMM at later periods. The adjustment is scaled by the ABS rate to be more aggressive
    ///     at higher speeds where the base formula's assumptions break down.
    /// </summary>
    /// <param name="vector">The ABS rate vector</param>
    /// <param name="maxPeriods">Maximum number of periods</param>
    /// <param name="startTime">Start time for the vector</param>
    /// <param name="poolAgeOffset">Pool age offset in months (weighted average WALA) to account for seasoning</param>
    /// <param name="wam">Weighted average remaining term in months (0 = no amortization adjustment)</param>
    /// <param name="defaultValue">Default value if vector is null</param>
    private static double[] BuildAbsAssumptionArray(IAnchorableVector vector, int maxPeriods, int startTime,
        int poolAgeOffset = 0, int wam = 0, double defaultValue = 0.0)
    {
        var result = new double[maxPeriods];

        for (var period = 0; period < maxPeriods; period++)
        {
            var abs = vector?.ValueAt(period, startTime + period) ?? defaultValue;

            if (abs <= 0)
            {
                result[period] = 0;
                continue;
            }

            // n is the period number (1-indexed) plus pool age offset for seasoning
            // For a pool with WALA = poolAgeOffset, the effective age at projection period 0 is (poolAgeOffset + 1)
            var n = period + 1 + poolAgeOffset;

            // Convert ABS to SMM using the time-varying formula
            // SMM = 100 * ABS / (100 - ABS * (n - 1))
            var denominator = 100.0 - abs * (n - 1);

            if (denominator <= 0)
            {
                // At this point, the formula suggests 100% prepayment
                result[period] = 1.0;
            }
            else
            {
                var smm = 100.0 * abs / denominator;


                // Cap SMM at 100%
                result[period] = Math.Min(smm / 100.0, 1.0);
            }
        }

        return result;
    }

    /// <summary>
    ///     Build raw ABS rate array (as decimal fraction of original balance per period).
    ///     For ABS prepay, the rate represents what percentage of ORIGINAL balance to prepay each period.
    ///     E.g., 2.0% ABS means prepay 2% of original balance each period = 0.02 in the array.
    /// </summary>
    private static double[] BuildRawAbsArray(IAnchorableVector vector, int maxPeriods, int startTime,
        double defaultValue = 0.0)
    {
        var result = new double[maxPeriods];

        for (var period = 0; period < maxPeriods; period++)
        {
            var abs = vector?.ValueAt(period, startTime + period) ?? defaultValue;
            // Convert from percentage to decimal (e.g., 2.0 -> 0.02)
            result[period] = abs / 100.0;
        }

        return result;
    }

    /// <summary>
    ///     Build forbearance recovery array with special default handling.
    /// </summary>
    private static double[] BuildForbearanceArray(IAnchorableVector vector, int maxPeriods, int startTime,
        double defaultValue)
    {
        var result = new double[maxPeriods];

        for (var period = 0; period < maxPeriods; period++)
        {
            var value = vector?.ValueAt(period, startTime + period) ?? -1.0;
            result[period] = value > 0 ? value / 100.0 : defaultValue;
        }

        return result;
    }

    /// <summary>
    ///     Build market rate arrays for all rate indices.
    /// </summary>
    private static double[][] BuildMarketRateArrays(IRateProvider rateProvider, DateTime firstProjDate, int maxPeriods,
        IEnumerable<MarketDataInstEnum> usedInsts)
    {
        if (rateProvider == null)
            return null;

        // One per-period rate row per index, indexed by the MarketDataInstEnum
        // ordinal so the amortizer's `allMarketRates[(int)asset.IndexName]` lookup
        // is always in bounds. Sizing to the enum's full range (rather than only
        // the 5 Libor rows the previous version built) is what lets Swap- and
        // SOFR-indexed ARMs reset off their curve instead of throwing an
        // IndexOutOfRange or silently reading a never-populated row (graam-flows#37).
        //
        // NB: use a plain loop with direct enum→int casts — NOT LINQ
        // (Cast<int>()/Max()). The published server runtime throws
        // "Entry point was not found" on that LINQ path, so every CalcCollateral
        // call (this method runs for all of them) 400'd. Plain array/enum ops are
        // safe under that runtime; unit tests run under the JIT and didn't catch it.
        var insts = Enum.GetValues<MarketDataInstEnum>();

        var maxOrdinal = 0;
        foreach (var inst in insts)
        {
            var ordinal = (int)inst;
            if (ordinal > maxOrdinal) maxOrdinal = ordinal;
        }

        var allRates = new double[maxOrdinal + 1][];
        for (var i = 0; i <= maxOrdinal; i++)
            allRates[i] = new double[maxPeriods];

        // Sweep ONLY the instruments the cohort's assets actually reference.
        // A full-enum sweep is unsafe: MarketDataInstEnum.None means "no index"
        // (fixed-rate), and a MarketData-backed provider (the HTTP path, #62/#64)
        // throws on None — the CLI's flat ConstantRateProvider(5.0) merely masked
        // that by answering everything. The other half of this hazard, an index
        // MarketData's switch did not carry, is gone as of #102: every defined
        // member now round-trips, and only an undefined one throws. Unreferenced rows stay zero and are never
        // read: the amortizer indexes allRates by each asset's own IndexName.
        foreach (var inst in usedInsts.Where(i => i != MarketDataInstEnum.None).Distinct())
        {
            var row = allRates[(int)inst];
            for (var period = 0; period < maxPeriods; period++)
                row[period] = rateProvider.GetRate(inst, firstProjDate.AddMonths(period));
        }

        return allRates;
    }

    public DealCashflows GenerateTrancheCashflows(IAssumptionMill assumps, IRateProvider rateProvider)
    {
        var collatFlows = GenerateAssetCashflows(Deal.Assets, FirstProjectionDate,
            g => Deal.DealTriggers.EarliestMandatoryDateRedemption(g), assumps.GetAssumptionsForAsset,
            rateProvider);

        return GenerateTrancheCashflows(collatFlows, rateProvider, assumps);
    }

    public DealCashflows GenerateTrancheCashflows(CollateralCashflows cashflows, IRateProvider rateProvider,
        IAssumptionMill assumps)
    {
        return CashflowEngine.Waterfall(Deal, rateProvider, FirstProjectionDate, cashflows, assumps,
            new TrancheAllocator());
    }

    /// <summary>
    ///     Revolving / reinvesting collateral pool (graam-flows#49). Cohort
    ///     orchestration: the per-asset amortizer is left untouched. During the
    ///     reinvestment window, eligible principal proceeds buy new collateral
    ///     from the config's templates up to a plain balance target
    ///     (reinvest cash = MIN(available proceeds, MAX(0, target − poolBalance))).
    ///     Each purchase is a fresh cohort projected forward by
    ///     <see cref="Amortizer.GenerateCashflows" />, and the cohorts are summed
    ///     into a "REINVEST" group returned as period cashflows for the caller to
    ///     merge into the collateral totals.
    ///
    ///     Monthly projection only (v1): quarterly reinvestment additionally needs
    ///     the period-indexed axis wiring deferred with graam-flows#46.
    ///     Reinvested collateral reuses one representative assumption set
    ///     (<paramref name="reinvestAssumps" />); ABS / ORIGMDR / forbearance /
    ///     recovery-lag on reinvested collateral are out of scope for v1.
    /// </summary>
    /// <param name="basePool">The already-projected (non-reinvesting) collateral
    /// period cashflows across all groups. Read only.</param>
    /// <summary>
    ///     Deal-level-assumptions convenience for callers outside CfCore (the HTTP
    ///     path, graam-flows#62): resolves the representative reinvest assumptions
    ///     from a sample template asset exactly as GenerateAssetCashflows does,
    ///     then delegates to the core overload. No behavior change for the
    ///     instance path.
    /// </summary>
    public static IList<PeriodCashflows> BuildReinvestmentCashflows(
        IList<PeriodCashflows> basePool, ReinvestmentConfig cfg, DateTime firstProjDate,
        IAssumptionMill assumps, IRateProvider rateProvider)
    {
        return BuildReinvestment(basePool, cfg, firstProjDate, assumps, rateProvider).Cashflows;
    }

    /// <summary>
    ///     As <see cref="BuildReinvestmentCashflows(IList{PeriodCashflows}, ReinvestmentConfig, DateTime, IAssumptionMill, IRateProvider)" />,
    ///     and also returns the purchases the loop made.
    /// </summary>
    public static ReinvestmentResult BuildReinvestment(
        IList<PeriodCashflows> basePool, ReinvestmentConfig cfg, DateTime firstProjDate,
        IAssumptionMill assumps, IRateProvider rateProvider)
    {
        if (cfg.Templates.Count == 0 || basePool == null || basePool.Count == 0)
            return ReinvestmentResult.Empty;
        var sampleAsset = BuildReinvestAsset(cfg.Templates[0], 1.0, firstProjDate, rateProvider, 0);
        var reinvestAssumps = assumps.GetAssumptionsForAsset(sampleAsset);
        return BuildReinvestment(basePool, cfg, firstProjDate, reinvestAssumps, rateProvider);
    }

    /// <summary>
    ///     As the <see cref="IAssetAssumptions" /> overload, resolving the reinvested collateral's
    ///     assumptions from the deal-level ones exactly as <see cref="BuildReinvestment(IList{PeriodCashflows}, ReinvestmentConfig, DateTime, IAssumptionMill, IRateProvider)" /> does.
    /// </summary>
    public static (CollateralCashflows Collateral, IList<ReinvestmentPurchase> Purchases, DealCashflows Waterfall,
        int Passes) RunReinvestingWaterfall(
            IDeal deal, CollateralCashflows posted, ReinvestmentConfig cfg, DateTime firstProjDate,
            IAssumptionMill assumps, IRateProvider rateProvider,
            Func<CollateralCashflows, DealCashflows> runWaterfall)
    {
        var sampleAsset = BuildReinvestAsset(cfg.Templates[0], 1.0, firstProjDate, rateProvider, 0);
        return RunReinvestingWaterfall(deal, posted, cfg, firstProjDate, assumps.GetAssumptionsForAsset(sampleAsset),
            rateProvider, runWaterfall);
    }

    /// <summary>The most passes <see cref="RunReinvestingWaterfall" /> takes before refusing.</summary>
    public const int MaxDiversionPasses = 20;

    /// <summary>
    ///     A reinvesting deal's collateral and waterfall, run to a FIXED POINT when the deal carries
    ///     an interest diversion test (<see cref="InterestDiversionConfig" />).
    ///
    ///     The test's cure buys collateral with interest the waterfall diverts, and that collateral
    ///     changes every later period — so the waterfall cannot settle it alone. Each pass books the
    ///     previous pass's diversions as extra purchase cash on their dates and re-runs the waterfall;
    ///     it stops when the diversions it reports are the ones it was given. One diversion settles in
    ///     two passes; each later diversion that depends on an earlier one adds at most one.
    ///
    ///     Without a diversion test this is one pass: exactly the reinvestment and waterfall the
    ///     caller ran before. Returns the merged collateral the waterfall distributed, the purchases,
    ///     the waterfall, and how many passes it took.
    /// </summary>
    public static (CollateralCashflows Collateral, IList<ReinvestmentPurchase> Purchases, DealCashflows Waterfall,
        int Passes) RunReinvestingWaterfall(
            IDeal deal, CollateralCashflows posted, ReinvestmentConfig cfg, DateTime firstProjDate,
            IAssetAssumptions reinvestAssumps, IRateProvider rateProvider,
            Func<CollateralCashflows, DealCashflows> runWaterfall)
    {
        // Merging collateral MUTATES the posted rows (AddPeriodCashflow keeps the first row object
        // per date and adds into it) and the waterfall writes onto them too, so a second pass over
        // the same objects would start from the first pass's merged pool — measured: the base pool
        // vanished from 2033 on. Pass 1 uses the posted rows exactly as the single-pass path always
        // did; every later pass starts from clones of a snapshot taken before anything ran.
        var pristine = deal.InterestDiversion != null
            ? posted.PeriodCashflows.Select(c => c.Clone()).ToList()
            : null;
        IReadOnlyDictionary<DateTime, double> extra = new Dictionary<DateTime, double>();
        for (var pass = 1; pass <= MaxDiversionPasses; pass++)
        {
            var basePool = pass == 1
                ? posted.PeriodCashflows.ToList()
                : pristine!.Select(c => c.Clone()).ToList();
            var reinvestment = BuildReinvestment(basePool, cfg, firstProjDate, reinvestAssumps, rateProvider, extra,
                PayCalendar.DistributionDates(deal));
            CollateralCashflows collateral;
            if (pass == 1 && reinvestment.Cashflows.Count == 0)
                collateral = posted;
            else
            {
                // The list-ctor CollateralCashflows has no aggregation dict, so rebuild through the
                // aggregating ctor and reuse the engine's own per-(date, group) merge.
                collateral = new CollateralCashflows(saveAssetCf: false);
                foreach (var cf in basePool) collateral.AddPeriodCashflow(cf);
                foreach (var cf in reinvestment.Cashflows) collateral.AddPeriodCashflow(cf);
            }

            var waterfall = runWaterfall(collateral);
            if (deal.InterestDiversion == null)
                return (collateral, reinvestment.Purchases, waterfall, pass);

            var diverted = waterfall.InterestDiversions
                .GroupBy(d => d.Date)
                .ToDictionary(g => g.Key, g => g.Sum(d => d.Diverted));
            var settled = diverted.Count == extra.Count && diverted.All(kv =>
                extra.TryGetValue(kv.Key, out var prior) && Math.Abs(prior - kv.Value) < 0.01);
            if (settled)
                return (collateral, reinvestment.Purchases, waterfall, pass);
            extra = diverted;
        }

        throw new InvalidOperationException(
            $"Deal {deal.DealName}: the interest diversion test did not settle in {MaxDiversionPasses} passes — " +
            "each pass's diversions changed the next. The cashflows are not reported rather than " +
            "reported off an unsettled pass.");
    }

    public static IList<PeriodCashflows> BuildReinvestmentCashflows(
        IList<PeriodCashflows> basePool, ReinvestmentConfig cfg, DateTime firstProjDate,
        IAssetAssumptions reinvestAssumps, IRateProvider rateProvider)
    {
        return BuildReinvestment(basePool, cfg, firstProjDate, reinvestAssumps, rateProvider).Cashflows;
    }

    /// <summary>
    ///     The reinvestment loop. Returns the bought collateral's cashflows — which carry the
    ///     redirect of the principal that paid for them, so merging them into the base pool
    ///     leaves collateral principal NET of purchases — and one <see cref="ReinvestmentPurchase" />
    ///     per period that bought anything.
    /// </summary>
    public static ReinvestmentResult BuildReinvestment(
        IList<PeriodCashflows> basePool, ReinvestmentConfig cfg, DateTime firstProjDate,
        IAssetAssumptions reinvestAssumps, IRateProvider rateProvider,
        IReadOnlyDictionary<DateTime, double>? additionalCash = null,
        Func<DateTime, bool>? isPaymentDate = null)
    {
        cfg.Validate("");
        if (cfg.ReinvestOnPaymentDatesOnly && isPaymentDate == null)
            throw new ArgumentException(
                "ReinvestOnPaymentDatesOnly needs the deal's Payment Dates (isPaymentDate).",
                nameof(isPaymentDate));
        var empty = ReinvestmentResult.Empty;
        if (cfg.Templates.Count == 0 || basePool == null || basePool.Count == 0)
            return empty;

        var startTime = DateUtil.CalcAbsT(firstProjDate);

        // Reinvested collateral joins the pool's primary group (the group holding
        // the most balance) so the liability waterfall pays from it, rather than a
        // phantom group with no DynamicGroup. Deal-level reinvestment pooling all
        // groups' proceeds into one group is a documented v1 simplification.
        var reinvestGroup = basePool
            .GroupBy(c => c.GroupNum)
            .OrderByDescending(g => g.Sum(c => c.BeginBalance))
            .First().Key ?? "1";

        // Base-pool aggregate arrays, indexed by whole-month period from the
        // projection start (monthly v1). Multiple groups sum into the same period.
        var basePeriods = 0;
        foreach (var cf in basePool)
            basePeriods = Math.Max(basePeriods, MonthsBetween(firstProjDate, cf.CashflowDate) + 1);
        if (basePeriods <= 0)
            return empty;

        // The horizon must cover the LAST date reinvestment can occur, not just the reinvestment
        // period end — a post-reinvestment window buys collateral after that date, and collateral
        // bought outside the horizon is silently dropped.
        var windowEndPeriod = MonthsBetween(firstProjDate, cfg.EffectiveEndDate);
        if (windowEndPeriod < 0)
            return empty;

        var maxTerm = cfg.Templates.Max(t => t.TermMonths);
        var horizon = Math.Min(720, Math.Max(basePeriods, windowEndPeriod + maxTerm + 2));

        // The pool's own date for each projection period. Purchases and bought collateral must be
        // dated on it: the merge into the pool is keyed on the exact date, and a pool dated on
        // month-ends does not sit on firstProjDate.AddMonths(t) (Feb 28 + 1 month is Mar 28, not
        // Mar 31). A bought row that misses its period becomes a period of its own carrying the
        // negative principal redirect, and the waterfall distributes principal twice.
        var periodDates = new Dictionary<int, DateTime>();
        var baseBalance = new double[horizon];
        var baseSched = new double[horizon];
        var baseUnsched = new double[horizon];
        var baseRecovery = new double[horizon];
        foreach (var cf in basePool)
        {
            var p = MonthsBetween(firstProjDate, cf.CashflowDate);
            if (p < 0 || p >= horizon) continue;
            periodDates.TryAdd(p, cf.CashflowDate);
            baseBalance[p] += cf.Balance;
            baseSched[p] += cf.ScheduledPrincipal;
            baseUnsched[p] += cf.UnscheduledPrincipal;
            baseRecovery[p] += cf.RecoveryPrincipal;
        }

        var cohortAccum = new CashflowResultArrays(horizon);
        var seq = 0;
        var purchases = new List<ReinvestmentPurchase>();

        // Proceeds collected in the reinvestment period's non-Payment-Date months, waiting for the
        // next Payment Date (ReinvestOnPaymentDatesOnly): (period, scheduled, prepaid, recovered).
        var held = new List<(int T, double Sched, double Unsched, double Recov)>();

        for (var t = 0; t < horizon; t++)
        {
            var date = PeriodDate(periodDates, firstProjDate, t);
            if (date > cfg.EffectiveEndDate) break;
            if (cfg.ReinvestStartDate.HasValue && date < cfg.ReinvestStartDate.Value) continue;

            // Eligibility is per WINDOW, not per deal: past the reinvestment period end the
            // narrower post-reinvestment set applies, so scheduled amortisation stops being
            // reinvested and pays down instead. Read inside the loop for that reason — hoisting
            // it out is what makes the second window collapse into the first.
            var eligible = cfg.EligibleOn(date);

            // Eligible principal proceeds and pool balance at end of period t,
            // across the original pool plus every cohort bought so far.
            var eligSched = eligible.HasFlag(EligibleProceeds.ScheduledPrincipal)
                ? baseSched[t] + cohortAccum.ScheduledPrincipal[t] : 0.0;
            var eligUnsched = eligible.HasFlag(EligibleProceeds.Prepayments)
                ? baseUnsched[t] + cohortAccum.UnscheduledPrincipal[t] : 0.0;
            var eligRecov = eligible.HasFlag(EligibleProceeds.Recoveries)
                ? baseRecovery[t] + cohortAccum.RecoveryPrincipal[t] : 0.0;

            // No intra-period reinvestment: a non-Payment-Date month of the reinvestment period
            // holds its proceeds; the Payment Date spends them with its own. Past the window the
            // pool buys monthly again, and anything still held there (a window that did not end on
            // a Payment Date) was never spent — it pays down, as uninvested collections do.
            var onPaymentDatesOnly = cfg.ReinvestOnPaymentDatesOnly && date <= cfg.ReinvestEndDate;
            if (onPaymentDatesOnly && !isPaymentDate!(date))
            {
                if (eligSched + eligUnsched + eligRecov > 0)
                    held.Add((t, eligSched, eligUnsched, eligRecov));
                continue;
            }

            if (!onPaymentDatesOnly)
                held.Clear();
            var sources = held.Append((T: t, Sched: eligSched, Unsched: eligUnsched, Recov: eligRecov)).ToList();
            held.Clear();
            eligSched = sources.Sum(s => s.Sched);
            eligUnsched = sources.Sum(s => s.Unsched);
            eligRecov = sources.Sum(s => s.Recov);
            var proceeds = eligSched + eligUnsched + eligRecov;

            var available = proceeds * (1.0 - cfg.Holdback);
            var totalBalance = baseBalance[t] + cohortAccum.Balance[t];
            // Uncapped (ReinvestAllEligibleProceeds): every eligible dollar buys collateral.
            var cap = cfg.CapAt(t);
            var gap = cap is { } c ? Math.Max(0.0, c - totalBalance) : double.PositiveInfinity;
            // Cash from outside the principal proceeds (an interest diversion cure) buys collateral
            // on top of them: it is not drawn from collateral principal and is not capped by the
            // target — the indenture deposits it "for the purchase of additional" collateral.
            var extraCash = additionalCash != null && additionalCash.TryGetValue(date, out var x) && x > 0 ? x : 0.0;
            var poolCash = Math.Min(available, gap);
            var reinvestCash = poolCash + extraCash;
            if (reinvestCash < 1.0) continue;

            // Cohorts originate at period t and begin amortizing at t+1. If the
            // purchase can't happen (past the projection horizon, or every
            // template's share is sub-cent), skip the period BEFORE redirecting
            // any principal — otherwise cash would be drawn out of distributable
            // principal with no collateral bought to replace it.
            var cohortStart = t + 1;
            if (cohortStart >= horizon) continue;

            var cohortAssets = new List<IAsset>();
            var cohortTemplates = new List<ReinvestTemplate>();
            var byTemplate = new List<ReinvestmentTemplatePurchase>();
            var totalFace = 0.0;
            var cashSpent = 0.0;
            for (var ti = 0; ti < cfg.Templates.Count; ti++)
            {
                var template = cfg.Templates[ti];
                var cash = reinvestCash * template.AllocationPct / 100.0;
                if (cash < 0.005) continue;
                // Cash buys face at the (par-for-synthetic) purchase price.
                var face = cash / (template.EffectivePrice / 100.0);
                totalFace += face;
                cashSpent += cash;
                cohortAssets.Add(BuildReinvestAsset(template, face, date, rateProvider, seq++));
                cohortTemplates.Add(template);
                byTemplate.Add(new ReinvestmentTemplatePurchase
                {
                    TemplateIndex = ti, CashSpent = cash, FaceBought = face, Price = template.EffectivePrice
                });
            }

            if (cohortAssets.Count == 0) continue;

            // Redirect: the reinvested cash is drawn from this period's eligible
            // principal, so it no longer flows out of the pool to pay liabilities.
            // Reduce distributable principal by the cash actually spent (not
            // reinvestCash — a sub-cent template share buys nothing and stays
            // distributable), split across the eligible sources in proportion to
            // their contribution. The reductions sum to cashSpent exactly
            // (available > 0 here).
            var hb = 1.0 - cfg.Holdback;
            // Only the pool's share of what was spent is drawn from principal.
            var spentFromExtra = cashSpent * (extraCash / reinvestCash);
            var drawFraction = available > 0 ? (cashSpent - spentFromExtra) / available : 0.0;
            // Each month's share is drawn from the month that collected it, so a held month's
            // principal leaves the distributable cash it sat in (the waterfall folds the period's
            // months into its Payment Date, where the two meet).
            foreach (var s in sources)
            {
                cohortAccum.ScheduledPrincipal[s.T] -= s.Sched * hb * drawFraction;
                cohortAccum.UnscheduledPrincipal[s.T] -= s.Unsched * hb * drawFraction;
                cohortAccum.RecoveryPrincipal[s.T] -= s.Recov * hb * drawFraction;
                // Spent, not lost (graam-harmony#5596): carried so both loss formulas add it back.
                cohortAccum.ReinvestedRecoveryPrincipal[s.T] += s.Recov * hb * drawFraction;
            }

            purchases.Add(new ReinvestmentPurchase
            {
                ProjectionPeriod = t,
                CashflowDate = date,
                CashSpent = cashSpent,
                FromScheduledPrincipal = eligSched * hb * drawFraction,
                FromUnscheduledPrincipal = eligUnsched * hb * drawFraction,
                FromRecoveryPrincipal = eligRecov * hb * drawFraction,
                FromAdditionalCash = spentFromExtra,
                FaceBought = totalFace,
                ProceedsAvailable = available,
                PoolBalanceBefore = totalBalance,
                TargetBalance = cap,
                ByTemplate = byTemplate
            });

            // The purchased collateral appears at the end of period t: this
            // replaces the redirected principal in the pool balance (exactly, at
            // par; a discount purchase adds the small accretion of face over cash).
            cohortAccum.Balance[t] += totalFace;
            cohortAccum.AdditionalPurchaseFace[t] += cashSpent > 0 ? totalFace * spentFromExtra / cashSpent : 0.0;
            // The principal proceeds' share: face over cash (zero at par).
            cohortAccum.PurchaseDiscount[t] += cashSpent > 0
                ? totalFace * (cashSpent - spentFromExtra) / cashSpent - (cashSpent - spentFromExtra)
                : 0.0;

            var cohortPeriods = horizon - cohortStart;
            var cohortStartAbsT = startTime + cohortStart;
            var cohortEndAbsT = startTime + horizon - 1;

            var assetData = new AssetDataArrays(cohortAssets);
            var m = BuildReinvestAssumptionMatrices(reinvestAssumps, cohortAssets.Count, cohortPeriods, cohortStartAbsT,
                cohortTemplates.Select(ct => ct.AgeMonths).ToArray());
            // A quarterly template's cohort prepays and defaults on its payment rows. The matrices
            // share one row across the cohort, so a row is copied before it is concentrated.
            for (var ai = 0; ai < cohortAssets.Count; ai++)
            {
                if (assetData.PaymentMonths[ai] <= 1) continue;
                m.Smm[ai] = (double[])m.Smm[ai].Clone();
                m.Mdr[ai] = (double[])m.Mdr[ai].Clone();
                PaymentSchedule.Concentrate(m.Smm[ai], cohortStartAbsT, assetData.FirstPaymentAbsT[ai], assetData.PaymentMonths[ai]);
                PaymentSchedule.Concentrate(m.Mdr[ai], cohortStartAbsT, assetData.FirstPaymentAbsT[ai], assetData.PaymentMonths[ai]);
            }
            var allMarketRates = BuildMarketRateArrays(rateProvider, date, cohortPeriods,
                cohortAssets.Select(a => a.IndexName));

            var cohortResult = Amortizer.GenerateCashflows(
                assetData, cohortStartAbsT, cohortEndAbsT,
                m.Smm, m.Mdr, m.Sev, m.Del, m.DelAdvInt, m.DelAdvPrin, m.ForbP, m.ForbM, m.ForbD,
                allMarketRates,
                // Cohort period p is global period cohortStart + p, so its accrual month is the
                // pool's: the fractions start at the cohort's first projected month.
                actual360Fractions: assetData.Actual360.Any(a => a)
                    ? AccrualBasisParser.Actual360Fractions(firstProjDate.AddMonths(cohortStart), cohortPeriods)
                    : null,
                // A cohort's "original" balance is its purchase balance (BuildReinvestAsset).
                delinqOnOriginal: reinvestAssumps?.DelinqRateType == DelinqRateTypeEnum.PctOrigBal
                    ? Enumerable.Repeat(true, cohortAssets.Count).ToArray()
                    : null);

            // Accumulate the cohort's per-period vectors at the global offset.
            for (var p = 0; p < cohortResult.MaxPeriods; p++)
            {
                var gp = cohortStart + p;
                if (gp >= horizon) break;
                cohortAccum.BeginBalance[gp] += cohortResult.BeginBalance[p];
                cohortAccum.Balance[gp] += cohortResult.Balance[p];
                cohortAccum.ScheduledPrincipal[gp] += cohortResult.ScheduledPrincipal[p];
                cohortAccum.UnscheduledPrincipal[gp] += cohortResult.UnscheduledPrincipal[p];
                cohortAccum.Interest[gp] += cohortResult.Interest[p];
                cohortAccum.NetInterest[gp] += cohortResult.NetInterest[p];
                cohortAccum.ServiceFee[gp] += cohortResult.ServiceFee[p];
                cohortAccum.DefaultedPrincipal[gp] += cohortResult.DefaultedPrincipal[p];
                cohortAccum.RecoveryPrincipal[gp] += cohortResult.RecoveryPrincipal[p];
                cohortAccum.PendingLiquidationChange[gp] += cohortResult.PendingLiquidationChange[p];
                cohortAccum.DelinqBalance[gp] += cohortResult.DelinqBalance[p];
                cohortAccum.UnAdvancedPrincipal[gp] += cohortResult.UnAdvancedPrincipal[p];
                cohortAccum.UnAdvancedInterest[gp] += cohortResult.UnAdvancedInterest[p];
                cohortAccum.AdvancedPrincipal[gp] += cohortResult.AdvancedPrincipal[p];
                cohortAccum.AdvancedInterest[gp] += cohortResult.AdvancedInterest[p];
                cohortAccum.ForbearanceRecovery[gp] += cohortResult.ForbearanceRecovery[p];
                cohortAccum.ForbearanceLiquidated[gp] += cohortResult.ForbearanceLiquidated[p];
                cohortAccum.AccumForbearance[gp] += cohortResult.AccumForbearance[p];
            }
        }

        cohortAccum.ComputeNumberOfPeriods();
        if (cohortAccum.NumberOfPeriods == 0)
            return empty;

        var cohortRows = cohortAccum.ToPeriodCashflows(firstProjDate, reinvestGroup);
        for (var period = 0; period < cohortRows.Count; period++)
            cohortRows[period].CashflowDate = PeriodDate(periodDates, firstProjDate, period);
        return new ReinvestmentResult(cohortRows, purchases);
    }

    /// <summary>
    ///     The date of projection period <paramref name="t" /> on the pool's own calendar: the
    ///     pool's row date where it has one, otherwise whole months on from the latest earlier pool
    ///     date (snapped to month-end when that date is a month-end), otherwise
    ///     <paramref name="firstProjDate" /> plus <paramref name="t" /> months.
    /// </summary>
    private static DateTime PeriodDate(IReadOnlyDictionary<int, DateTime> poolDates, DateTime firstProjDate, int t)
    {
        if (poolDates.TryGetValue(t, out var exact))
            return exact;

        var anchorIndex = 0;
        var anchor = firstProjDate;
        var found = false;
        foreach (var (index, date) in poolDates)
        {
            if (index > t || (found && index <= anchorIndex)) continue;
            anchorIndex = index;
            anchor = date;
            found = true;
        }

        var shifted = anchor.AddMonths(t - anchorIndex);
        return anchor.Day == DateTime.DaysInMonth(anchor.Year, anchor.Month)
            ? new DateTime(shifted.Year, shifted.Month, DateTime.DaysInMonth(shifted.Year, shifted.Month))
            : shifted;
    }

    private static int MonthsBetween(DateTime from, DateTime to)
    {
        return (to.Year - from.Year) * 12 + (to.Month - from.Month);
    }

    /// <summary>
    ///     Instantiate a reinvested asset from a template and a face amount,
    ///     originated on <paramref name="originationDate" />. Floating templates
    ///     are resolved to an effective fixed coupon at origination (index +
    ///     margin, after the template's index and life floors) — a v1 approximation that avoids
    ///     the curve-offset a mid-stream cohort would otherwise hit in the ARM path.
    /// </summary>
    private static Asset BuildReinvestAsset(ReinvestTemplate t, double face, DateTime originationDate,
        IRateProvider rateProvider, int seq)
    {
        var couponPct = t.CouponRate;
        if (t.IndexName != MarketDataInstEnum.None && rateProvider != null)
        {
            // The floors bind at the rate this asset is fixed at (see the summary): an index floor
            // floors the index, a life floor the all-in coupon, and the binding one wins.
            var index = rateProvider.GetRate(t.IndexName, originationDate);
            if (t.IndexFloor is { } indexFloor)
                index = Math.Max(index, indexFloor);
            couponPct = index + t.IndexMargin;
            if (t.LifeFloor is { } lifeFloor)
                couponPct = Math.Max(couponPct, lifeFloor);
        }

        // A seasoned level-pay purchase pays its purchase balance off over the payments it has left
        // ("the level scheduled monthly payments for the subsequent hypothetical pools is based on the
        // aggregate principal balance, annual percentage rate and remaining term to maturity as of
        // each subsequent cutoff date"). The amortizer's level payment is the original balance over
        // the whole term, so a seasoned purchase states its payment. New collateral is unchanged.
        var debtService = 0.0;
        if (t.AgeMonths > 0 && t.AmortizationType == AmortizationType.Amortizing)
        {
            var perYear = t.PaymentFrequency > 0 ? t.PaymentFrequency : 12;
            var left = (t.TermMonths - t.AgeMonths) / (12 / perYear);
            var r = couponPct / (perYear * 100.0);
            var pmt = left <= 0 ? face : r <= 0 ? face / left : face * r / (1 - Math.Pow(1 + r, -left));
            debtService = Math.Round(pmt * 100.0) / 100.0;
        }

        return new Asset
        {
            DebtService = debtService,
            AssetName = $"REINVEST_{originationDate:yyyyMM}_{seq}",
            AssetId = $"REINVEST_{originationDate:yyyyMMdd}_{seq}",
            InterestRateType = InterestRateType.FRM,
            AmortizationType = t.AmortizationType,
            AccrualBasis = t.AccrualBasis,
            // Bought collateral pays on its purchase calendar: first payment one period after it.
            PaymentFrequency = t.PaymentFrequency,
            FirstPaymentAbsT = DateUtil.CalcAbsT(originationDate) + PaymentSchedule.MonthsBetween(t.PaymentFrequency),
            // A seasoned purchase originated AgeMonths before it was bought: its remaining term
            // and its ABS prepayment are read from that age.
            OriginalDate = originationDate.AddMonths(-t.AgeMonths),
            OriginalBalance = face,
            CurrentBalance = face,
            BalanceAtIssuance = face,
            OriginalInterestRate = couponPct,
            CurrentInterestRate = couponPct,
            OriginalAmortizationTerm = t.TermMonths,
            ServiceFee = t.ServiceFee,
            IndexName = MarketDataInstEnum.None,
            GroupNum = "REINVEST",
            IsIO = false
        };
    }

    private readonly record struct ReinvestMatrices(
        double[][] Smm, double[][] Mdr, double[][] Sev, double[][] Del,
        double[][] DelAdvInt, double[][] DelAdvPrin,
        double[][] ForbP, double[][] ForbM, double[][] ForbD);

    /// <summary>
    ///     Build the per-asset assumption matrices for a reinvestment cohort from
    ///     a single representative assumption set (every cohort asset shares the
    ///     row). Mirrors the standard (non-ABS, non-ORIGMDR) conversions in the
    ///     base amortization path; forbearance rows are zero (reinvested assets
    ///     carry no forbearance).
    /// </summary>
    private static ReinvestMatrices BuildReinvestAssumptionMatrices(
        IAssetAssumptions aa, int assetCount, int periods, int startAbsT, int[]? ages = null)
    {
        var prepayType = aa?.PrepaymentType ?? PrepaymentTypeEnum.CPR;
        var defaultType = aa?.DefaultType ?? DefaultTypeEnum.CDR;

        // SMM is already-monthly; CPR de-annualizes. PSA ramps from the cohort's purchase: every
        // cohort asset is age 1 in its first row. ABS is a share of each cohort's purchase balance,
        // turned into SMM at the cohort's own age as the base pool's is (the cohort's age when
        // bought, then one more each row) — it was treated CPR-style, which prepays a bought pool
        // at a level hazard instead of a rising one.
        var smmRow = prepayType == PrepaymentTypeEnum.PSA
            ? PsaRamp.MonthlyHazards(aa?.Prepayment, periods, startAbsT, 1)
            : BuildAssumptionArray(aa?.Prepayment, periods, startAbsT,
                prepayType != PrepaymentTypeEnum.SMM);
        // MDR/ORIGMDR are already-monthly; CDR de-annualizes (ORIGMDR treated as
        // a current-balance hazard for reinvested collateral in v1).
        var mdrRow = BuildAssumptionArray(aa?.DefaultRate, periods, startAbsT,
            defaultType == DefaultTypeEnum.CDR);
        var sevRow = BuildAssumptionArray(aa?.Severity, periods, startAbsT, false, 100.0);
        var delRow = BuildAssumptionArray(aa?.DelinqRate, periods, startAbsT, false, 100.0);
        // Divisor 100, matching the primary path (:192-193) and sev/del above.
        // These two are the SECOND copy of the same call and were missed on the
        // first pass — leaving one of two identical sites unfixed is exactly how
        // the original defect survived. Reinvested cohorts became a live path in
        // #63, so this is no longer theoretical.
        var delAdvIntRow = BuildAssumptionArray(aa?.DelinqAdvPctInt, periods, startAbsT, false, 100.0, 100.0);
        var delAdvPrinRow = BuildAssumptionArray(aa?.DelinqAdvPctPrin, periods, startAbsT, false, 100.0, 100.0);
        var zeroRow = new double[periods];

        double[][] Rep(double[] row)
        {
            var m = new double[assetCount][];
            for (var i = 0; i < assetCount; i++) m[i] = row;
            return m;
        }

        var smmMatrix = Rep(smmRow);
        if (prepayType == PrepaymentTypeEnum.ABS)
        {
            var absRows = new Dictionary<int, double[]>();
            for (var i = 0; i < assetCount; i++)
            {
                var age = ages != null && i < ages.Length ? ages[i] : 0;
                if (!absRows.TryGetValue(age, out var row))
                    absRows[age] = row = BuildAbsAssumptionArray(aa?.Prepayment, periods, startAbsT, age);
                smmMatrix[i] = row;
            }
        }

        return new ReinvestMatrices(
            smmMatrix, Rep(mdrRow), Rep(sevRow), Rep(delRow),
            Rep(delAdvIntRow), Rep(delAdvPrinRow),
            Rep(zeroRow), Rep(zeroRow), Rep(zeroRow));
    }

}
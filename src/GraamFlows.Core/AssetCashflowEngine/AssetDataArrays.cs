using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.Util;

namespace GraamFlows.AssetCashflowEngine;

/// <summary>
///     Parallel arrays for asset data - optimized for cache-friendly processing.
///     Converts IList&lt;IAsset&gt; into structure-of-arrays format.
/// </summary>
public class AssetDataArrays
{
    public AssetDataArrays(IList<IAsset> assets)
    {
        AssetCount = assets.Count;

        // Allocate arrays
        OriginalDate = new int[AssetCount];
        OriginalBalance = new double[AssetCount];
        OriginalInterestRate = new double[AssetCount];
        CurrentInterestRate = new double[AssetCount];
        OriginalAmortizationTerm = new int[AssetCount];
        CurrentBalance = new double[AssetCount];
        ServiceFee = new double[AssetCount];
        DebtService = new double[AssetCount];
        AmortizationType = new int[AssetCount];
        Actual360 = new bool[AssetCount];
        PaymentMonths = new int[AssetCount];
        FirstPaymentAbsT = new int[AssetCount];
        NextPaymentDate = new DateTime?[AssetCount];
        MaturityDate = new DateTime?[AssetCount];
        PaymentRowCounts = new int[AssetCount][];
        ScheduledPayments = new double[AssetCount][];
        ScheduledPrincipal = new double[AssetCount];

        InitialAdjustmentPeriod = new int[AssetCount];
        AdjustmentPeriod = new int[AssetCount];
        IndexName = new int[AssetCount];
        IndexMargin = new double[AssetCount];
        LifeAdjustmentCap = new double[AssetCount];
        LifeAdjustmentFloor = new double[AssetCount];
        AdjustmentCap = new double[AssetCount];
        InitialAdjustmentCap = new double[AssetCount];
        SubsequentAdjustmentCap = new double[AssetCount];
        InitialAdjustmentFloor = new double[AssetCount];
        SubsequentAdjustmentFloor = new double[AssetCount];
        IndexLookbackRows = new int[AssetCount];
        RateRounding = new double[AssetCount];
        ServiceFeeDollars = new double[AssetCount];

        IOTerm = new int[AssetCount];
        BalloonAmortizationTerm = new int[AssetCount];
        ForbearanceAmt = new double[AssetCount];

        StepDatesCount = new int[AssetCount];

        // First pass: count total step dates/rates
        var totalSteps = 0;
        for (var i = 0; i < AssetCount; i++)
        {
            var asset = assets[i];
            var stepCount = CountSteps(asset.StepDatesList);
            StepDatesCount[i] = stepCount;
            totalSteps += stepCount;
        }

        StepDatesList = new int[totalSteps];
        StepRatesList = new double[totalSteps];

        // Second pass: populate arrays
        var stepIndex = 0;
        for (var i = 0; i < AssetCount; i++)
        {
            var asset = assets[i];

            OriginalDate[i] = DateUtil.CalcAbsT(asset.OriginalDate);
            OriginalBalance[i] = asset.OriginalBalance;
            OriginalInterestRate[i] = asset.OriginalInterestRate;
            CurrentInterestRate[i] = asset.CurrentInterestRate;
            OriginalAmortizationTerm[i] = asset.OriginalAmortizationTerm;
            CurrentBalance[i] = asset.CurrentBalance;
            ServiceFee[i] = asset.ServiceFee;
            DebtService[i] = asset.DebtService;
            AmortizationType[i] = (int)asset.AmortizationType;
            Actual360[i] = asset.AccrualBasis == Objects.TypeEnum.AccrualBasis.Actual360;
            PaymentMonths[i] = PaymentSchedule.MonthsBetween(asset.PaymentFrequency);
            // Resolved by the caller before this (PaymentSchedule.FirstPaymentAbsT); monthly assets ignore it.
            FirstPaymentAbsT[i] = asset.FirstPaymentAbsT ?? 0;
            NextPaymentDate[i] = asset.NextPaymentDate;
            MaturityDate[i] = asset.MaturityDate;
            ScheduledPayments[i] = StatedPayments.Of(asset);
            ScheduledPrincipal[i] = asset.ScheduledPrincipal is > 0 ? asset.ScheduledPrincipal.Value : 0.0;

            InitialAdjustmentPeriod[i] = asset.InitialAdjustmentPeriod;
            AdjustmentPeriod[i] = asset.AdjustmentPeriod;
            IndexName[i] = (int)asset.IndexName;
            IndexMargin[i] = asset.IndexMargin;
            LifeAdjustmentCap[i] = asset.LifeAdjustmentCap ?? 100.0;
            LifeAdjustmentFloor[i] = asset.LifeAdjustmentFloor ?? 0.0;
            AdjustmentCap[i] = asset.AdjustmentCap ?? 100.0;
            // The initial and subsequent terms each win where they are stated and fall back to the
            // periodic one, whose meaning never changes; an unstated limit downward is none. An asset
            // that sends only AdjustmentCap resets exactly as it did before these fields.
            InitialAdjustmentCap[i] = asset.InitialAdjustmentCap ?? AdjustmentCap[i];
            SubsequentAdjustmentCap[i] = asset.SubsequentAdjustmentCap ?? AdjustmentCap[i];
            var adjustmentFloor = asset.AdjustmentFloor ?? 100.0;
            InitialAdjustmentFloor[i] = asset.InitialAdjustmentFloor ?? adjustmentFloor;
            SubsequentAdjustmentFloor[i] = asset.SubsequentAdjustmentFloor ?? adjustmentFloor;
            IndexLookbackRows[i] = asset.IndexLookbackDays is { } days
                ? (int)Math.Ceiling(days / DaysPerMonth)
                : -1;
            RateRounding[i] = asset.RateRounding ?? 0.0;
            ServiceFeeDollars[i] = asset.ServiceFeeAmount is > 0
                ? asset.ServiceFeeAmount.Value * (asset.LoanCount ?? 1.0)
                : 0.0;

            IOTerm[i] = asset.IOTerm ?? 0;
            BalloonAmortizationTerm[i] = asset.BalloonAmortizationTerm ?? 0;
            ForbearanceAmt[i] = asset.ForbearanceAmt ?? 0;

            // Parse and flatten step dates/rates
            stepIndex = ParseStepData(asset.StepDatesList, asset.StepRatesList, stepIndex);
        }
    }

    public int AssetCount { get; }

    // Core loan data
    public int[] OriginalDate { get; }
    public double[] OriginalBalance { get; }
    public double[] OriginalInterestRate { get; }
    public double[] CurrentInterestRate { get; }
    public int[] OriginalAmortizationTerm { get; }
    public double[] CurrentBalance { get; }
    public double[] ServiceFee { get; }
    public double[] DebtService { get; }

    /// <summary>
    ///     Principal-repayment style per asset, as the underlying int of
    ///     <see cref="GraamFlows.Objects.TypeEnum.AmortizationType" />
    ///     (0 = Amortizing, 1 = Bullet, 2 = PIK). Default 0 keeps the
    ///     scheduled-amortization path.
    /// </summary>
    public int[] AmortizationType { get; }

    /// <summary>
    ///     True where the asset accrues Actual/360 (<see cref="GraamFlows.Objects.TypeEnum.AccrualBasis" />);
    ///     false keeps the 30/360 accrual.
    /// </summary>
    public bool[] Actual360 { get; }

    /// <summary>Months between the asset's payments (1 = monthly). See <see cref="PaymentSchedule" />.</summary>
    public int[] PaymentMonths { get; }

    /// <summary>
    ///     Absolute period of the asset's first payment row (ignored for a monthly asset that states
    ///     no next payment date).
    /// </summary>
    public int[] FirstPaymentAbsT { get; }

    /// <summary>
    ///     The asset's stated next payment date, or null. When stated, each payment pays the interest
    ///     accrued up to its payment DATE, not to the row's date (<see cref="Amortizer" />).
    /// </summary>
    public DateTime?[] NextPaymentDate { get; }

    /// <summary>
    ///     The asset's stated maturity date, or null. Its term was set from it by the caller
    ///     (<see cref="PaymentSchedule.ApplyMaturityDate" />); its last payment accrues only to it.
    /// </summary>
    public DateTime?[] MaturityDate { get; }

    /// <summary>
    ///     Per stated-calendar asset, how many of its payments each projection row collects
    ///     (<see cref="PaymentSchedule.PaymentRowCounts" />); null for other assets, which pay every
    ///     <see cref="PaymentMonths" /> rows from <see cref="FirstPaymentAbsT" />. Set by the caller.
    /// </summary>
    public int[]?[] PaymentRowCounts { get; }

    /// <summary>
    ///     Per asset, its stated scheduled payments by projection row (<see cref="IAsset.ScheduledPayments" />),
    ///     or null for an asset that amortizes on its level payment.
    /// </summary>
    public double[]?[] ScheduledPayments { get; }

    /// <summary>
    ///     Per asset, the fixed principal it pays each period (<see cref="IAsset.ScheduledPrincipal" />),
    ///     or 0 for an asset on its level payment.
    /// </summary>
    public double[] ScheduledPrincipal { get; }

    // ARM data
    public int[] InitialAdjustmentPeriod { get; }
    public int[] AdjustmentPeriod { get; }
    public int[] IndexName { get; }
    public double[] IndexMargin { get; }
    public double[] LifeAdjustmentCap { get; }
    public double[] LifeAdjustmentFloor { get; }
    public double[] AdjustmentCap { get; }

    /// <summary>The rise cap at the first reset (<see cref="IAsset.InitialAdjustmentCap" />), else <see cref="AdjustmentCap" />.</summary>
    public double[] InitialAdjustmentCap { get; }

    /// <summary>The rise cap at every later reset (<see cref="IAsset.SubsequentAdjustmentCap" />), else <see cref="AdjustmentCap" />.</summary>
    public double[] SubsequentAdjustmentCap { get; }

    /// <summary>
    ///     The most the rate may fall at the first reset (<see cref="IAsset.InitialAdjustmentFloor" />), else
    ///     <see cref="IAsset.AdjustmentFloor" />; 100 = no limit.
    /// </summary>
    public double[] InitialAdjustmentFloor { get; }

    /// <summary>
    ///     The most the rate may fall at every later reset (<see cref="IAsset.SubsequentAdjustmentFloor" />),
    ///     else <see cref="IAsset.AdjustmentFloor" />; 100 = no limit.
    /// </summary>
    public double[] SubsequentAdjustmentFloor { get; }

    /// <summary>
    ///     How many rows before a reset its index is read (<see cref="IAsset.IndexLookbackDays" />); -1 when
    ///     unstated, which reads the previous row's index as before the field.
    /// </summary>
    public int[] IndexLookbackRows { get; }

    /// <summary>The increment a reset rate is rounded to (<see cref="IAsset.RateRounding" />); 0 = not rounded.</summary>
    public double[] RateRounding { get; }

    /// <summary>
    ///     The asset's dollar servicing fee per month with every loan outstanding:
    ///     <see cref="IAsset.ServiceFeeAmount" /> x <see cref="IAsset.LoanCount" />; 0 = none.
    /// </summary>
    public double[] ServiceFeeDollars { get; }

    /// <summary>The average month in days, for <see cref="IAsset.IndexLookbackDays" />.</summary>
    public const double DaysPerMonth = 365.25 / 12.0;

    // IO and forbearance
    public int[] IOTerm { get; }

    /// <summary>
    ///     A balloon loan's amortization schedule in months (0 = amortize over the term). See
    ///     <see cref="IAsset.BalloonAmortizationTerm" />.
    /// </summary>
    public int[] BalloonAmortizationTerm { get; }
    public double[] ForbearanceAmt { get; }

    // Step rates - flattened arrays with counts
    public int[] StepDatesCount { get; }
    public int[] StepDatesList { get; }
    public double[] StepRatesList { get; }

    private static int CountSteps(string stepDatesList)
    {
        if (string.IsNullOrEmpty(stepDatesList))
            return 0;

        var count = 1;
        for (var i = 0; i < stepDatesList.Length; i++)
            if (stepDatesList[i] == ',')
                count++;
        return count;
    }

    private int ParseStepData(string stepDatesList, string stepRatesList, int startIndex)
    {
        if (string.IsNullOrEmpty(stepDatesList))
            return startIndex;

        var dates = stepDatesList.Split(',');
        var rates = stepRatesList?.Split(',') ?? Array.Empty<string>();

        for (var i = 0; i < dates.Length; i++)
        {
            if (int.TryParse(dates[i].Trim(), out var date))
                StepDatesList[startIndex] = date;

            if (i < rates.Length && double.TryParse(rates[i].Trim(), out var rate))
                StepRatesList[startIndex] = rate;

            startIndex++;
        }

        return startIndex;
    }
}
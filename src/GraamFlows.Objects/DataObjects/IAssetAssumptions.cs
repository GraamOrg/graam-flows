using GraamFlows.Objects.Functions;
using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.Objects.DataObjects;

public interface IAssetAssumptions
{
    PrepaymentTypeEnum PrepaymentType { get; }
    IRateVector Prepayment { get; }

    DefaultTypeEnum DefaultType { get; }
    IRateVector DefaultRate { get; }

    IRateVector Severity { get; }

    /// <summary>
    ///     Recovery lag in months: recoveries on a period-t default are placed at
    ///     period t + RecoveryLag (the liquidation timeline), per the reference
    ///     calc standard (graam-harmony #3449). 0 = same-period recovery.
    /// </summary>
    int RecoveryLag { get; }

    IRateVector DelinqRate { get; }
    DelinqRateTypeEnum DelinqRateType { get; }

    IRateVector DelinqAdvPctPrin { get; }
    IRateVector DelinqAdvPctInt { get; }

    IRateVector ForbearanceRecoveryPrepay { get; }
    IRateVector ForbearanceRecoveryDefault { get; }
    IRateVector ForbearanceRecoveryMaturity { get; }
}

public interface IYieldCurveAssumptions
{
    List<MarketDataInstEnum> YieldCurveInstruments { get; }
    IInterpolation2D Interpolator { get; }
    IDayCounter DayCounter { get; }
    CompoundingTypeEnum CompoundingType { get; }
    FrequencyTypeEnum Frequency { get; }
}

public interface IAssumptionMill
{
    DateTime SettleDate { get; }
    CompoundingTypeEnum CompoundingMethod { get; }
    IYieldCurveAssumptions YieldCurveAssumptions { get; }
    bool DisplayAssetCashflows { get; }
    int Threads { get; }
    IAssetAssumptions GetAssumptionsForAsset(IAsset asset);
    TriggerForecast GetTriggerForecast(string triggerName, string groupNum);
}
using GraamFlows.Objects.DataObjects;
using GraamFlows.RulesEngine;
using GraamFlows.Util;
using GraamFlows.Waterfall;

namespace GraamFlows.Triggers;

public class TriggerFormulaEvaluator : Trigger
{
    private readonly IFormulaExecutor _executor;

    public TriggerFormulaEvaluator(IDeal deal, IDealTrigger trigger, IAssumptionMill assumps) : base(deal, trigger,
        assumps)
    {
        _executor = new InterpreterExecutor(deal);
    }

    public override TriggerValue TestTrigger(DynamicGroup dynGroup, DateTime cashflowDate, PeriodCashflows periodCf)
    {
        var funcName = RulesBuilder.GetTriggerName(DealTrigger);

        var rulesResults = new RulesResults();
        _executor.Reset(rulesResults, null, dynGroup, periodCf, null);
        var returnValue = _executor.EvaluateUnknown(funcName);
        if (returnValue == null)
            return new TriggerValue(DealTrigger.TriggerName);
        if (returnValue is bool boolVal)
            return new TriggerValue(DealTrigger.TriggerName, boolVal);
        if (double.TryParse(returnValue.ToString(), out var doubVal))
            return new TriggerValue(DealTrigger.TriggerName, true, doubVal);
        return new TriggerValue(DealTrigger.TriggerName, true, returnValue.ToString());
    }
}
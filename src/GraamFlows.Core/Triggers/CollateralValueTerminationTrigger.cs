using GraamFlows.Objects.DataObjects;
using GraamFlows.Util;
using GraamFlows.Waterfall;

namespace GraamFlows.Triggers;

public class CollateralValueTerminationTrigger : Trigger
{
    public CollateralValueTerminationTrigger(IDeal deal, IDealTrigger trigger, IAssumptionMill assumps) : base(deal,
        trigger, assumps)
    {
        SetParams();
        Redemption = RedemptionInterestParser.Parse(trigger);
    }

    /// <summary>What this call's Redemption Price pays beyond par and the Payment Date's interest.</summary>
    public RedemptionInterest Redemption { get; }

    public double CollateralValueTriggerParam { get; private set; }

    public override TriggerValue TestTrigger(DynamicGroup group, DateTime cashflowDate, PeriodCashflows periodCf)
    {
        // check trigger: the group's collateral, or the deal's when the call is the whole deal's
        // (group "0", graam-flows#228) — every group's collateral this date against the deal's at
        // issuance, so every group tests the same number and all are called on one Payment Date.
        var currFactor = TriggerExtensions.IsDealWide(DealTrigger)
            ? group.DealCollatBalance / DealBalanceAtIssuance(group)
            : periodCf.Balance / group.BalanceAtIssuance;
        var isTriggered = currFactor < CollateralValueTriggerParam;
        if (!isTriggered)
            return null;

        var adjCfDate = cashflowDate;
        var anyTran = group.DynamicClasses.SelectMany(dc => dc.DynamicTranches).FirstOrDefault();
        if (anyTran != null)
            adjCfDate = anyTran.AdjustedCashflowDate(cashflowDate);

        if (adjCfDate < group.EarliestTerminationDate)
            group.EarliestTerminationDate = adjCfDate;

        var triggerForecast = Assumps.GetTriggerForecast(DealTrigger.TriggerName, group.GroupNum);
        if (triggerForecast == null && !DealTrigger.IsMandatory)
            return null;

        if (DealTrigger.IsMandatory || (triggerForecast != null && triggerForecast.AlwaysTrigger))
            return new TriggerValue(TriggerName, new TerminationTriggerExecuter(Redemption));

        if (triggerForecast == null)
            return null;

        if (triggerForecast.HasCustomParam && double.TryParse(triggerForecast.CustomParam, out var customTriggerParam))
            if (currFactor < customTriggerParam)
                return new TriggerValue(TriggerName, new TerminationTriggerExecuter(Redemption));
        return null;
    }

    /// <summary>
    ///     The deal's collateral at issuance: the deal's stated balance, else every group's loans'.
    ///     Not a group's <see cref="DynamicGroup.BalanceAtIssuance" />: a group's stated
    ///     <c>issue_bal</c> is its own pool.
    /// </summary>
    private static double DealBalanceAtIssuance(DynamicGroup group) =>
        group.Deal.BalanceAtIssuance > 0
            ? group.Deal.BalanceAtIssuance
            : group.Deal.Assets.Sum(asset => asset.BalanceAtIssuance);

    private void SetParams()
    {
        if (!double.TryParse(DealTrigger.TriggerParam, out var param))
            throw new DealModelingException(DealTrigger.DealName,
                $"{DealTrigger.TriggerParam} is not valid for CollateralValueTerminationTrigger");
        CollateralValueTriggerParam = param * .01;
    }
}
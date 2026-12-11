using GraamFlows.Factories;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Triggers;

namespace GraamFlows.Util;

public static class TriggerExtensions
{
    public static DateTime EarliestMandatoryDateRedemption(this IEnumerable<IDealTrigger> redemps, string group)
    {
        var dateTermination = "DATE_TERMINATION";
        var mandatoryRedemps = redemps
            .Where(redemp => redemp.TriggerType == dateTermination && redemp.IsMandatory &&
                            (redemp.GroupNum == group || IsDealWide(redemp)))
            .Select(p => Convert.ToDateTime(p.TriggerParam)).OrderBy(p => p).ToList();
        if (mandatoryRedemps.Any())
            return mandatoryRedemps.First();
        return DateTime.MaxValue;
    }

    /// <summary>
    ///     The trigger types a deal may state for the whole deal (group "0", graam-flows#228): a
    ///     termination every group takes on the same Payment Date. A clean-up call on "the aggregate
    ///     Stated Principal Balance of the Mortgage Loans" of a deal of two pools is one.
    /// </summary>
    public static readonly IReadOnlySet<string> DealWideTriggerTypes =
        new HashSet<string> { "COLLATERAL_VALUE", "DATE_TERMINATION" };

    /// <summary>
    ///     The group's triggers: its own, and the deal-wide (group "0") terminations
    ///     (<see cref="DealWideTriggerTypes" />), which every group tests and takes. A group "0"
    ///     trigger of another type is left out, as every group "0" trigger was before.
    /// </summary>
    public static IList<ITrigger> LoadTriggers(this IEnumerable<IDealTrigger> redemps, IDeal deal,
        IAssumptionMill assumps, string groupNum, IEnumerable<PeriodCashflows> periodCashflows)
    {
        return redemps.Where(redemp => redemp.GroupNum == groupNum ||
                                       (groupNum != "0" && IsDealWide(redemp)))
            .Select(redemp => TriggerFactory.GetTrigger(deal, redemp, assumps, periodCashflows)).ToList();
    }

    public static bool IsDealWide(IDealTrigger trigger) =>
        trigger.GroupNum == "0" && DealWideTriggerTypes.Contains(trigger.TriggerType);
}
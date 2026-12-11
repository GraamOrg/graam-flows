using GraamFlows.Objects.DataObjects;

namespace GraamFlows.Waterfall;

public class DynamicDeal
{
    private readonly Dictionary<string, DynamicGroup> _dynGroups;

    public DynamicDeal(IDeal deal)
    {
        Deal = deal;
        _dynGroups = new Dictionary<string, DynamicGroup>();
    }

    public DynamicDeal(DynamicGroup dynGroup)
    {
        Deal = dynGroup.Deal;
        _dynGroups = new Dictionary<string, DynamicGroup>();
        AddGroup(dynGroup);
    }

    public IDeal Deal { get; }
    public ICollection<DynamicGroup> DynamicGroups => _dynGroups.Values;

    /// <summary>
    ///     Each group's collateral at the beginning of the distribution being run, as that group's
    ///     own <c>begin_balance</c> reads it (a Collection Period opens at its first held month), set
    ///     before any group runs the date: what a rule reads of another pool's loans
    ///     (<c>GROUP_BEGIN_BALANCE</c>, <c>deal_begin_balance</c>, graam-flows#227). A group with no
    ///     collateral on the date is absent.
    /// </summary>
    public IReadOnlyDictionary<string, double> CollatOpenings { get; internal set; } =
        new Dictionary<string, double>();

    public void AddGroup(DynamicGroup dynGroup)
    {
        _dynGroups.Add(dynGroup.GroupNum, dynGroup);
        dynGroup.DynamicDeal = this;
    }

    public DynamicGroup? GetGroup(string groupNum)
    {
        _dynGroups.TryGetValue(groupNum, out var dynGroup);
        return dynGroup;
    }

    public IEnumerable<DynamicGroup> GroupsForPeriod(IEnumerable<PeriodCashflows> periodCashflows)
    {
        var groupSet = new HashSet<string>(periodCashflows.Select(p => p.GroupNum));

        foreach (var dynGroup in _dynGroups.Values)
            if (groupSet.Contains(dynGroup.GroupNum))
                yield return dynGroup;
    }
}
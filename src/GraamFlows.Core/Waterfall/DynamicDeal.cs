using GraamFlows.Objects.DataObjects;
using GraamFlows.Util;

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

    /// <summary>
    ///     Each group's collateral row for the collateral month being run, set before any group runs it;
    ///     for a group not yet started, the row it will open with.
    /// </summary>
    internal IReadOnlyDictionary<string, PeriodCashflows> CollatRows { get; set; } =
        new Dictionary<string, PeriodCashflows>();

    /// <summary>The groups whose collateral states each subgroup in any month of the run.</summary>
    internal ILookup<string, string> GroupsBySubgroup { get; set; } =
        Array.Empty<(string Subgroup, string Group)>().ToLookup(s => s.Subgroup, s => s.Group);

    /// <summary>
    ///     The group whose collateral states <paramref name="subgroup" />: <paramref name="groupNum" /> when it
    ///     does, else the one other group that does. Refused, <paramref name="call" /> first, when none does or
    ///     several others do.
    /// </summary>
    internal string GroupOfSubgroup(string call, string groupNum, string subgroup)
    {
        var groups = GroupsBySubgroup[subgroup].ToList();
        if (groups.Count == 0)
            throw new DealModelingException(Deal.DealName,
                $"{call} subgroup {subgroup}, which the collateral does not state.");
        if (groups.Contains(groupNum))
            return groupNum;
        if (groups.Count > 1)
            throw new DealModelingException(Deal.DealName,
                $"{call} subgroup {subgroup}, which groups {string.Join(" and ", groups)} both state.");
        return groups[0];
    }

    /// <summary>
    ///     The net WAC of <paramref name="subgroups" />' collateral for the month being run, percent per
    ///     annum: their net interest over their balance at the start of it, together, as a group's own net
    ///     WAC is struck. A subgroup is <paramref name="groupNum" />'s when that group states it, else the
    ///     one other group's that does. One whose collateral has paid off adds nothing; with none left the
    ///     rate is 0. A subgroup no collateral states is refused.
    /// </summary>
    internal double SubgroupNetWac(string groupNum, IReadOnlyCollection<string> subgroups)
    {
        var call = $"SUBGROUP_NET_WAC('{string.Join(",", subgroups)}')";
        var present = Subgroups(call, groupNum, subgroups);
        var balance = present.Sum(s => s.BeginBalance);
        return balance > 0 ? present.Sum(s => s.NetInterest) / balance * 1200 : 0;
    }

    /// <summary>
    ///     The balance of <paramref name="subgroups" />' collateral, together, at the start of the month being
    ///     run: what <see cref="SubgroupNetWac" /> weights by, the subgroups found and refused as there. 0 once
    ///     they have paid off.
    /// </summary>
    internal double SubgroupBeginBalance(string groupNum, IReadOnlyCollection<string> subgroups) =>
        Subgroups($"SUBGROUP_BEGIN_BALANCE('{string.Join(",", subgroups)}')", groupNum, subgroups)
            .Sum(s => s.BeginBalance);

    /// <summary>The named subgroups with collateral at the start of the month being run.</summary>
    private List<SubgroupPrincipal> Subgroups(string call, string groupNum, IReadOnlyCollection<string> subgroups)
    {
        if (subgroups.Count == 0 || subgroups.Any(string.IsNullOrEmpty))
            throw new DealModelingException(Deal.DealName, $"{call} names no subgroup, or an empty one.");
        if (subgroups.Distinct(StringComparer.Ordinal).Count() != subgroups.Count)
            throw new DealModelingException(Deal.DealName, $"{call} names a subgroup twice.");

        var present = new List<SubgroupPrincipal>();
        foreach (var name in subgroups)
        {
            var group = GroupOfSubgroup($"{call} names", groupNum, name);
            if (CollatRows.TryGetValue(group, out var row) && row.Subgroups != null &&
                row.Subgroups.TryGetValue(name, out var sub) && sub.BeginBalance > 0)
                present.Add(sub);
        }

        if (present.Any(s => s.Notional) && present.Any(s => !s.Notional))
            throw new DealModelingException(Deal.DealName,
                $"{call} names interest-only classes held and collateral with principal: a notional and a balance " +
                "are not one balance, and have no net WAC together.");
        return present;
    }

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
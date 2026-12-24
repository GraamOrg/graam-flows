using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Objects.Util;
using GraamFlows.Util;

namespace GraamFlows.Waterfall;

/// <summary>
///     Collateral groups that each start in their own month
///     (<see cref="IDeal.GroupFirstPayDates" />, graam-flows#255). An agency REMIC may pay one group's
///     classes first a month after the rest ("beginning in June 2026 or, solely with respect to a
///     Group 1 Class, July 2026"): the group's first month of collections is the same as the others',
///     and is paid a month later. Everything here is read only by a deal that states the field.
/// </summary>
public sealed class GroupStarts
{
    /// <summary>The engine's group number for a class every group holds.</summary>
    private const string SharedGroup = "0";

    private const string MainGroup = "1";
    private readonly IDeal _deal;
    private readonly ILookup<string, ITranche> _tranches; // by class group
    private readonly ILookup<string, IDealStructure> _byName; // by class group, tranche and class tag
    private readonly ILookup<string, IExchShare> _shares; // by exchange class

    private GroupStarts(IDeal deal)
    {
        _deal = deal;
        _tranches = deal.Tranches.SelectMany(t => new[] { t.ClassReference, t.TrancheName }
                .Where(n => n != null).Distinct(StringComparer.Ordinal).Select(n => (Name: n, Tranche: t)))
            .ToLookup(x => x.Name, x => x.Tranche, StringComparer.Ordinal);
        _byName = deal.DealStructures.SelectMany(ds => _tranches[ds.ClassGroupName].Select(t => t.TrancheName)
                .Append(ds.ClassGroupName)
                .Concat((ds.ClassTags ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(n => (Name: n, Structure: ds)))
            .ToLookup(x => x.Name, x => x.Structure, StringComparer.OrdinalIgnoreCase);
        _shares = (deal.ExchShares ?? new List<IExchShare>())
            .ToLookup(e => e.ClassGroupName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The deal's group starts, or null when it states none.</summary>
    public static GroupStarts? For(IDeal deal) =>
        deal.GroupFirstPayDates is { Count: > 0 } ? new GroupStarts(deal) : null;

    /// <summary>
    ///     The first Payment Date of the group (or groups) that pay the class of
    ///     <paramref name="structure" />. A shared exchange class follows its components; any other
    ///     shared class is paid by every group. Refused when those groups start in different months: the
    ///     class would have two first Payment Dates and two first accrual periods.
    /// </summary>
    public DateTime Of(IDealStructure structure)
    {
        var starts = StartsOf(structure, new HashSet<string>(StringComparer.Ordinal));
        if (starts.Select(Month).Distinct().Count() > 1)
            throw new DealModelingException(_deal.DealName,
                $"groupFirstPayDates start the groups that pay class {structure.ClassGroupName} in different months " +
                $"({string.Join(", ", starts.Select(Month).Distinct().OrderBy(m => m).Select(m => m.ToString("yyyy-MM")))}). " +
                "A class shared by groups that start in different months is not supported.");
        return starts.Min();
    }

    /// <summary>
    ///     Check the statement against the deal and its collateral. Whatever it cannot honour is refused
    ///     by name, never run as though it were not stated.
    /// </summary>
    public void Validate(IEnumerable<PeriodCashflows> collateral)
    {
        var deal = _deal;
        var groups = collateral.Select(p => p.GroupNum).ToHashSet(StringComparer.Ordinal);
        var unstated = Names(groups.Except(deal.GroupFirstPayDates.Keys));
        if (unstated.Length > 0)
            throw new DealModelingException(deal.DealName,
                $"groupFirstPayDates states no date for group(s) {unstated}. State every collateral group's, " +
                "those that start in the deal's first month included.");
        var unknown = Names(deal.GroupFirstPayDates.Keys.Except(groups));
        if (unknown.Length > 0)
            throw new DealModelingException(deal.DealName,
                $"groupFirstPayDates states group(s) {unknown}, which the collateral does not carry.");

        if (deal.CollateralAccrualStartDate is { } boundary)
            throw new DealModelingException(deal.DealName,
                $"groupFirstPayDates and collateralAccrualStartDate ({boundary:yyyy-MM-dd}) are both stated. Each group's " +
                "collateral is distributed from its own first Payment Date's month: leave the deal's date out.");
        if (deal.ReinvestmentConfig != null)
            throw new DealModelingException(deal.DealName,
                "groupFirstPayDates is not supported on a deal with reinvestment: collateral is bought on one deal calendar.");

        var classes = deal.Tranches.Where(t => t.CashflowTypeEnum != CashflowType.Expense).ToList();
        var other = classes.Where(t => PayCalendar.MonthsPerPeriod(t.PayFrequency) != 1).ToList();
        if (other.Count > 0)
            throw new DealModelingException(deal.DealName,
                "groupFirstPayDates is supported on monthly-pay deals only: " +
                $"{string.Join(", ", other.Select(t => $"{t.TrancheName}={t.PayFrequency}"))} payments a year.");

        foreach (var structure in deal.DealStructures)
        {
            var start = Of(structure);
            foreach (var tranche in TranchesOf(structure))
                if (Month(tranche.FirstPayDate) != Month(start))
                    throw new DealModelingException(deal.DealName,
                        $"Class {tranche.TrancheName} states a firstPayDate of {tranche.FirstPayDate:yyyy-MM-dd}, and its " +
                        $"collateral group first pays in {start:yyyy-MM} (groupFirstPayDates). State the same month, or " +
                        "leave the class's date out.");

            // A class that follows another group's classes or collateral (a notional, an exchange class)
            // would read a group that has not paid yet.
            foreach (var (name, reference) in ReferencesOf(structure))
                foreach (var followed in StartsOf(reference, new HashSet<string>(StringComparer.Ordinal)))
                    if (Month(followed) != Month(start))
                        throw new DealModelingException(deal.DealName,
                            $"Class {structure.ClassGroupName} first pays in {start:yyyy-MM} and follows {name}, whose " +
                            $"collateral group first pays in {followed:yyyy-MM} (groupFirstPayDates). A class that follows " +
                            "a group starting in another month is not supported.");
        }

        if (deal.PooledInterestGroups is { Count: > 0 } pooled)
            foreach (var group in pooled)
                if (deal.GroupFirstPayDates.TryGetValue(MainGroup, out var main) &&
                    Month(deal.GroupFirstPayDates[group]) != Month(main))
                    throw new DealModelingException(deal.DealName,
                        $"Group {group} pools its interest with group {MainGroup}'s and first pays in another month " +
                        "(groupFirstPayDates): its interest would be paid in a month its collateral is not.");
    }

    /// <summary>
    ///     <c>Align</c>, group by group: a group whose collateral opens before its own first Payment
    ///     Date's month has its i-th month moved to its i-th Payment Date, so each collateral month still
    ///     funds one distribution, and its classes' first accrual is held to one period before their own
    ///     first Payment Date (a class dated later keeps its date). Classes of a group that starts after
    ///     the deal's first month are held to that whether or not its rows had to move.
    /// </summary>
    public IList<PeriodCashflows> Align(IList<PeriodCashflows> collateral)
    {
        var deal = _deal;
        var first = deal.GroupFirstPayDates.Values.Min();
        var byGroup = collateral.GroupBy(p => p.GroupNum).Select(g => (Num: g.Key,
            Start: deal.GroupFirstPayDates[g.Key], Rows: g.OrderBy(p => p.CashflowDate).ToList())).ToList();
        var early = byGroup.Where(g => g.Rows[0].CashflowDate < Month(g.Start)).Select(g => g.Num)
            .ToHashSet(StringComparer.Ordinal);

        // The waterfall runs every group's rows of one DATE together, so a moved row takes the date the
        // groups that stay carry in its month, and otherwise the deal's first Payment Date's day.
        var dates = byGroup.Where(g => !early.Contains(g.Num)).SelectMany(g => g.Rows).Select(p => p.CashflowDate)
            .GroupBy(Month).ToDictionary(m => m.Key, m => m.Min());
        DateTime DateIn(DateTime month) => dates.TryGetValue(month, out var date)
            ? date
            : first.AddMonths((month.Year - first.Year) * 12 + month.Month - first.Month);

        var result = new List<PeriodCashflows>(collateral.Count);
        foreach (var (num, start, rows) in byGroup)
            if (early.Contains(num))
                result.AddRange(rows.Select((row, i) =>
                {
                    var moved = row.Clone();
                    moved.CashflowDate = DateIn(Month(start).AddMonths(i));
                    return moved;
                }));
            else
                result.AddRange(rows);

        foreach (var structure in deal.DealStructures)
        {
            var start = Of(structure);
            var moved = structure.GroupNum == SharedGroup
                ? early.Any(g => Month(deal.GroupFirstPayDates[g]) == Month(start))
                : early.Contains(structure.GroupNum);
            if (!moved && Month(start) == Month(first))
                continue;
            foreach (var tranche in TranchesOf(structure))
                if (tranche.FirstSettleDate < tranche.FirstPayDate.AddMonths(-1))
                    tranche.FirstSettleDate = tranche.FirstPayDate.AddMonths(-1);
        }

        return result;
    }

    /// <summary>The classes of a deal structure.</summary>
    public IEnumerable<ITranche> TranchesOf(IDealStructure structure) => _tranches[structure.ClassGroupName];

    /// <summary>The first day of <paramref name="date" />'s month.</summary>
    internal static DateTime Month(DateTime date) => new(date.Year, date.Month, 1);

    private List<DateTime> StartsOf(IDealStructure structure, HashSet<string> visited)
    {
        if (structure.GroupNum != SharedGroup)
            return _deal.GroupFirstPayDates.TryGetValue(structure.GroupNum, out var start)
                ? new List<DateTime> { start }
                : throw new DealModelingException(_deal.DealName,
                    $"groupFirstPayDates states no date for group {structure.GroupNum}, which pays class " +
                    $"{structure.ClassGroupName}.");

        if (structure.PayFromEnum == PayFromEnum.Exchange && visited.Add(structure.ClassGroupName))
        {
            var components = ReferencesOf(structure).SelectMany(r => StartsOf(r.Structure, visited)).ToList();
            if (components.Count > 0)
                return components;
        }

        return _deal.GroupFirstPayDates.Values.ToList();
    }

    /// <summary>
    ///     The classes and collateral groups a class follows: an exchange class's components, a
    ///     notional's references. A subgroup is its own group's; a name that is nothing of the deal's is
    ///     left to the step that reads it.
    /// </summary>
    private IEnumerable<(string Name, IDealStructure Structure)> ReferencesOf(IDealStructure structure)
    {
        var names = $"{structure.ExchangableTranche},{structure.NotionalReference}"
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Concat(_shares[structure.ClassGroupName].Select(e => e.TrancheName))
            .Distinct(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var group = name.StartsWith("GROUP_", StringComparison.OrdinalIgnoreCase) ? name["GROUP_".Length..] : null;
            var followed = group == null
                ? _byName[name]
                : _deal.DealStructures.Where(ds => ds.GroupNum == group).Take(1);
            foreach (var other in followed.Where(ds => !ReferenceEquals(ds, structure)))
                yield return (name, other);
        }
    }

    private static string Names(IEnumerable<string> groups) =>
        string.Join(", ", groups.OrderBy(g => g, StringComparer.Ordinal));
}

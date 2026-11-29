using System.Globalization;
using System.Text.Json;
using GraamFlows.Api.Json;
using GraamFlows.Api.Models;
using GraamFlows.Domain;
using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.Api.Transformers;

/// <summary>
///     A collateral group backed by classes of another deal (<see cref="UnderlyingDealDto" />): an
///     agency re-REMIC's Security Group whose Trust Assets are Underlying Certificates. The child deal
///     is run whole, on its own loans' rows in this request's collateral, by the same waterfall; the
///     group is then paid from the held fraction of the child's class cashflows, which become the
///     group's collateral rows. A deal that states no underlying is not touched: the request's
///     collateral goes to the waterfall as it came.
/// </summary>
public static class UnderlyingWaterfall
{
    /// <summary>
    ///     The most underlying levels below a deal: a deal holding a class of a deal that holds a
    ///     class of ... four trusts down. The longest chain measured over two years of agency
    ///     re-REMICs is four.
    /// </summary>
    public const int MaxDepth = 4;

    private const string MainGroup = "1";

    /// <summary>The rows the waterfall is to distribute, and what each child paid.</summary>
    public sealed record Resolved(List<PeriodCashflowDto> Collateral, List<UnderlyingCashflowsDto> Underlying);

    /// <summary>True when the deal states an underlying deal in any of its groups.</summary>
    public static bool States(DealDto deal) => Blocks(deal).Any();

    private static IEnumerable<(string GroupNum, UnderlyingDealDto Underlying)> Blocks(DealDto deal)
    {
        var uw = deal.UnifiedWaterfall;
        if (uw == null)
            yield break;
        foreach (var u in uw.Underlying ?? new List<UnderlyingDealDto>())
            yield return (MainGroup, u);
        foreach (var g in uw.Groups ?? new List<GroupWaterfallDto>())
        foreach (var u in g.Underlying ?? new List<UnderlyingDealDto>())
            yield return (g.GroupNum, u);
    }

    /// <summary>The child's group number -> the group its rows carry in the parent's collateral.</summary>
    private static Dictionary<string, string> RowGroups(UnderlyingDealDto u, string where)
    {
        if (u.CollateralGroup != null && u.CollateralGroups != null)
            throw new InvalidOperationException(
                $"{where} states both collateralGroup and collateralGroups. State collateralGroup for a child " +
                "of one group, or collateralGroups (each of the child's groups -> the group its rows carry).");
        if (u.CollateralGroup != null)
            return new Dictionary<string, string>(StringComparer.Ordinal) { [MainGroup] = u.CollateralGroup };
        return u.CollateralGroups != null
            ? new Dictionary<string, string>(u.CollateralGroups, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>Every row group the deal's underlying deals claim, down the whole chain.</summary>
    private static IEnumerable<string> ClaimedRowGroups(DealDto deal, int guard = 0)
    {
        if (guard > MaxDepth + 1)
            yield break; // the chain's depth is refused where it is resolved; never loop here
        foreach (var (_, u) in Blocks(deal))
        {
            var map = u.CollateralGroup != null
                ? new List<string> { u.CollateralGroup }
                : (u.CollateralGroups?.Values.ToList() ?? new List<string>());
            foreach (var row in map)
                yield return row;
            foreach (var row in ClaimedRowGroups(u.Deal, guard + 1))
                yield return row;
        }
    }

    /// <summary>The child's groups paid from loans of their own: every group that holds no underlying deal.</summary>
    private static HashSet<string> LoanGroupsOf(DealDto deal)
    {
        var uw = deal.UnifiedWaterfall;
        var groups = new HashSet<string>(StringComparer.Ordinal);
        if (uw?.Underlying is not { Count: > 0 })
            groups.Add(MainGroup);
        foreach (var g in uw?.Groups ?? new List<GroupWaterfallDto>())
            if (g.Underlying is not { Count: > 0 })
                groups.Add(g.GroupNum);
        return groups;
    }

    private static string Names(IEnumerable<string> groups) =>
        groups.Any() ? string.Join(", ", groups.OrderBy(g => g, StringComparer.Ordinal)) : "none";

    private static string Key(UnderlyingDealDto u) =>
        JsonSerializer.Serialize(new { u.Deal, u.CollateralGroup, u.CollateralGroups, u.CurrentBalances }, ApiJson.Options);

    /// <summary>
    ///     Run each underlying deal the request's deal states and return the collateral its waterfall is to
    ///     distribute: the request's rows less the children's loans, plus each underlying group's rows,
    ///     minted from the held fraction of its child's class cashflows.
    /// </summary>
    /// <param name="request">the parent's request.</param>
    /// <param name="chain">the deal names from the top of the chain down to this deal, inclusive.</param>
    /// <param name="runChild">runs a child's request one level down (the same waterfall, recursively).</param>
    public static Resolved Resolve(WaterfallRequest request, IReadOnlyList<string> chain,
        Func<WaterfallRequest, IReadOnlyList<string>, WaterfallResponse> runChild)
    {
        var deal = request.Deal;
        var blocks = Blocks(deal).ToList();
        var parentGroups = new HashSet<string>(StringComparer.Ordinal) { MainGroup };
        foreach (var g in deal.UnifiedWaterfall?.Groups ?? new List<GroupWaterfallDto>())
            parentGroups.Add(g.GroupNum);

        if (chain.Count > MaxDepth)
            throw new InvalidOperationException(
                $"Deal {deal.DealName}: its underlying chain ({string.Join(" -> ", chain)} -> ...) is deeper than " +
                $"{MaxDepth} trusts.");

        // Validate every block and work out the rows each child claims.
        var plans = new List<Plan>();
        var runs = new Dictionary<string, ChildRun>(StringComparer.Ordinal); // by the child deal's name
        var rowOwner = new Dictionary<string, string>(StringComparer.Ordinal); // row group -> child run key
        foreach (var (groupNum, u) in blocks)
        {
            var where = $"Deal {deal.DealName}: group {groupNum}'s underlying {u.Deal?.DealName}";
            if (u.Deal == null || string.IsNullOrWhiteSpace(u.Deal.DealName) || u.Deal.Tranches.Count == 0)
                throw new InvalidOperationException(
                    $"Deal {deal.DealName}: group {groupNum} states an underlying deal with no name or no classes.");
            var name = u.Deal.DealName;
            if (chain.Contains(name, StringComparer.Ordinal))
                throw new InvalidOperationException(
                    $"Deal {deal.DealName}: group {groupNum}'s underlying chain returns to {name} " +
                    $"({string.Join(" -> ", chain)} -> {name}).");

            var map = RowGroups(u, where);
            var loanGroups = LoanGroupsOf(u.Deal);
            if (!loanGroups.SetEquals(map.Keys))
                throw new InvalidOperationException(
                    $"{where} is modelled whole: the collateral rows of each of its groups paid from loans must be " +
                    $"stated (groups {Names(loanGroups)}), and are stated for groups {Names(map.Keys)}. State " +
                    "collateralGroup for a child of one group, or collateralGroups (each of the child's groups -> " +
                    "the group its rows carry).");
            foreach (var row in map.Values)
            {
                if (string.IsNullOrEmpty(row))
                    throw new InvalidOperationException($"{where} states an empty collateral group.");
                if (parentGroups.Contains(row))
                    throw new InvalidOperationException(
                        $"{where}'s rows carry group {row}, which is one of {deal.DealName}'s own groups. Tag the " +
                        "child's loans apart (e.g. \"" + groupNum + ":" + name + "\").");
            }

            var descendants = ClaimedRowGroups(u.Deal).ToList();
            var collision = descendants.FirstOrDefault(d => map.ContainsKey(d) || map.ContainsValue(d));
            if (collision != null)
                throw new InvalidOperationException(
                    $"{where}: its own underlying rows carry group {collision}, which is also one of its own " +
                    "groups' rows. Tag each trust's loans apart.");

            if (u.Holdings == null || u.Holdings.Count == 0)
                throw new InvalidOperationException($"{where} states no holdings: say which class, and what fraction of it, the group holds.");
            var trancheByName = u.Deal.Tranches.ToDictionary(t => t.TrancheName, StringComparer.Ordinal);
            var held = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in u.Holdings)
            {
                if (!trancheByName.ContainsKey(h.Class))
                    throw new InvalidOperationException($"{where}: the group holds class '{h.Class}', which {name} does not state.");
                if (!held.Add(h.Class))
                    throw new InvalidOperationException($"{where}: class {h.Class} is held twice; state its fraction once.");
                if (double.IsNaN(h.Fraction) || double.IsInfinity(h.Fraction) || h.Fraction <= 0 || h.Fraction > 1)
                    throw new InvalidOperationException(
                        $"{where}: the fraction of class {h.Class} held is {h.Fraction.ToString(CultureInfo.InvariantCulture)}. " +
                        "State it as a fraction of the class's balance, above 0 and at most 1 (0.6347 for 63.47%).");
            }

            Dictionary<string, FactorEntry>? factors = null;
            if (u.CurrentBalances is { Count: > 0 })
            {
                factors = new Dictionary<string, FactorEntry>(StringComparer.Ordinal);
                foreach (var (cls, bal) in u.CurrentBalances)
                {
                    if (!trancheByName.TryGetValue(cls, out var t))
                        throw new InvalidOperationException($"{where}: a current balance is stated for class '{cls}', which {name} does not state.");
                    if (double.IsNaN(bal) || double.IsInfinity(bal) || bal < 0)
                        throw new InvalidOperationException($"{where}: class {cls}'s current balance is {bal.ToString(CultureInfo.InvariantCulture)}.");
                    if (t.OriginalBalance <= 0)
                        throw new InvalidOperationException($"{where}: class {cls} has no original balance to state a current balance against.");
                    factors[cls] = new FactorEntry { Factor = bal / t.OriginalBalance };
                }
            }

            // One run per child: a child two groups hold (each a class of it) is run once, and both
            // must state it identically.
            var runKey = name;
            if (!runs.TryGetValue(runKey, out var run))
            {
                foreach (var row in map.Values.Concat(descendants))
                    if (!rowOwner.TryAdd(row, runKey))
                        throw new InvalidOperationException(
                            $"{where}: the collateral rows of group {row} are claimed by two different underlying deals.");
                run = new ChildRun(name, u.Deal, map, descendants, factors, Key(u));
                runs[runKey] = run;
            }
            else if (run.Key != Key(u))
                throw new InvalidOperationException(
                    $"{where} is held by two groups and stated differently in each. A child is one deal: state it identically.");

            plans.Add(new Plan(groupNum, u, run));
        }

        // A group is paid from its underlying classes or from its own loans, not both.
        foreach (var groupNum in plans.Select(p => p.GroupNum).Distinct())
            if (request.CollateralCashflows.Any(r => r.GroupNum == groupNum))
                throw new InvalidOperationException(
                    $"Deal {deal.DealName}: group {groupNum} states underlying certificates and also has collateral rows of " +
                    "its own. A group holding underlying certificates is paid from them alone.");

        // Run each child once, on its own rows (its groups renumbered as the child states them) plus
        // the rows of every trust below it, which it hands further down.
        foreach (var run in runs.Values)
        {
            var toChild = run.RowGroups.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.Ordinal);
            var below = new HashSet<string>(run.Descendants, StringComparer.Ordinal);
            var rows = new List<PeriodCashflowDto>();
            foreach (var r in request.CollateralCashflows)
            {
                if (toChild.TryGetValue(r.GroupNum, out var childGroup))
                {
                    var copy = Copy(r);
                    copy.GroupNum = childGroup;
                    rows.Add(copy);
                }
                else if (below.Contains(r.GroupNum))
                    rows.Add(r);
            }

            foreach (var g in run.RowGroups)
                if (!request.CollateralCashflows.Any(r => r.GroupNum == g.Value))
                    throw new InvalidOperationException(
                        $"Deal {deal.DealName}: underlying {run.Name}'s group {g.Key} has no collateral rows " +
                        $"(none carry group {g.Value}).");

            var childRequest = new WaterfallRequest
            {
                CollateralCashflows = rows,
                Deal = run.Deal,
                ProjectionDate = request.ProjectionDate,
                SettleDate = request.SettleDate,
                MarketRates = request.MarketRates,
                Factors = run.Factors,
                // The rows the child's waterfall distributed: their dates are the months its classes pay.
                IncludeCollateralCashflows = true
            };
            try
            {
                run.Response = runChild(childRequest, chain.Append(run.Name).ToList());
            }
            catch (Exception ex)
            {
                var inner = Controllers.WaterfallController.Unwrap(ex);
                throw new InvalidOperationException($"Deal {deal.DealName}'s underlying {run.Name}: {inner.Message}", inner);
            }

            run.Months = (run.Response.CollateralCashflows ?? new List<PeriodCashflowDto>())
                .Select(r => r.CashflowDate).Distinct().OrderBy(d => d).ToList();
            var dup = run.Months.GroupBy(d => (d.Year, d.Month)).FirstOrDefault(g => g.Count() > 1);
            if (dup != null)
                throw new InvalidOperationException(
                    $"Deal {deal.DealName}'s underlying {run.Name} distributes collateral on more than one date in " +
                    $"{dup.Key.Year}-{dup.Key.Month:00}. A child's class cashflows are passed up month by month.");
        }

        // Mint each underlying group's rows.
        var claimed = new HashSet<string>(rowOwner.Keys, StringComparer.Ordinal);
        var collateral = request.CollateralCashflows.Where(r => !claimed.Contains(r.GroupNum)).ToList();
        var reported = new List<UnderlyingCashflowsDto>();
        foreach (var group in plans.GroupBy(p => p.GroupNum))
        {
            var minted = Mint(deal.DealName, group.Key, group.ToList());
            collateral.AddRange(minted);
            foreach (var p in group)
                reported.Add(new UnderlyingCashflowsDto
                {
                    GroupNum = p.GroupNum,
                    DealName = p.Run.Name,
                    CollateralGroups = new Dictionary<string, string>(p.Run.RowGroups, StringComparer.Ordinal),
                    Holdings = p.Underlying.Holdings.Select(h => new HoldingDto { Class = h.Class, Fraction = h.Fraction }).ToList(),
                    TrancheCashflows = p.Run.Response!.TrancheCashflows,
                    Summary = p.Run.Response.Summary,
                    UnderlyingCashflows = p.Run.Response.UnderlyingCashflows,
                    GroupCollateral = minted
                });
        }

        return new Resolved(collateral, reported);
    }

    /// <summary>
    ///     One group's collateral rows from the classes it holds: each period, the held fraction of each
    ///     class's scheduled and unscheduled principal, interest (as interest and net interest), begin
    ///     and end balance, and prepayment penalties, summed over the group's holdings. An interest-only
    ///     class is held for its interest on a notional: its rows carry the notional as the balance and
    ///     no principal. A period is a month of the child's collateral; the rate is the period's interest
    ///     over its begin balance.
    /// </summary>
    private static List<PeriodCashflowDto> Mint(string dealName, string groupNum, List<Plan> plans)
    {
        var holdings = new List<(Plan Plan, HoldingDto Holding, bool Io, Dictionary<(int, int), TrancheCashflowDto> ByMonth)>();
        foreach (var p in plans)
        foreach (var h in p.Underlying.Holdings)
        {
            var where = $"Deal {dealName}: group {groupNum}'s underlying {p.Run.Name} class {h.Class}";
            if (!p.Run.Response!.TrancheCashflows.TryGetValue(h.Class, out var cfs))
                throw new InvalidOperationException($"{where}: the child's waterfall returned no cashflows for it.");
            var byMonth = new Dictionary<(int, int), TrancheCashflowDto>();
            foreach (var c in cfs)
                if (!byMonth.TryAdd((c.CashflowDate.Year, c.CashflowDate.Month), c))
                    throw new InvalidOperationException(
                        $"{where} pays more than once in {c.CashflowDate:yyyy-MM}. A child's class cashflows are passed up month by month.");
            var months = p.Run.Months.Select(d => (d.Year, d.Month)).ToHashSet();
            var stray = byMonth.Keys.FirstOrDefault(k => !months.Contains(k));
            if (byMonth.Keys.Any(k => !months.Contains(k)))
                throw new InvalidOperationException(
                    $"{where} pays in {stray.Item1}-{stray.Item2:00}, a month with no collateral row of the child's: " +
                    "the child pays on a schedule apart from its collateral's, which is not modelled yet.");
            if (byMonth.Count > 0)
            {
                var last = byMonth.Keys.Max();
                var gap = p.Run.Months.Select(d => (d.Year, d.Month)).FirstOrDefault(k => k.CompareTo(last) < 0 && !byMonth.ContainsKey(k));
                if (gap != default)
                    throw new InvalidOperationException(
                        $"{where} has no cashflow in {gap.Item1}-{gap.Item2:00}, a month its collateral pays: its payments " +
                        "do not line up with the child's collateral month by month.");
            }

            var wd = cfs.FirstOrDefault(c => Math.Abs(c.Writedown) > 1e-9);
            if (wd != null)
                throw new InvalidOperationException(
                    $"{where} is written down in {wd.CashflowDate:yyyy-MM}. A written-down underlying class is not passed up to a group yet.");

            var tranche = p.Underlying.Deal.Tranches.First(t => t.TrancheName == h.Class);
            var io = new Tranche { CashflowType = tranche.CashflowType }.CashflowTypeEnum == CashflowType.InterestOnly;
            holdings.Add((p, h, io, byMonth));
        }

        if (holdings.Any(x => x.Io) && holdings.Any(x => !x.Io))
            throw new InvalidOperationException(
                $"Deal {dealName}: group {groupNum} holds both interest-only and principal classes of its underlying deals. " +
                "A group's collateral balance is either the principal classes' balance or the interest-only classes' notional; " +
                "holding both is not modelled yet.");

        var dates = plans.SelectMany(p => p.Run.Months).Distinct().OrderBy(d => d).ToList();
        if (dates.GroupBy(d => (d.Year, d.Month)).Any(g => g.Count() > 1))
            throw new InvalidOperationException(
                $"Deal {dealName}: group {groupNum}'s underlying deals pay on different days of a month, which is not modelled yet.");

        var rows = new List<PeriodCashflowDto>();
        foreach (var date in dates)
        {
            var month = (date.Year, date.Month);
            var row = new PeriodCashflowDto { CashflowDate = date, GroupNum = groupNum };
            foreach (var (_, h, io, byMonth) in holdings)
            {
                if (!byMonth.TryGetValue(month, out var c))
                    continue;
                var f = h.Fraction;
                row.BeginBalance += f * c.BeginBalance;
                row.Balance += f * c.Balance;
                row.Interest += f * c.Interest;
                row.PrepaymentPenalty += f * c.PrepaymentPenalty;
                if (!io)
                {
                    row.ScheduledPrincipal += f * c.ScheduledPrincipal;
                    row.UnscheduledPrincipal += f * c.UnscheduledPrincipal;
                }
            }

            row.NetInterest = row.Interest;
            row.Wac = row.NetWac = row.BeginBalance > 0 ? row.Interest * 1200.0 / row.BeginBalance : 0;
            rows.Add(row);
        }

        // A held class retired before its collateral's last month leaves empty periods behind.
        while (rows.Count > 0 && rows[^1] is var last && last.BeginBalance <= 0 && last.Balance <= 0 &&
               last.Interest == 0 && last.ScheduledPrincipal == 0 && last.UnscheduledPrincipal == 0 &&
               last.PrepaymentPenalty == 0)
            rows.RemoveAt(rows.Count - 1);
        if (rows.Count == 0)
            throw new InvalidOperationException(
                $"Deal {dealName}: group {groupNum}'s underlying classes pay nothing over the child's collateral.");
        for (var i = 0; i < rows.Count; i++)
            rows[i].Period = i + 1;
        return rows;
    }

    private static PeriodCashflowDto Copy(PeriodCashflowDto r) =>
        JsonSerializer.Deserialize<PeriodCashflowDto>(JsonSerializer.Serialize(r, ApiJson.Options), ApiJson.Options)!;

    private sealed record Plan(string GroupNum, UnderlyingDealDto Underlying, ChildRun Run);

    private sealed class ChildRun
    {
        public ChildRun(string name, DealDto deal, Dictionary<string, string> rowGroups, List<string> descendants,
            Dictionary<string, FactorEntry>? factors, string key)
        {
            Name = name;
            Deal = deal;
            RowGroups = rowGroups;
            Descendants = descendants;
            Factors = factors;
            Key = key;
        }

        public string Name { get; }
        public DealDto Deal { get; }

        /// <summary>The child's group number -> the group its rows carry in the parent's collateral.</summary>
        public Dictionary<string, string> RowGroups { get; }

        public List<string> Descendants { get; }
        public Dictionary<string, FactorEntry>? Factors { get; }
        public string Key { get; }
        public WaterfallResponse? Response { get; set; }

        /// <summary>The dates of the child's own collateral rows: one a month.</summary>
        public List<DateTime> Months { get; set; } = new();
    }
}

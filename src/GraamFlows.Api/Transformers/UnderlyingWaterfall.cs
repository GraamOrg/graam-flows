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
///     group's collateral rows. A child may hold deals in turn, so a request's deal heads a tree of
///     them; each deal in the tree is run once, however many groups hold it. A deal that states no
///     underlying is not touched: the request's collateral goes to the waterfall as it came.
/// </summary>
public static class UnderlyingWaterfall
{
    /// <summary>
    ///     The most trusts an underlying chain may run below the top deal: a safety ceiling well above
    ///     what is measured (the deepest agency re-REMIC chain found so far runs ten trusts below its
    ///     parent group), not a model limit. A deeper chain is refused by name, before any waterfall runs.
    /// </summary>
    public const int MaxDepth = 32;

    private const string MainGroup = "1";

    /// <summary>
    ///     The rows the waterfall is to distribute; and, for the request's own deal (the top of the tree),
    ///     every holding in the tree and what each underlying deal paid.
    /// </summary>
    public sealed record Resolved(List<PeriodCashflowDto> Collateral, List<UnderlyingCashflowsDto>? Underlying,
        Dictionary<string, UnderlyingDealCashflowsDto>? Deals);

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

    /// <summary>
    ///     One request's tree of underlying deals: the path from the top deal down to the deal being
    ///     resolved, and what the whole tree shares. The tree is checked whole at the top, before any
    ///     waterfall runs (<see cref="Check" />). Each underlying deal is then run once, however many
    ///     groups hold it and at whatever depth, and every holder reads that one run.
    /// </summary>
    public sealed class Tree
    {
        private Tree(IReadOnlyList<string> chain, Shared shared)
        {
            Chain = chain;
            All = shared;
        }

        /// <summary>The deal names from the top of the tree down to this deal, inclusive.</summary>
        public IReadOnlyList<string> Chain { get; }

        internal Shared All { get; }

        /// <summary>The tree below a request's deal, checked whole.</summary>
        public static Tree Top(WaterfallRequest request)
        {
            var library = Library(request.UnderlyingDeals);
            return new Tree(new List<string> { request.Deal.DealName }, new Shared(library, Check(request.Deal, library)));
        }

        internal Tree Down(string name) => new(Chain.Append(name).ToList(), All);
    }

    /// <summary>What every level of one tree shares.</summary>
    internal sealed class Shared
    {
        public Shared(Dictionary<string, Entry> library, Dictionary<string, Statement> stated)
        {
            Library = library;
            Stated = stated;
        }

        /// <summary>The deals the request states once, by name (<see cref="WaterfallRequest.UnderlyingDeals" />).</summary>
        public Dictionary<string, Entry> Library { get; }

        /// <summary>Each underlying deal in the tree, by name: its statement and the row groups its own tree claims.</summary>
        public Dictionary<string, Statement> Stated { get; }

        /// <summary>Each underlying deal's one run, by name.</summary>
        public Dictionary<string, ChildRun> Runs { get; } = new(StringComparer.Ordinal);

        /// <summary>Every holding in the tree, with the depth of its holder.</summary>
        public List<(int Depth, UnderlyingCashflowsDto Holding)> Holdings { get; } = new();
    }

    /// <summary>A deal the request states once: as stated, and its statement's key (read once).</summary>
    internal sealed record Entry(UnderlyingDealDto Stated, string Key);

    /// <summary>
    ///     An underlying deal as the tree states it: its statement (<see cref="Key" />), every row group
    ///     its loans and the loans of each trust below it carry, and how many trusts deep it runs (1 for a
    ///     deal on loans alone).
    /// </summary>
    internal sealed record Statement(string Key, HashSet<string> Rows, int Height);

    private static Dictionary<string, Entry> Library(List<UnderlyingDealDto>? deals)
    {
        var library = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var e in deals ?? new List<UnderlyingDealDto>())
        {
            if (e.Deal == null || string.IsNullOrWhiteSpace(e.Deal.DealName) || e.Deal.Tranches.Count == 0)
                throw new InvalidOperationException(
                    "An entry of underlyingDeals states no deal, or a deal with no name or no classes. Each entry is a " +
                    "whole deal, with its collateral group(s) and current balances.");
            var name = e.Deal.DealName;
            if (e.DealName != null || e.Holdings is { Count: > 0 } || e.Subgroup != null)
                throw new InvalidOperationException(
                    $"underlyingDeals' entry {name} states a holding (dealName, holdings or subgroup). An entry states the " +
                    "deal; a group holds it with { dealName, holdings, subgroup } in its underlying.");
            if (!library.TryAdd(name, new Entry(e, Key(e))))
                throw new InvalidOperationException($"underlyingDeals states {name} twice. State each deal once.");
        }

        return library;
    }

    /// <summary>
    ///     A holding as it is run: an inline one as stated; one by name with the deal, collateral group(s)
    ///     and current balances its <see cref="WaterfallRequest.UnderlyingDeals" /> entry states.
    /// </summary>
    private static (UnderlyingDealDto Underlying, string? Key) Of(UnderlyingDealDto u, Dictionary<string, Entry> library,
        string holder, string groupNum)
    {
        if (u.Deal != null)
        {
            if (u.DealName != null)
                throw new InvalidOperationException(
                    $"Deal {holder}: group {groupNum}'s underlying states both a deal and a dealName. State the deal " +
                    "inline, or hold one of underlyingDeals by its dealName.");
            return (u, null);
        }

        if (string.IsNullOrWhiteSpace(u.DealName))
            throw new InvalidOperationException(
                $"Deal {holder}: group {groupNum} states an underlying deal with no name or no classes.");
        if (!library.TryGetValue(u.DealName, out var e))
            throw new InvalidOperationException(
                $"Deal {holder}: group {groupNum} holds {u.DealName} by name, which underlyingDeals does not state.");
        if (u.CollateralGroup != null || u.CollateralGroups != null || u.CurrentBalances != null)
            throw new InvalidOperationException(
                $"Deal {holder}: group {groupNum} holds {u.DealName} by name and also states its collateral group(s) or " +
                "current balances. State those once, in its underlyingDeals entry.");
        return (new UnderlyingDealDto
        {
            Deal = e.Stated.Deal, CollateralGroup = e.Stated.CollateralGroup, CollateralGroups = e.Stated.CollateralGroups,
            CurrentBalances = e.Stated.CurrentBalances, Holdings = u.Holdings
        }, e.Key);
    }

    /// <summary>
    ///     Check the whole tree below <paramref name="top" />: no deal holds itself through any path; no
    ///     chain runs more than <see cref="MaxDepth" /> trusts below the top; a deal held in two places is
    ///     stated identically in both; each row group is one deal's loans; and no deal's own group numbers
    ///     are carried by rows of a trust below it. Each deal's subtree is walked once, however often it is
    ///     held, so the check is linear in the holdings between distinct deals.
    /// </summary>
    private static Dictionary<string, Statement> Check(DealDto top, Dictionary<string, Entry> library)
    {
        var stated = new Dictionary<string, Statement>(StringComparer.Ordinal);
        var owner = new Dictionary<string, string>(StringComparer.Ordinal); // row group -> the deal whose loans carry it
        var path = new List<string> { top.DealName };
        Walk(top);
        var unheld = library.Keys.Where(n => !stated.ContainsKey(n)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        if (unheld.Count > 0)
            throw new InvalidOperationException(
                $"Deal {top.DealName}: underlyingDeals states {string.Join(", ", unheld)}, which no group in its tree holds.");
        return stated;

        void TooDeep(string name, int depth) => throw new InvalidOperationException(
            $"Deal {top.DealName}: its underlying chain {string.Join(" -> ", path)} -> {name} runs at least {depth} " +
            $"trusts deep, more than the {MaxDepth} the engine runs.");

        // The row groups claimed below this deal, and how many trusts deep its tree runs.
        (HashSet<string> Rows, int Height) Walk(DealDto deal)
        {
            var rows = new HashSet<string>(StringComparer.Ordinal);
            var height = 0;
            foreach (var (groupNum, block) in Blocks(deal))
            {
                var (u, entryKey) = Of(block, library, deal.DealName, groupNum);
                if (u.Deal == null || string.IsNullOrWhiteSpace(u.Deal.DealName) || u.Deal.Tranches.Count == 0)
                    throw new InvalidOperationException(
                        $"Deal {deal.DealName}: group {groupNum} states an underlying deal with no name or no classes.");
                var name = u.Deal.DealName;
                var where = $"Deal {deal.DealName}: group {groupNum}'s underlying {name}";
                if (u.Deal.GroupFirstPayDates is { Count: > 0 })
                    throw new InvalidOperationException(
                        $"{where} states groupFirstPayDates. An underlying deal's class cashflows are passed up one " +
                        "collateral month to one Payment Date; one whose groups start in different months is not supported.");
                if (path.Contains(name, StringComparer.Ordinal))
                    throw new InvalidOperationException(
                        $"Deal {deal.DealName}: group {groupNum}'s underlying chain returns to {name} " +
                        $"({string.Join(" -> ", path)} -> {name}). A deal cannot hold itself.");

                var map = RowGroups(u, where);
                foreach (var row in map.Values)
                {
                    if (string.IsNullOrEmpty(row))
                        throw new InvalidOperationException($"{where} states an empty collateral group.");
                    if (owner.TryGetValue(row, out var was) && was != name)
                        throw new InvalidOperationException(
                            $"{where}: the collateral rows of group {row} are claimed by two different underlying deals " +
                            $"({was} and {name}). Tag each trust's loans apart.");
                    owner[row] = name;
                }

                var key = entryKey ?? Key(u);
                if (stated.TryGetValue(name, out var s))
                {
                    if (s.Key != key)
                        throw new InvalidOperationException(
                            $"{where} is held in two places and stated differently in each. A child is one deal: state " +
                            "it identically wherever it is held, or once in underlyingDeals.");
                }
                else
                {
                    path.Add(name);
                    if (path.Count - 1 > MaxDepth)
                    {
                        path.RemoveAt(path.Count - 1);
                        TooDeep(name, path.Count);
                    }

                    var below = Walk(u.Deal);
                    path.RemoveAt(path.Count - 1);
                    below.Rows.UnionWith(map.Values);
                    s = new Statement(key, below.Rows, below.Height + 1);
                    stated[name] = s;
                }

                // A deal held at two depths runs deepest on the deeper path: checked on every path to it.
                if (path.Count - 1 + s.Height > MaxDepth)
                    TooDeep(name, path.Count - 1 + s.Height);
                rows.UnionWith(s.Rows);
                height = Math.Max(height, s.Height);
            }

            var groups = OwnGroups(deal);
            var mine = rows.Where(groups.Contains).OrderBy(r => r, StringComparer.Ordinal).FirstOrDefault();
            if (mine != null)
                throw new InvalidOperationException(
                    $"Deal {deal.DealName}: rows of a trust below it carry group {mine}, which is one of " +
                    $"{deal.DealName}'s own groups. Tag each trust's loans apart (e.g. \"2:CHILD\").");
            return (rows, height);
        }
    }

    /// <summary>The deal's own group numbers.</summary>
    private static HashSet<string> OwnGroups(DealDto deal)
    {
        var groups = new HashSet<string>(StringComparer.Ordinal) { MainGroup };
        foreach (var g in deal.UnifiedWaterfall?.Groups ?? new List<GroupWaterfallDto>())
            groups.Add(g.GroupNum);
        return groups;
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
    ///     distribute: the request's rows less the loans of every trust below it, plus each underlying
    ///     group's rows, minted from the held fraction of its child's class cashflows. A child the tree has
    ///     already run (held by another group, or by another deal at any depth) is not run again.
    /// </summary>
    /// <param name="request">the parent's request.</param>
    /// <param name="tree">the tree this deal is in (<see cref="Tree.Top" /> for a request's own deal).</param>
    /// <param name="runChild">runs a child's request one level down (the same waterfall, recursively).</param>
    public static Resolved Resolve(WaterfallRequest request, Tree tree, Func<WaterfallRequest, Tree, WaterfallResponse> runChild)
    {
        var deal = request.Deal;
        var all = tree.All;

        // Validate this deal's holdings; the tree's shape was checked whole at the top.
        var plans = new List<Plan>();
        var level = new List<ChildRun>(); // this deal's children, each once
        foreach (var (groupNum, block) in Blocks(deal))
        {
            var u = Of(block, all.Library, deal.DealName, groupNum).Underlying;
            var child = u.Deal!;
            var name = child.DealName;
            var where = $"Deal {deal.DealName}: group {groupNum}'s underlying {name}";
            var map = RowGroups(u, where);
            var loanGroups = LoanGroupsOf(child);
            var childGroups = OwnGroups(child);
            if (!loanGroups.IsSubsetOf(map.Keys) || !map.Keys.All(childGroups.Contains))
                throw new InvalidOperationException(
                    $"{where} is modelled whole: the collateral rows of each of its groups paid from loans must be " +
                    $"stated (groups {Names(loanGroups)}, and any group holding underlying certificates that also has " +
                    $"loans of its own, of groups {Names(childGroups)}), and are stated for groups {Names(map.Keys)}. " +
                    "State collateralGroup for a child of one group, or collateralGroups (each of the child's groups " +
                    "-> the group its rows carry).");

            if (u.Holdings == null || u.Holdings.Count == 0)
                throw new InvalidOperationException($"{where} states no holdings: say which class, and what fraction of it, the group holds.");
            var trancheByName = child.Tranches.ToDictionary(t => t.TrancheName, StringComparer.Ordinal);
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

            // One run per child in the whole tree: the tree's check made every statement of it identical.
            if (!all.Runs.TryGetValue(name, out var run))
            {
                run = new ChildRun(name, child, map, all.Stated[name].Rows, Factors(u, trancheByName, where));
                all.Runs[name] = run;
            }

            if (!level.Contains(run))
                level.Add(run);
            if (block.Subgroup != null && string.IsNullOrWhiteSpace(block.Subgroup))
                throw new InvalidOperationException($"{where} states an empty subgroup.");
            plans.Add(new Plan(groupNum, u, run, block.Subgroup));
        }

        // Run each child not yet run, on its own rows (its groups renumbered as the child states them)
        // plus the rows of every trust below it, which it hands further down.
        foreach (var run in level.Where(r => r.Response == null))
        {
            foreach (var g in run.RowGroups)
                if (!request.CollateralCashflows.Any(r => r.GroupNum == g.Value))
                    throw new InvalidOperationException(
                        $"Deal {deal.DealName}: underlying {run.Name}'s group {g.Key} has no collateral rows " +
                        $"(none carry group {g.Value}).");

            var toChild = run.RowGroups.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.Ordinal);
            var rows = new List<PeriodCashflowDto>();
            foreach (var r in request.CollateralCashflows)
            {
                if (toChild.TryGetValue(r.GroupNum, out var childGroup))
                {
                    var copy = Copy(r);
                    copy.GroupNum = childGroup;
                    rows.Add(copy);
                }
                else if (run.Rows.Contains(r.GroupNum))
                    rows.Add(r);
            }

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
            WaterfallResponse response;
            try
            {
                response = runChild(childRequest, tree.Down(run.Name));
            }
            catch (Exception ex)
            {
                var inner = Controllers.WaterfallController.Unwrap(ex);
                throw new InvalidOperationException($"Deal {deal.DealName}'s underlying {run.Name}: {inner.Message}", inner);
            }

            run.Months = (response.CollateralCashflows ?? new List<PeriodCashflowDto>())
                .Select(r => r.CashflowDate).Distinct().OrderBy(d => d).ToList();
            var dup = run.Months.GroupBy(d => (d.Year, d.Month)).FirstOrDefault(g => g.Count() > 1);
            if (dup != null)
                throw new InvalidOperationException(
                    $"Deal {deal.DealName}'s underlying {run.Name} distributes collateral on more than one date in " +
                    $"{dup.Key.Year}-{dup.Key.Month:00}. A child's class cashflows are passed up month by month.");
            run.CollateralMonthOf = Distributions(deal.DealName, run.Name, run.Months, response);
            run.Response = response;
        }

        // Mint each underlying group's rows. A group with loans of its own as well (a mixed group: pools
        // and Underlying Certificates in one Trust Asset Group) is paid from both: each month the held
        // classes' cash is added to its own row's.
        var claimed = new HashSet<string>(level.SelectMany(r => r.Rows), StringComparer.Ordinal);
        var collateral = request.CollateralCashflows.Where(r => !claimed.Contains(r.GroupNum)).ToList();
        foreach (var byGroup in plans.GroupBy(p => p.GroupNum))
            if (byGroup.Select(p => p.Subgroup == null).Distinct().Count() > 1)
                throw new InvalidOperationException(
                    $"Deal {deal.DealName}: group {byGroup.Key}'s underlying deals state a subgroup for some holdings " +
                    "and not others. A group whose underlying certificates are a subgroup of it states one for each.");
        foreach (var group in plans.GroupBy(p => (p.GroupNum, p.Subgroup)))
        {
            var (groupNum, subgroup) = group.Key;
            var (minted, io) = Mint(deal.DealName, groupNum, group.ToList(), Accretes(deal, groupNum));
            if (subgroup == null)
                AddToGroup(collateral, deal.DealName, groupNum, minted, io);
            else
                AddAsSubgroup(collateral, deal.DealName, groupNum, subgroup, minted, io);
            foreach (var p in group)
                all.Holdings.Add((tree.Chain.Count, new UnderlyingCashflowsDto
                {
                    Holder = deal.DealName,
                    GroupNum = p.GroupNum,
                    Subgroup = p.Subgroup,
                    DealName = p.Run.Name,
                    CollateralGroups = new Dictionary<string, string>(p.Run.RowGroups, StringComparer.Ordinal),
                    Holdings = p.Underlying.Holdings.Select(h => new HoldingDto { Class = h.Class, Fraction = h.Fraction }).ToList(),
                    GroupCollateral = minted
                }));
        }

        if (tree.Chain.Count > 1)
            return new Resolved(collateral, null, null);

        // The top: every holding in the tree, top down, and each deal's one run, in the order first held.
        var holdings = all.Holdings.OrderBy(h => h.Depth).Select(h => h.Holding).ToList();
        var deals = new Dictionary<string, UnderlyingDealCashflowsDto>(StringComparer.Ordinal);
        foreach (var h in holdings)
            if (!deals.ContainsKey(h.DealName))
            {
                var response = all.Runs[h.DealName].Response!;
                deals[h.DealName] = new UnderlyingDealCashflowsDto { TrancheCashflows = response.TrancheCashflows, Summary = response.Summary };
            }

        return new Resolved(collateral, holdings, deals);
    }

    /// <summary>
    ///     Put a group's minted rows into the collateral as its subgroup <paramref name="subgroup" /> (a mixed Trust
    ///     Asset Group: Subgroup 6A Ginnie Mae certificates, Subgroup 6B Underlying Certificates). Each row carries the
    ///     subgroup, beside the group's own rows of its other subgroups rather than summed into them: the group's rows
    ///     of a month are merged as any group's stated by subgroup, each subgroup's principal kept, so a notional on
    ///     SUBGROUP_6B or a SUBGROUP_SPLIT naming it reads it. The group's own rows must each state their subgroup,
    ///     none of them this one. Interest-only classes held are a notional subgroup (<see cref="PeriodCashflowDto.Notional" />):
    ///     a notional on it follows the held notional, and it adds no principal to the group's.
    /// </summary>
    private static void AddAsSubgroup(List<PeriodCashflowDto> collateral, string dealName, string groupNum,
        string subgroup, List<PeriodCashflowDto> minted, bool io)
    {
        var own = collateral.Where(r => r.GroupNum == groupNum).ToList();
        if (own.Any(r => string.IsNullOrEmpty(r.Subgroup)))
            throw new InvalidOperationException(
                $"Deal {dealName}: group {groupNum}'s underlying certificates are its subgroup {subgroup}, and rows of its " +
                "own state no subgroup. State the subgroup of each of the group's own rows.");
        if (own.Any(r => r.Subgroup == subgroup))
            throw new InvalidOperationException(
                $"Deal {dealName}: group {groupNum}'s underlying certificates are its subgroup {subgroup}, which rows of " +
                "its own state too. A subgroup is the certificates' or loans', not both.");
        // Interest-only classes held: the subgroup's rows are their notional (Notional), its balance falling as the
        // notional does and paying no principal into the group's (2025-071 Group 6: Subgroup 6B is two held IOs).
        foreach (var m in minted)
        {
            m.Subgroup = subgroup;
            if (io)
                m.Notional = true;
        }

        collateral.AddRange(minted);
    }

    /// <summary>
    ///     Put a group's minted rows into the collateral. A group with no rows of its own takes them as they
    ///     are. A mixed group's own row for a month becomes the sum of it and that month's minted row:
    ///     balances, principal, interest, net interest and prepayment penalties added, the rates weighted
    ///     by begin balance; its other fields (defaults, losses, fees, delinquency) are its loans' alone.
    ///     A month only one side pays keeps that side's row.
    /// </summary>
    private static void AddToGroup(List<PeriodCashflowDto> collateral, string dealName, string groupNum,
        List<PeriodCashflowDto> minted, bool io)
    {
        var own = new Dictionary<(int, int), int>();
        for (var i = 0; i < collateral.Count; i++)
            if (collateral[i].GroupNum == groupNum)
            {
                var r = collateral[i];
                if (!own.TryAdd((r.CashflowDate.Year, r.CashflowDate.Month), i))
                    throw new InvalidOperationException(
                        $"Deal {dealName}: group {groupNum} has two collateral rows of its own in {r.CashflowDate:yyyy-MM}; " +
                        "a group holding underlying certificates is paid month by month.");
            }

        if (own.Count == 0)
        {
            collateral.AddRange(minted);
            return;
        }

        if (io)
            throw new InvalidOperationException(
                $"Deal {dealName}: group {groupNum} has loans of its own and holds interest-only classes of its underlying " +
                "deals. Its collateral balance would add a notional to its loans' balance; this is not modelled yet.");

        foreach (var m in minted)
        {
            if (!own.TryGetValue((m.CashflowDate.Year, m.CashflowDate.Month), out var i))
            {
                collateral.Add(m);
                continue;
            }

            var r = collateral[i];
            if (r.CashflowDate != m.CashflowDate)
                throw new InvalidOperationException(
                    $"Deal {dealName}: group {groupNum}'s own loans pay on {r.CashflowDate:yyyy-MM-dd} and its underlying " +
                    $"certificates on {m.CashflowDate:yyyy-MM-dd}: a group paid on two days of a month is not modelled yet.");
            var sum = Copy(r);
            var begin = r.BeginBalance + m.BeginBalance;
            sum.Wac = begin > 0 ? (r.Wac * r.BeginBalance + m.Wac * m.BeginBalance) / begin : r.Wac;
            sum.NetWac = begin > 0 ? (r.NetWac * r.BeginBalance + m.NetWac * m.BeginBalance) / begin : r.NetWac;
            sum.BeginBalance = begin;
            sum.Balance = r.Balance + m.Balance;
            sum.ScheduledPrincipal = r.ScheduledPrincipal + m.ScheduledPrincipal;
            sum.UnscheduledPrincipal = r.UnscheduledPrincipal + m.UnscheduledPrincipal;
            sum.Interest = r.Interest + m.Interest;
            sum.NetInterest = r.NetInterest + m.NetInterest;
            sum.PrepaymentPenalty = r.PrepaymentPenalty + m.PrepaymentPenalty;
            // Both or neither: a group paid as an accreting pass-through is refused a row that states none.
            if (m.AccruedInterest != null)
                sum.AccruedInterest = r.AccruedInterest + m.AccruedInterest;
            collateral[i] = sum;
        }
    }

    /// <summary>
    ///     Which collateral month each of the child's distributions pays: its i-th distribution month is
    ///     its i-th collateral month. A child's classes pay on its pay dates, which may fall a month or more
    ///     after the collateral month they distribute: by default the engine moves the i-th collateral month
    ///     before the first pay date onto the i-th pay date, so a pool projected from the month before the
    ///     first distribution pays each month's collections the month after. The lag is read from the run:
    ///     its first distribution month less its first collateral month, which must hold for every
    ///     distribution. The parent's own groups follow the same convention, so a group's row for collateral
    ///     month m carries the child's distribution of m, and the parent pays it when the child does.
    /// </summary>
    private static Dictionary<(int, int), (int, int)> Distributions(string dealName, string childName,
        List<DateTime> collateral, WaterfallResponse response)
    {
        static int Index((int Year, int Month) k) => k.Year * 12 + k.Month - 1;
        var months = collateral.Select(d => (d.Year, d.Month)).ToList();
        var pays = response.TrancheCashflows.Values.SelectMany(c => c)
            .Select(c => (c.CashflowDate.Year, c.CashflowDate.Month)).Distinct().OrderBy(k => k).ToList();
        var where = $"Deal {dealName}'s underlying {childName}";
        if (pays.Count > months.Count)
            throw new InvalidOperationException(
                $"{where} pays its classes in {pays.Count} months, more than the {months.Count} months of collateral it " +
                "distributes: a child's class cashflows are passed up month by month, one collateral month each.");
        var map = new Dictionary<(int, int), (int, int)>();
        for (var i = 0; i < pays.Count; i++)
        {
            if (Index(pays[i]) - Index(months[i]) != Index(pays[0]) - Index(months[0]))
                throw new InvalidOperationException(
                    $"{where} distributes collateral month {months[0].Year}-{months[0].Month:00} in " +
                    $"{pays[0].Year}-{pays[0].Month:00}, but collateral month {months[i].Year}-{months[i].Month:00} in " +
                    $"{pays[i].Year}-{pays[i].Month:00}: its classes do not pay a fixed number of months after the collateral " +
                    "they distribute (a child paying other than monthly), which is not modelled yet.");
            map[pays[i]] = months[i];
        }

        return map;
    }

    /// <summary>The child classes' current balances, as factors on their original balances.</summary>
    private static Dictionary<string, FactorEntry>? Factors(UnderlyingDealDto u, Dictionary<string, TrancheDto> trancheByName,
        string where)
    {
        if (u.CurrentBalances is not { Count: > 0 })
            return null;
        var factors = new Dictionary<string, FactorEntry>(StringComparer.Ordinal);
        foreach (var (cls, bal) in u.CurrentBalances)
        {
            if (!trancheByName.TryGetValue(cls, out var t))
                throw new InvalidOperationException($"{where}: a current balance is stated for class '{cls}', which {u.Deal!.DealName} does not state.");
            if (double.IsNaN(bal) || double.IsInfinity(bal) || bal < 0)
                throw new InvalidOperationException($"{where}: class {cls}'s current balance is {bal.ToString(CultureInfo.InvariantCulture)}.");
            if (t.OriginalBalance <= 0)
                throw new InvalidOperationException($"{where}: class {cls} has no original balance to state a current balance against.");
            factors[cls] = new FactorEntry { Factor = bal / t.OriginalBalance };
        }

        return factors;
    }

    /// <summary>True when the group is paid as an accreting pass-through, which reads its collateral's accrued interest.</summary>
    private static bool Accretes(DealDto deal, string groupNum)
    {
        var uw = deal.UnifiedWaterfall;
        var steps = groupNum == MainGroup
            ? uw?.Steps
            : uw?.Groups?.FirstOrDefault(g => g.GroupNum == groupNum)?.Steps;
        return steps?.Any(s => s.Type.Equals(UnifiedWaterfallBuilder.AccretingPassThrough, StringComparison.OrdinalIgnoreCase)) ?? false;
    }

    /// <summary>
    ///     One group's collateral rows from the classes it holds: each period, the held fraction of each
    ///     class's scheduled and unscheduled principal, interest (as interest and net interest, net of the
    ///     penalties the class was paid as interest), begin and end balance, and prepayment penalties,
    ///     summed over the group's holdings. An interest-only
    ///     class is held for its interest on a notional: its rows carry the notional as the balance and
    ///     no principal. Held beside a principal class it adds its interest and no balance. A period is a month of the child's collateral; the rate is the period's interest
    ///     over its begin balance.
    ///     <para>
    ///         For a group paid as an accreting pass-through (<paramref name="accretes" />) each row also states the
    ///         interest its classes accrued, whether paid or added to their balances. A held accrual (Z) class accretes
    ///         by an interest it is credited and an equal negative principal, so the row's interest and principal still
    ///         sum to the cash it is paid: nothing while it accretes. "The related Underlying Certificates are also
    ///         Accrual Classes": the group's class accretes with them and is paid when they are.
    ///     </para>
    /// </summary>
    private static (List<PeriodCashflowDto> Rows, bool Io) Mint(string dealName, string groupNum, List<Plan> plans,
        bool accretes)
    {
        var holdings = new List<(Plan Plan, HoldingDto Holding, bool Io, Dictionary<(int, int), TrancheCashflowDto> ByMonth)>();
        foreach (var p in plans)
        foreach (var h in p.Underlying.Holdings)
        {
            var where = $"Deal {dealName}: group {groupNum}'s underlying {p.Run.Name} class {h.Class}";
            if (!p.Run.Response!.TrancheCashflows.TryGetValue(h.Class, out var cfs))
                throw new InvalidOperationException($"{where}: the child's waterfall returned no cashflows for it.");
            // Keyed by the collateral month each payment distributes.
            var byMonth = new Dictionary<(int, int), TrancheCashflowDto>();
            foreach (var c in cfs)
                if (!byMonth.TryAdd(p.Run.CollateralMonthOf[(c.CashflowDate.Year, c.CashflowDate.Month)], c))
                    throw new InvalidOperationException(
                        $"{where} pays more than once in {c.CashflowDate:yyyy-MM}. A child's class cashflows are passed up month by month.");
            if (byMonth.Count > 0)
            {
                var last = byMonth.Keys.Max();
                var gap = p.Run.Months.Select(d => (d.Year, d.Month)).FirstOrDefault(k => k.CompareTo(last) < 0 && !byMonth.ContainsKey(k));
                if (gap != default)
                    throw new InvalidOperationException(
                        $"{where} has no cashflow distributing collateral month {gap.Item1}-{gap.Item2:00}: its payments " +
                        "do not line up with the child's collateral month by month.");
            }

            var wd = cfs.FirstOrDefault(c => Math.Abs(c.Writedown) > 1e-9);
            if (wd != null)
                throw new InvalidOperationException(
                    $"{where} is written down in {wd.CashflowDate:yyyy-MM}. A written-down underlying class is not passed up to a group yet.");

            var tranche = p.Underlying.Deal!.Tranches.First(t => t.TrancheName == h.Class);
            var io = new Tranche { CashflowType = tranche.CashflowType }.CashflowTypeEnum == CashflowType.InterestOnly;
            holdings.Add((p, h, io, byMonth));
        }

        // Both kinds held (a trust's principal class and an interest-only class of it): the group's balance is the
        // principal classes', and the interest-only ones add their interest to it and no balance.
        var both = holdings.Any(x => x.Io) && holdings.Any(x => !x.Io);

        var dates = plans.SelectMany(p => p.Run.Months).Distinct().OrderBy(d => d).ToList();
        if (dates.GroupBy(d => (d.Year, d.Month)).Any(g => g.Count() > 1))
            throw new InvalidOperationException(
                $"Deal {dealName}: group {groupNum}'s underlying deals pay on different days of a month, which is not modelled yet.");

        var rows = new List<PeriodCashflowDto>();
        foreach (var date in dates)
        {
            var month = (date.Year, date.Month);
            var row = new PeriodCashflowDto { CashflowDate = date, GroupNum = groupNum };
            if (accretes)
                row.AccruedInterest = 0;
            foreach (var (_, h, io, byMonth) in holdings)
            {
                if (!byMonth.TryGetValue(month, out var c))
                    continue;
                var f = h.Fraction;
                if (!io || !both)
                {
                    row.BeginBalance += f * c.BeginBalance;
                    row.Balance += f * c.Balance;
                }

                // A class's penalty share is paid it as interest and reported apart (PayPrepaymentPenaltyStep):
                // the group collects it once, as its penalty, never as interest that would set its net WAC.
                row.Interest += f * (c.Interest - c.PrepaymentPenalty);
                row.PrepaymentPenalty += f * c.PrepaymentPenalty;
                if (accretes)
                    row.AccruedInterest += f * (c.Interest - c.PrepaymentPenalty + c.CapitalizedInterest);
                if (!io)
                {
                    row.ScheduledPrincipal += f * c.ScheduledPrincipal;
                    row.UnscheduledPrincipal += f * c.UnscheduledPrincipal;
                }
            }

            // Its penalties go on to be collected: they are paid as they come, on no balance.
            if (both && row.BeginBalance < 0.01 && row.Interest > 0.01)
                throw new InvalidOperationException(
                    $"Deal {dealName}: group {groupNum}'s interest-only classes are paid {row.Interest:N2} in " +
                    $"{date:yyyy-MM}, after its principal classes have retired. A group is paid while it has a balance: " +
                    "an interest-only class that outlives them is not modelled yet.");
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
        return (rows, holdings.All(x => x.Io));
    }

    private static PeriodCashflowDto Copy(PeriodCashflowDto r) =>
        JsonSerializer.Deserialize<PeriodCashflowDto>(JsonSerializer.Serialize(r, ApiJson.Options), ApiJson.Options)!;


    /// <summary>A group's holding of a child, and the subgroup of the group it is, when it states one.</summary>
    private sealed record Plan(string GroupNum, UnderlyingDealDto Underlying, ChildRun Run, string? Subgroup);

    internal sealed class ChildRun
    {
        public ChildRun(string name, DealDto deal, Dictionary<string, string> rowGroups, HashSet<string> rows,
            Dictionary<string, FactorEntry>? factors)
        {
            Name = name;
            Deal = deal;
            RowGroups = rowGroups;
            Rows = rows;
            Factors = factors;
        }

        public string Name { get; }
        public DealDto Deal { get; }

        /// <summary>The child's group number -> the group its rows carry in the parent's collateral.</summary>
        public Dictionary<string, string> RowGroups { get; }

        /// <summary>Every row group the child's loans and the loans of each trust below it carry.</summary>
        public HashSet<string> Rows { get; }

        public Dictionary<string, FactorEntry>? Factors { get; }

        /// <summary>The child's run, once it has run: shared by every group in the tree that holds it.</summary>
        public WaterfallResponse? Response { get; set; }

        /// <summary>The dates of the child's own collateral rows: one a month.</summary>
        public List<DateTime> Months { get; set; } = new();

        /// <summary>The month each of the child's distributions pays -> the collateral month it distributes.</summary>
        public Dictionary<(int, int), (int, int)> CollateralMonthOf { get; set; } = new();
    }
}

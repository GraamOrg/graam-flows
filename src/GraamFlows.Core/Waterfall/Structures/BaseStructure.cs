using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.RulesEngine;
using GraamFlows.Triggers;
using GraamFlows.Util;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.Waterfall.Structures;

public abstract class BaseStructure : IWaterfall
{
    public abstract DealCashflows Waterfall(IDeal deal, IRateProvider rateProvider, DateTime firstProjectionDate,
        CollateralCashflows cashflows, IAssumptionMill assumps, ITrancheAllocator trancheAllocator);

    public abstract List<InputField> GetInputs(IDeal deal);

    internal void PaySequentialClass(DynamicGroup dynamicGroup, IEnumerable<DynamicClass> dynamicClasses,
        DateTime cashflowDate, double unschedPrin, double schedPrin)
    {
        var dynamicClassesList = dynamicClasses as IList<DynamicClass> ?? dynamicClasses.ToList();
        if (!dynamicClassesList.Any())
        {
            if (unschedPrin + schedPrin > 100)
                throw new ArgumentException(
                    $"Attempting to pay class with {schedPrin + unschedPrin} but there are no classes to pay");
            return;
        }

        var totBal = dynamicClassesList.Where(dc => dc.DealStructure.ExchangableTranche == null).Sum(dc => dc.Balance);
        var totOrigBal = dynamicClassesList.Where(dc => dc.DealStructure.ExchangableTranche == null)
            .Sum(dc => dc.Tranche.OriginalBalance);

        double waterfallFactor = 1;
        if (unschedPrin + schedPrin > totBal)
            waterfallFactor = totBal / (unschedPrin + schedPrin);

        foreach (var dynamicClass in dynamicClassesList.Where(dc => !dc.IsExchangable()))
        {
            var pmtFactor = 1.0;
            if (dynamicClass.DealStructure.ExchangableTranche == null)
                pmtFactor = dynamicClass.Tranche.OriginalBalance * dynamicClass.Tranche.Factor /
                            dynamicClassesList.Sum(c => c.Tranche.OriginalBalance * c.Tranche.Factor);
            var unschedPrinToPay = unschedPrin * pmtFactor * waterfallFactor;
            var schedPrinToPay = schedPrin * pmtFactor * waterfallFactor;
            dynamicClass.Pay(cashflowDate, unschedPrinToPay, schedPrinToPay);
            PayPseudoClass(dynamicClass, cashflowDate, unschedPrinToPay, schedPrinToPay);
            PayExchClass(dynamicGroup, dynamicClassesList, dynamicClass, cashflowDate, schedPrinToPay,
                unschedPrinToPay);
        }

        if (waterfallFactor < 1)
            PaySequentialClass(dynamicGroup, dynamicGroup.SeniorSequentialClass(), cashflowDate,
                unschedPrin * (1 - waterfallFactor), schedPrin * (1 - waterfallFactor));
    }

    /// <summary>A notional reference to one of the class's group's Segments: "SEGMENT_1".</summary>
    public const string SegmentNotionalPrefix = "SEGMENT_";

    /// <summary>A notional reference to one subgroup's collateral: "SUBGROUP_1B".</summary>
    public const string SubgroupNotionalPrefix = "SUBGROUP_";

    /// <summary>
    ///     What a notional on subgroups' collateral (<paramref name="references" /> naming
    ///     "SUBGROUP_k", one or several) is paid down this period, or null when it names none or
    ///     none of them has a row this period (each paid off, so the notional pays nothing). The
    ///     notional falls as their balance does, from the share of it the notional began the period
    ///     at: one share for all of them, as the document states one percentage of their Trust
    ///     Assets together. Or, when the class states <c>notionalWeights</c> for its subgroups ("71.43%
    ///     of the Subgroup 9B and 82.14% of the Subgroup 9C Trust Assets"), at each subgroup's own
    ///     share of its principal, as a notional on classes at weights is. A subgroup is the class's own
    ///     group's when that group's collateral states it, else the one other group's that does
    ///     (<see cref="DynamicDeal.GroupOfSubgroup" />): "$50,000,000 100% of the Subgroup 23A Trust Assets"
    ///     and "100% of NF" is an MX class of Groups 23 and 3. One no collateral states is refused.
    /// </summary>
    protected static (double Unscheduled, double Scheduled, double Loss)? SubgroupNotional(DynamicGroup dynGroup,
        IEnumerable<PeriodCashflows> periodCfs, DynamicClass notionalClass, IEnumerable<string> references,
        DateTime cashflowDate)
    {
        var keys = references.Select(r => r.Trim())
            .Where(n => n.StartsWith(SubgroupNotionalPrefix, StringComparison.Ordinal))
            .Select(n => n[SubgroupNotionalPrefix.Length..]).ToList();
        if (keys.Count == 0)
            return null;
        var call = $"Notional class '{notionalClass.Tranche.TrancheName}'";
        var rows = periodCfs.ToList();
        var present = new List<SubgroupPrincipal>();
        var presentKeys = new List<string>();
        foreach (var key in keys)
        {
            var group = dynGroup.DynamicDeal!.GroupOfSubgroup($"{call} follows", dynGroup.GroupNum, key);
            // Stated in the run but not this period: paid off, so it adds nothing.
            if (rows.SingleOrDefault(pcf => pcf.GroupNum == group)?.Subgroups is { } subgroups &&
                subgroups.TryGetValue(key, out var sub))
            {
                present.Add(sub);
                presentKeys.Add(key);
            }
        }

        if (present.Count == 0)
            return null;
        // At each subgroup's own share (notionalWeights, keyed by its reference): its principal at
        // that share, with no share of the notional's begin balance (as PayNotionalClasses' weights).
        var weights = notionalClass.DealStructure?.NotionalWeights;
        if (weights != null && weights.Count > 0)
        {
            double wu = 0, ws = 0, wl = 0;
            for (var i = 0; i < present.Count; i++)
            {
                var w = weights[SubgroupNotionalPrefix + presentKeys[i]];
                wu += (present[i].Unscheduled + present[i].Recovery) * w;
                ws += present[i].Scheduled * w;
                wl += present[i].Loss * w;
            }

            return (wu, ws, wl);
        }

        // Summed in the order stated, so one subgroup's is exactly its own row's.
        double begin = 0, unscheduled = 0, scheduled = 0, loss = 0;
        foreach (var sub in present)
        {
            begin += sub.BeginBalance;
            unscheduled += sub.Unscheduled + sub.Recovery;
            scheduled += sub.Scheduled;
            loss += sub.Loss;
        }

        var share = begin > 0.01 ? notionalClass.BeginBalance(cashflowDate) / begin : 0;
        return (unscheduled * share, scheduled * share, loss * share);
    }

    /// <summary>
    ///     What a notional on a group's collateral is paid down this period at <paramref name="share" /> of it:
    ///     the group's unscheduled principal with its recoveries, its scheduled principal, and its loss.
    /// </summary>
    protected static (double Unscheduled, double Scheduled, double Loss) GroupNotional(PeriodCashflows periodCf,
        double share) =>
        ((periodCf.UnscheduledPrincipal + periodCf.RecoveryPrincipal) * share, periodCf.ScheduledPrincipal * share,
            periodCf.CollateralLoss * share);

    /// <summary>A notional reference to a group's collateral: "GROUP_9".</summary>
    private const string GroupNotionalPrefix = "GROUP_";

    /// <summary>
    ///     True when a stated notional names collateral with classes, or several groups' collateral
    ///     ("GROUP_9,HA"): read only with a weight for each reference (<see cref="WeightedNotional" />).
    ///     Subgroups alone are <see cref="IsSubgroupNotional" />'s.
    /// </summary>
    private static bool IsWeightedCollateralNotional(string? stated, IReadOnlyDictionary<string, double>? weights)
    {
        if (weights is not { Count: > 0 } || string.IsNullOrWhiteSpace(stated) || IsSubgroupNotional(stated))
            return false;
        return stated.Split(',').Select(r => r.Trim()).Any(r =>
            r.StartsWith(GroupNotionalPrefix, StringComparison.Ordinal) ||
            r.StartsWith(SubgroupNotionalPrefix, StringComparison.Ordinal));
    }

    /// <summary>
    ///     What a notional on classes and collateral together, at a stated share of each
    ///     (<c>notionalWeights</c>: "60% of the Group 9 Trust Assets and 10% of Class HA"), is paid down
    ///     this period: the sum, over its references, of each one's weight times its principal (a class's,
    ///     a group's collateral's as <see cref="GroupNotional" />, its own group's subgroups' as
    ///     <see cref="SubgroupNotional" />), and its writedown the same way. A reference with no row
    ///     this period is paid off and adds nothing.
    /// </summary>
    private static (double Unscheduled, double Scheduled, double Loss) WeightedNotional(
        IReadOnlyList<DynamicGroup> dynGroups, IReadOnlyList<PeriodCashflows> periodCfs, DynamicClass notionalClass,
        string stated, IReadOnlyDictionary<string, double> weights, DateTime cashflowDate)
    {
        var refs = stated.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        double unscheduled = 0, scheduled = 0, loss = 0;
        foreach (var name in refs)
        {
            if (name.StartsWith(SubgroupNotionalPrefix, StringComparison.Ordinal))
                continue;
            if (name.StartsWith(GroupNotionalPrefix, StringComparison.Ordinal))
            {
                var periodCf = periodCfs.SingleOrDefault(p => p.GroupNum == name[GroupNotionalPrefix.Length..]);
                if (periodCf == null)
                    continue;
                var (u, s, l) = GroupNotional(periodCf, weights[name]);
                (unscheduled, scheduled, loss) = (unscheduled + u, scheduled + s, loss + l);
                continue;
            }

            var dc = dynGroups.Select(g => g.ClassByName(name)).FirstOrDefault(c => c != null) ??
                     throw new DealModelingException(notionalClass.DynamicGroup.Deal.DealName,
                         $"Class '{notionalClass.Tranche.TrancheName}' states a notional that follows " +
                         $"'{name}', which is not a class of this deal.");
            var ccf = dc.GetCashflow(cashflowDate);
            if (ccf == null)
                continue;
            unscheduled += ccf.UnscheduledPrincipal * weights[name];
            scheduled += ccf.ScheduledPrincipal * weights[name];
            loss += ccf.Writedown * weights[name];
        }

        if (SubgroupNotional(notionalClass.DynamicGroup, periodCfs, notionalClass, refs, cashflowDate) is { } subs)
            (unscheduled, scheduled, loss) = (unscheduled + subs.Unscheduled, scheduled + subs.Scheduled,
                loss + subs.Loss);
        return (unscheduled, scheduled, loss);
    }

    // Each group's notional classes and the classes each one follows, read on the run's first
    // Payment Date: both follow from the deal's classes, which do not change during a run. Keyed by
    // the run's own group object, with the groups it was read across.
    private readonly Dictionary<DynamicGroup, (IReadOnlyList<DynamicGroup> Groups,
        List<(DynamicClass Notional, List<string> Names, List<DynamicClass> Follows)> Plan)> _notionalPlans = new();

    private List<(DynamicClass Notional, List<string> Names, List<DynamicClass> Follows)> NotionalPlan(DynamicGroup dynGroup,
        IReadOnlyList<DynamicGroup> groups)
    {
        if (_notionalPlans.TryGetValue(dynGroup, out var cached) && cached.Groups.Count == groups.Count &&
            cached.Groups.Select((g, i) => ReferenceEquals(g, groups[i])).All(x => x))
            return cached.Plan;

        var plan = new List<(DynamicClass, List<string>, List<DynamicClass>)>();
        foreach (var notionalClass in dynGroup.DynamicClasses
                     .Where(dc => dc.DealStructure?.PayFromEnum == PayFromEnum.Notional))
        {
            var notionals = new List<string>();
            if (notionalClass.DealStructure.ExchangableTranche != null)
                notionals.AddRange(notionalClass.DealStructure.ExchangableTranche.Split(','));
            notionals = notionals.Distinct().ToList();

            var propClasses = notionals
                .SelectMany(nc => groups.Select(dg => dg.ClassByName(nc.Trim())).Where(dc => dc != null))
                .ToList();
            plan.Add((notionalClass, notionals, propClasses));
        }

        _notionalPlans[dynGroup] = (groups.ToList(), plan);
        return plan;
    }

    /// <summary>
    ///     What a notional on a dollar band of one group's or subgroup's collateral, or of classes taken together
    ///     (<see cref="NotionalSlice" />: "the first $43,135,741 of the Subgroup 5A Trust Assets", "the last
    ///     $283,338,000 of GA, GB and GZ (in the aggregate)"), is paid down this period, or null when that
    ///     collateral has no row this period (paid off, so the band pays nothing). After the period the notional is
    ///     its original balance × clamp(balance − From, 0, To − From) / (To − From) (the original is the stated
    ///     share of the band, printed to the whole dollar: the builder checks it): its principal is the band's fall as
    ///     the collateral's principal is paid, split between scheduled and unscheduled as that principal is, and its
    ///     writedown the band's fall as the collateral's loss is taken after it. An accrual class's accretion is
    ///     negative scheduled principal, so in the aggregate it offsets the principal it is paid out as; where
    ///     either part is negative the band's whole move is booked as scheduled. A band above the balance when
    ///     the notional is first paid is refused: the document's slices lie within it.
    /// </summary>
    private static (double Unscheduled, double Scheduled, double Loss)? SliceNotional(DynamicGroup ownGroup,
        IReadOnlyList<DynamicGroup> groups, IEnumerable<PeriodCashflows> periodCfs, DynamicClass notionalClass,
        string stated, NotionalSlice slice, DateTime cashflowDate)
    {
        var references = stated.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var reference = references[0];
        double begin = 0, scheduled = 0, unscheduled = 0, loss = 0;
        var classes = references.Select(r => groups.Select(g => g.ClassByName(r)).FirstOrDefault(c => c != null)).ToList();
        if (classes.All(c => c != null))
        {
            foreach (var c in classes)
            {
                var cf = c!.GetCashflow(cashflowDate);
                begin += cf.BeginBalance;
                scheduled += cf.ScheduledPrincipal;
                unscheduled += cf.UnscheduledPrincipal;
                loss += cf.Writedown;
            }
        }
        else if (reference.StartsWith(SubgroupNotionalPrefix, StringComparison.Ordinal))
        {
            var key = reference[SubgroupNotionalPrefix.Length..];
            var periodCf = periodCfs.SingleOrDefault(pcf => pcf.GroupNum == ownGroup.GroupNum);
            if (periodCf == null)
                return null;
            if (periodCf.StatedSubgroups == null || !periodCf.StatedSubgroups.Contains(key))
                throw new DealModelingException(ownGroup.Deal.DealName,
                    $"Notional class '{notionalClass.Tranche.TrancheName}' follows subgroup {key}, which " +
                    "the collateral does not state.");
            if (periodCf.Subgroups == null || !periodCf.Subgroups.TryGetValue(key, out var sub))
                return null;
            (begin, scheduled, unscheduled, loss) = (sub.BeginBalance, sub.Scheduled, sub.Unscheduled + sub.Recovery,
                sub.Loss);
        }
        else
        {
            var periodCf = periodCfs.SingleOrDefault(pcf => pcf.GroupNum == reference[GroupNotionalPrefix.Length..]);
            if (periodCf == null)
                return null;
            (begin, scheduled, unscheduled, loss) = (periodCf.BeginBalance, periodCf.ScheduledPrincipal,
                periodCf.UnscheduledPrincipal + periodCf.RecoveryPrincipal, periodCf.CollateralLoss);
        }

        if (Math.Abs(notionalClass.BeginBalance(cashflowDate) - notionalClass.Tranche.OriginalBalance) < 0.01 &&
            begin < slice.To - 0.01)
            throw new DealModelingException(ownGroup.Deal.DealName,
                $"Notional class '{notionalClass.Tranche.TrancheName}' follows the band ${slice.From:N2} to " +
                $"${slice.To:N2} of {stated}, whose balance is ${begin:N2} when the class is first " +
                "paid: the band is above the balance.");
        var width = slice.To - slice.From;
        var weight = notionalClass.Tranche.OriginalBalance / width;
        double Band(double balance) => Math.Clamp(balance - slice.From, 0, width);
        var principal = scheduled + unscheduled;
        var paid = weight * (Band(begin) - Band(begin - principal));
        var lost = weight * (Band(begin - principal) - Band(begin - principal - loss));
        return principal > 0 && scheduled >= 0 && unscheduled >= 0
            ? (paid * unscheduled / principal, paid * scheduled / principal, lost)
            : (0, paid, lost);
    }

    protected void PayNotionalClasses(DateTime cashflowDate, IEnumerable<DynamicGroup> dynGroups,
        IEnumerable<PeriodCashflows> periodCfs)
    {
        var groupList = dynGroups as IReadOnlyList<DynamicGroup> ?? dynGroups.ToList();
        foreach (var dynGroup in groupList)
        {
            foreach (var (notionalClass, notionals, propClasses) in NotionalPlan(dynGroup, groupList))
            {
                // A notional that ends ("for the first six Accrual Periods and 0% thereafter"): on
                // the first cash-flow date on or after its end, what is left of it is paid off, so
                // it accrues this period's interest and none after. From then on it follows nothing:
                // the principal of the classes it followed would run it below zero.
                if (notionalClass.DealStructure.NotionalEndDate is { } end && cashflowDate >= end)
                {
                    notionalClass.Pay(cashflowDate, 0, Math.Max(notionalClass.CurrentBalance(cashflowDate), 0));
                    continue;
                }

                // A band of one group's or subgroup's collateral, or of classes ("the first $X of the Subgroup
                // 5A Trust Assets", "of GA, GB and GZ (in the aggregate)"): it follows that band alone.
                if (notionalClass.DealStructure.NotionalSlice is { } slice)
                {
                    if (SliceNotional(dynGroup, groupList, periodCfs, notionalClass,
                            notionalClass.DealStructure.ExchangableTranche!, slice, cashflowDate) is { } band)
                    {
                        notionalClass.Pay(cashflowDate, band.Unscheduled, band.Scheduled);
                        notionalClass.Writedown(cashflowDate, band.Loss);
                    }

                    continue;
                }

                var proportion = notionalClass.Tranche.OriginalBalance /
                                 propClasses.Sum(pc => pc.Tranche.OriginalBalance);

                if (double.IsNaN(proportion) || double.IsInfinity(proportion))
                    proportion = 0;

                // A notional at a different share of each class it follows (notionalWeights):
                // each class's principal and writedown at its own share; otherwise one share for
                // all of them, the notional's original over theirs.
                var weights = notionalClass.DealStructure.NotionalWeights;
                double Weight(DynamicClass pc) => weights == null ? 1.0 : weights[pc.Tranche.TrancheName];

                var usp = propClasses.Sum(pc => GetExchangeShare(pc.DynamicGroup, notionalClass, pc,
                    pc.GetCashflow(cashflowDate).UnscheduledPrincipal) * Weight(pc));
                var sp = propClasses.Sum(pc => GetExchangeShare(pc.DynamicGroup, notionalClass, pc,
                    pc.GetCashflow(cashflowDate).ScheduledPrincipal) * Weight(pc));
                var wd = propClasses.Sum(pc =>
                    GetExchangeShare(pc.DynamicGroup, notionalClass, pc, pc.GetCashflow(cashflowDate).Writedown) *
                    Weight(pc));

                // With no weights, x * 1.0 is x exactly, so the sum and the one proportion are what
                // they always were.
                var classShare = weights == null ? proportion : 1.0;
                notionalClass.Pay(cashflowDate, usp * classShare, sp * classShare);
                notionalClass.Writedown(cashflowDate, wd * classShare);

                // pay notionals from exchange shares
                var exchShares = notionalClass.DynamicGroup.Deal.ExchShares
                    .Where(e => e.ClassGroupName == notionalClass.Tranche.TrancheName).ToList();
                foreach (var exchShare in exchShares)
                    if (exchShare.TrancheName.StartsWith("GROUP"))
                    {
                        var origGroupBal = dynGroup.DealClasses.Sum(dc => dc.Tranche.OriginalBalance);
                        var prop = exchShare.Quantity / origGroupBal;
                        var periodCf = periodCfs.SingleOrDefault(pcf => pcf.GroupNum == dynGroup.GroupNum);
                        if (periodCf == null)
                            continue;

                        notionalClass.Pay(cashflowDate,
                            (periodCf.UnscheduledPrincipal + periodCf.RecoveryPrincipal) * prop,
                            periodCf.ScheduledPrincipal * prop);
                        notionalClass.Writedown(cashflowDate, periodCf.CollateralLoss * prop);
                    }
                    else
                    {
                        var exShareClasses = dynGroup.ClassesByNameOrTag(exchShare.TrancheName);
                        if (!exShareClasses.Any())
                            continue;

                        var prop = exchShare.Quantity / dynGroups
                            .SelectMany(dg => dg.ClassesByNameOrTag(exchShare.TrancheName))
                            .Sum(dg => dg.Tranche.OriginalBalance);
                        var exchCf = exShareClasses.Select(ex => ex.GetCashflow(cashflowDate)).ToList();
                        notionalClass.Pay(cashflowDate, exchCf.Sum(cf => cf.UnscheduledPrincipal) * prop,
                            exchCf.Sum(cf => cf.ScheduledPrincipal) * prop);
                        notionalClass.Writedown(cashflowDate, exchCf.Sum(cf => cf.Writedown) * prop);
                    }

                // pay notionals off of subgroups' collateral ("SUBGROUP_1B", or "SUBGROUP_6B,SUBGROUP_6C"
                // for "100% of the Subgroup 6B and 6C Trust Assets"): the notional falls as their
                // balance does, from the share of it the notional began the period at, as a group's
                // notional does from the group's.
                if (SubgroupNotional(dynGroup, periodCfs, notionalClass, notionals, cashflowDate) is { } subs)
                {
                    notionalClass.Pay(cashflowDate, subs.Unscheduled, subs.Scheduled);
                    notionalClass.Writedown(cashflowDate, subs.Loss);
                }

                // A share of a Segment ("3.8461530943% of Segment 1"): it falls as the Segment's own balance does.
                foreach (var reference in notionals.Where(n => n.StartsWith(SegmentNotionalPrefix, StringComparison.Ordinal)))
                {
                    var segment = reference[SegmentNotionalPrefix.Length..];
                    var paid = dynGroup.Segments.PaidOn(segment, cashflowDate) ??
                               throw new DealModelingException(dynGroup.Deal.DealName,
                                   $"Class '{notionalClass.Tranche.TrancheName}' states a notional on Segment {segment}, " +
                                   "which its group's structures do not pay.");
                    var begin = dynGroup.Segments.BeginBalance(segment, cashflowDate);
                    var share = begin > 0.01 ? notionalClass.BeginBalance(cashflowDate) / begin : 0;
                    notionalClass.Pay(cashflowDate, paid.Unscheduled * share, paid.Scheduled * share);
                    notionalClass.Writedown(cashflowDate, paid.Loss * share);
                }

                // pay notionals off of groups: at the share of each the class states (notionalWeights, "60% of
                // the Group 9 Trust Assets" beside its classes), or from the share of the group the notional
                // began the period at, when it follows that group alone.
                foreach (var reference in notionals.Where(n => n.ToUpper().StartsWith("GROUP")))
                {
                    var periodCf = periodCfs.SingleOrDefault(pcf => pcf.GroupNum == reference.Replace("GROUP_", ""));
                    if (periodCf == null)
                        continue;

                    proportion = weights != null
                        ? weights[reference]
                        : notionalClass.BeginBalance(cashflowDate) / periodCf.BeginBalance;
                    if (double.IsNaN(proportion) || double.IsInfinity(proportion))
                        proportion = 0;

                    var (unscheduled, scheduled, loss) = GroupNotional(periodCf, proportion);
                    notionalClass.Pay(cashflowDate, unscheduled, scheduled);
                    notionalClass.Writedown(cashflowDate, loss);
                }
            }
        }
    }

    // The exchange classes in settlement order and each one's components, for the groups they were
    // read from. Both follow from the deal's classes and shares alone, which do not change during a
    // run, so they are read on the run's first Payment Date and not again. Keyed by the run's own
    // group objects: another run (another structure's groups) reads its own.
    private List<DynamicGroup>? _exchPlanGroups;
    private List<DynamicClass>? _exchOrder;
    private Dictionary<DynamicClass, List<(DynamicTranche Tranche, double Proportion)>?>? _exchComponents;

    private (List<DynamicClass> Order, Func<DynamicClass, List<(DynamicTranche Tranche, double Proportion)>?> ComponentsOf)
        ExchangePlan(List<DynamicGroup> groups)
    {
        var same = _exchPlanGroups != null && _exchPlanGroups.Count == groups.Count;
        for (var i = 0; same && i < groups.Count; i++)
            same = ReferenceEquals(_exchPlanGroups![i], groups[i]);
        if (!same)
        {
            var exchClasses = groups.SelectMany(g => g.DynamicClasses)
                .Where(dc => dc.DealStructure?.PayFromEnum == PayFromEnum.Exchange)
                .Distinct()
                .ToList();
            var tranchesByName = TranchesByName(groups);
            var components = new Dictionary<DynamicClass, List<(DynamicTranche Tranche, double Proportion)>?>();
            List<(DynamicTranche Tranche, double Proportion)>? Read(DynamicClass dc)
            {
                if (!components.TryGetValue(dc, out var c))
                    components[dc] = c = ExchangeComponentsOf(tranchesByName, dc);
                return c;
            }

            _exchOrder = OrderExchangeClassesByDependency(exchClasses, Read);
            _exchComponents = components;
            _exchPlanGroups = groups.ToList();
        }

        var plan = _exchComponents!;
        return (_exchOrder!, dc => plan.TryGetValue(dc, out var c) ? c : null);
    }

    protected void PayExchangeables(DateTime cashflowDate, IEnumerable<DynamicGroup> dynGroups,
        IEnumerable<PeriodCashflows> periodCfs, out IList<DynamicClass> payFromAllocator,
        IRateProvider rateProvider = null)
    {
        var payFromAllocatorSet = new HashSet<DynamicClass>();
        var groups = dynGroups.ToList();
        var cfs = periodCfs.ToList();

        bool Paying(DynamicGroup group)
        {
            var periodCf = cfs.SingleOrDefault(p => p.GroupNum == group.GroupNum);
            return periodCf != null && periodCf.BeginBalance >= .01;
        }

        // ONE ordered walk over the deal (#73). An exchange class is settled from the TRANCHES it
        // names, after every tranche it depends on already carries this period's cashflow. A class of
        // one group is settled while that group pays; a shared one (an MX class of two groups'
        // classes) while any group holding one of its components does, once.
        var (exchOrder, ComponentsOf) = ExchangePlan(groups);
        // The classes accreting pass-through steps pay: an exchange class of them is their sum (AccretingAggregate),
        // and once settled, a component of the classes that follow it in this walk.
        var deal = groups.FirstOrDefault()?.Deal;
        var accreting = deal?.AccretingPassThroughs is { Count: > 0 } ? AccretingAggregate.KindsOf(deal) : null;

        foreach (var exchClass in exchOrder)
        {
            var components = ComponentsOf(exchClass);
            var shared = exchClass.DealStructure.GroupNum == "0";
            var paying = shared
                ? components != null && groups.Any(g => Paying(g) && components.Any(c => g.DynamicClasses
                    .Any(dc => dc.DynamicTranches.Contains(c.Tranche))))
                : Paying(exchClass.DynamicGroup);
            if (!paying)
                continue;

            // A Guaranteed Maturity Class the guarantor has redeemed is retired: it is paid none of
            // its components' principal or interest after its redemption, though they go on paying.
            // It still reports the Payment Date, at nothing, as every other retired class does to the
            // deal's last Payment Date.
            var guaranteed = exchClass.Tranche.GuaranteedMaturityDate != null;
            if (guaranteed && GuaranteedMaturity.Reached(exchClass.Tranche, cashflowDate) &&
                exchClass.Balance < 0.005)
            {
                exchClass.Pay(cashflowDate, 0, 0);
                continue;
            }

            if (accreting != null && components is { Count: > 0 } &&
                AccretingAggregate.TryPay(deal!, exchClass, components, cashflowDate, accreting))
                continue;

            if (components == null || components.Count == 0)
            {
                // Nothing resolvable to settle from — hand it to the allocator rather than
                // paying it a fraction of itself.
                payFromAllocatorSet.Add(exchClass);
                continue;
            }

            double usp = 0, sp = 0, wd = 0;
            var stated = exchClass.DealStructure?.NotionalReference;
            var slice = exchClass.DealStructure?.NotionalSlice;
            var weighted = slice == null && IsWeightedCollateralNotional(stated, exchClass.DealStructure?.NotionalWeights);
            var notional = slice != null || IsSubgroupNotional(stated) || weighted
                ? null
                : NotionalReferenceOf(groups, exchClass);
            if (exchClass.DealStructure?.NotionalEndDate is { } end && cashflowDate >= end)
                // Its notional ends, as the notionals exchanged for it do: what is left of it is paid off on
                // that date (PayNotionalClasses).
                sp = Math.Max(exchClass.Balance, 0);
            else if (slice != null)
            {
                // A band of one group's or subgroup's collateral or of classes, as a notional class's on it
                // is (PayNotionalClasses).
                if (SliceNotional(exchClass.DynamicGroup, groups, cfs, exchClass, stated!, slice, cashflowDate) is { } band)
                    (usp, sp, wd) = (band.Unscheduled, band.Scheduled, band.Loss);
            }
            else if (weighted)
                // Classes and collateral together, each at its stated share ("60% of the Group 9 Trust
                // Assets and 10% of Class HA"), as a notional class's on them is (PayNotionalClasses).
                (usp, sp, wd) = WeightedNotional(groups, cfs, exchClass, stated!,
                    exchClass.DealStructure!.NotionalWeights!, cashflowDate);
            else if (IsSubgroupNotional(stated))
            {
                // An interest-only exchange class whose notional the document states on subgroups'
                // collateral ("100% of the Subgroup 6B and 6C Trust Assets"): it falls as their
                // balance does, as a notional class's on them does (PayNotionalClasses).
                if (SubgroupNotional(exchClass.DynamicGroup, cfs, exchClass, stated!.Split(','), cashflowDate) is
                    { } subs)
                    (usp, sp, wd) = (subs.Unscheduled, subs.Scheduled, subs.Loss);
            }
            else if (notional != null)
            {
                // Its notional follows the classes the document states, at its share of their
                // original balance, as a notional class's does (PayNotionalClasses): not the
                // notionals exchanged for it.
                // Or at the share of each it states (notionalWeights), as PayNotionalClasses does.
                var original = notional.Sum(c => c.Tranche.OriginalBalance);
                var share = original > 0.01 ? exchClass.Tranche.OriginalBalance / original : 0;
                var weights = exchClass.DealStructure?.NotionalWeights;
                foreach (var c in notional)
                {
                    var ccf = c.GetCashflow(cashflowDate);
                    if (ccf == null)
                        continue;
                    var w = weights == null ? share : weights[c.Tranche.TrancheName];
                    usp += ccf.UnscheduledPrincipal * w;
                    sp += ccf.ScheduledPrincipal * w;
                    wd += ccf.Writedown * w;
                }
            }
            else
                foreach (var (tran, prop) in components)
                {
                    var ccf = tran.GetCashflow(cashflowDate);
                    if (ccf == null)
                        continue;
                    usp += ccf.UnscheduledPrincipal * prop;
                    sp += ccf.ScheduledPrincipal * prop;
                    wd += ccf.Writedown * prop;
                }

            if (sp + usp > exchClass.Balance)
                exchClass.Pay(cashflowDate, exchClass.Balance, 0);
            else
                exchClass.Pay(cashflowDate, usp, sp);

            exchClass.Writedown(cashflowDate, Math.Min(wd, exchClass.Balance));

            // Its guaranteed maturity: after this Payment Date's principal, the guarantor pays the
            // rest of its balance (a redemption, reported as unscheduled principal as a call's payoff
            // is). Its interest below is this Payment Date's, on its balance before either.
            if (guaranteed && GuaranteedMaturity.Reached(exchClass.Tranche, cashflowDate) &&
                exchClass.Balance > 0)
                exchClass.Pay(cashflowDate, exchClass.Balance, 0);

            PayExchangeInterest(exchClass.DynamicGroup, exchClass, components, cashflowDate, rateProvider);
        }

        foreach (var dynGroup in groups)
        {
            var periodCf = cfs.SingleOrDefault(p => p.GroupNum == dynGroup.GroupNum);
            if (periodCf == null || periodCf.BeginBalance < .01)
                continue;

            // pay exchange off group
            var exchOffGroup = dynGroup.DynamicClasses.Where(dc => dc.DealStructure?.ExchangableTranche == null &&
                                                                   (dc.DealStructure?.PayFromEnum ==
                                                                    PayFromEnum.Group ||
                                                                    dc.DealStructure?.PayFromEnum ==
                                                                    PayFromEnum.ExcessServicing)).ToList();
            foreach (var groupExch in exchOffGroup)
                // classes off a group are typically IO's or excess servicing strips. We just need to factor down the class the same as the group. 
                if (dynGroup.NotionalSettled(groupExch, cashflowDate))
                {
                    // Already at the pool's end balance for this period: nothing left to factor down.
                }
                else if (groupExch.DealStructure.GroupNum != "0")
                {
                    var payDownFactor = periodCf.Balance / periodCf.BeginBalance;
                    var payDownAmt = groupExch.Balance - groupExch.Balance * payDownFactor;
                    groupExch.Pay(cashflowDate, 0, payDownAmt);
                }
                else
                {
                    groupExch.Pay(cashflowDate, 0, periodCf.BeginBalance - periodCf.Balance);
                }
        }

        payFromAllocator = payFromAllocatorSet.ToList();
    }

    protected void PayExchangeableStructures(DateTime cashflowDate, IEnumerable<PeriodCashflows> periodCfs,
        IEnumerable<DynamicGroup> dynGroups, PayRuleExecutor payRuleExecutor, List<TriggerValue> triggerValues)
    {
        // pay exchange structs
        foreach (var dynGroup in dynGroups)
        {
            var exchPayables = dynGroup.ExchPayables.ToList();
            foreach (var exchStruct in exchPayables)
            {
                var dynRemic = dynGroups.Select(c => c.ClassByName(exchStruct.Key)).Where(rem => rem != null).Distinct()
                    .Single();
                var cfRemic = dynRemic.GetCashflow(cashflowDate);
                var periodCf = periodCfs.SingleOrDefault(p => p.GroupNum == dynGroup.GroupNum);

                if (cfRemic.ScheduledPrincipal > 0)
                    exchStruct.Value.PaySp(null, cashflowDate, cfRemic.ScheduledPrincipal,
                        () => ExecutePayRules(dynGroup.Deal, dynGroup, payRuleExecutor, triggerValues, periodCf));

                if (cfRemic.UnscheduledPrincipal > 0)
                    exchStruct.Value.PayUsp(null, cashflowDate, cfRemic.UnscheduledPrincipal,
                        () => ExecutePayRules(dynGroup.Deal, dynGroup, payRuleExecutor, triggerValues, periodCf));
            }
        }
    }

    /// <summary>
    ///     The TRANCHES an exchange class is made of, each with its constant proportion of that
    ///     tranche's original face. Null when a declared component cannot be resolved.
    /// </summary>
    /// <remarks>
    ///     A component names a TRANCHE, not a class group (#73) — the document says so, and
    ///     resolving to a class made the exchange wrong in two directions: a class holding a
    ///     strip summed the funded coupon PLUS the strip carved out of it (class M-2A read
    ///     312,822.64 + 40,906.25, so Class M-2 was handed 707,457.78 where M2A + M2B is
    ///     625,645.28), and a component naming a strip resolved to the strip's CONTAINING class
    ///     and dragged in its principal.
    ///
    ///     A class holds more than one tranche only because a strip's NOTIONAL tracks its
    ///     parent — a different relationship, with no business in exchange resolution. A class
    ///     with several tranches is expressible as several components, so naming tranches is
    ///     strictly more expressive; and "M2B" names both a class and a tranche here, so a name
    ///     alone cannot disambiguate.
    ///
    ///     Proportions are constant fractions of the ORIGINAL face (the original NOTIONAL for an
    ///     interest-only tranche), which is the prospectus's own definition. A class declaring
    ///     components only through `ExchangableTranche` takes 100% of each, which is what the
    ///     absent-share default has always meant.
    /// </remarks>
    /// <summary>
    ///     Every group's tranches by name (case-insensitive), the first of a name in group, class and
    ///     tranche order: a shared exchange class's components are in more than one group.
    /// </summary>
    private static Dictionary<string, DynamicTranche> TranchesByName(IReadOnlyList<DynamicGroup> dynGroups)
    {
        var byName = new Dictionary<string, DynamicTranche>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in dynGroups.SelectMany(g => g.DynamicClasses).SelectMany(dc => dc.DynamicTranches))
            if (t.Tranche.TrancheName != null)
                byName.TryAdd(t.Tranche.TrancheName, t);
        return byName;
    }

    private static List<(DynamicTranche Tranche, double Proportion)>? ExchangeComponentsOf(
        Dictionary<string, DynamicTranche> tranchesByName, DynamicClass exchClass)
    {
        var dynGroup = exchClass.DynamicGroup;

        DynamicTranche? ByName(string name) =>
            name != null && tranchesByName.TryGetValue(name, out var t) ? t : null;

        var declared = dynGroup.Deal.ExchShares?
            .Where(es => string.Equals(es.ClassGroupName, exchClass.Tranche.TrancheName,
                StringComparison.OrdinalIgnoreCase))
            .ToList();

        var outp = new List<(DynamicTranche, double)>();

        if (declared is { Count: > 0 })
        {
            foreach (var es in declared)
            {
                var tran = ByName(es.TrancheName);
                if (tran == null || Math.Abs(tran.Tranche.OriginalBalance) < 0.01)
                    return null;
                outp.Add((tran, es.Quantity / tran.Tranche.OriginalBalance));
            }

            return outp;
        }

        if (string.IsNullOrWhiteSpace(exchClass.DealStructure?.ExchangableTranche))
            return null;

        foreach (var name in exchClass.DealStructure.ExchangableTranche.Split(
                     ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var tran = ByName(name);
            if (tran == null)
                return null;
            outp.Add((tran, 1.0));
        }

        return outp;
    }

    /// <summary>
    ///     The classes an interest-only exchange class's notional follows, when the document states
    ///     them apart from its components (<see cref="IDealStructure.NotionalReference" />), or
    ///     null. A name the deal does not carry is refused, never skipped: skipping it would cut
    ///     the notional by less than the document says.
    /// </summary>
    /// <summary>True when an exchange class's stated notional is on subgroups' collateral.</summary>
    private static bool IsSubgroupNotional(string? stated) =>
        !string.IsNullOrWhiteSpace(stated) && stated.Split(',')
            .All(r => r.Trim().StartsWith(SubgroupNotionalPrefix, StringComparison.Ordinal));

    private static List<DynamicClass>? NotionalReferenceOf(IReadOnlyList<DynamicGroup> dynGroups, DynamicClass exchClass)
    {
        var dynGroup = exchClass.DynamicGroup;
        var stated = exchClass.DealStructure?.NotionalReference;
        if (string.IsNullOrWhiteSpace(stated))
            return null;
        var classes = new List<DynamicClass>();
        foreach (var name in stated.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var dc = dynGroups.Select(g => g.ClassByName(name)).FirstOrDefault(c => c != null);
            if (dc == null)
                throw new DealModelingException(dynGroup.Deal.DealName,
                    $"Exchange class '{exchClass.Tranche.TrancheName}' states a notional that follows " +
                    $"'{name}', which is not a class of this deal.");
            classes.Add(dc);
        }

        return classes;
    }

    /// <summary>
    ///     Exchange classes in settlement order: each comes after the classes its components
    ///     belong to.
    /// </summary>
    /// <remarks>
    ///     An exchange can be OF an exchange — Class M-2I's component is Class M-2, itself
    ///     received for M-2A + M-2B — so declaration order settles some classes from components
    ///     that have not been paid. This was a hand-rolled one-level deferral (a
    ///     `nestedExchClasses` set and a second loop), which handles one hop and no more. The
    ///     dependency is a DAG; sorting it is the general form and costs less code.
    ///
    ///     A cycle is a modelling error, not something to resolve: the classes in it are emitted
    ///     last, so they reach the caller's allocator rather than settling from a half-computed
    ///     component.
    /// </remarks>
    private static List<DynamicClass> OrderExchangeClassesByDependency(
        List<DynamicClass> exchClasses,
        Func<DynamicClass, List<(DynamicTranche Tranche, double Proportion)>?> componentsOf)
    {
        var byTrancheName = new Dictionary<string, DynamicClass>(StringComparer.OrdinalIgnoreCase);
        foreach (var dc in exchClasses)
        foreach (var t in dc.DynamicTranches)
            byTrancheName.TryAdd(t.Tranche.TrancheName, dc);

        var ordered = new List<DynamicClass>();
        var state = new Dictionary<DynamicClass, int>();

        void Visit(DynamicClass dc)
        {
            if (state.ContainsKey(dc))
                return;
            state[dc] = 1;

            var components = componentsOf(dc);
            if (components != null)
                foreach (var (tran, _) in components)
                    if (byTrancheName.TryGetValue(tran.Tranche.TrancheName, out var dep) && dep != dc)
                        Visit(dep);
            // The exchange classes its stated notional follows are settled before it too: an
            // interest-only MX class of several groups' IOs whose notional "reduces proportionately
            // with" those groups' Guaranteed Maturity Classes (Freddie Mac Series 5607's IA), each
            // itself an exchange class of a later group. Settled first in the walk, it would read
            // their cashflows before they carry this period's and leave them out.
            var stated = dc.DealStructure?.NotionalReference;
            if (!string.IsNullOrWhiteSpace(stated))
                foreach (var name in stated.Split(',',
                             StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    if (byTrancheName.TryGetValue(name, out var dep) && dep != dc)
                        Visit(dep);

            state[dc] = 2;
            ordered.Add(dc);
        }

        foreach (var dc in exchClasses)
            Visit(dc);

        foreach (var dc in exchClasses)
            if (!ordered.Contains(dc))
                ordered.Add(dc);

        return ordered;
    }

    private double GetExchangeShare(DynamicGroup dynGroup, DynamicClass exchClass, DynamicClass parentClass,
        double prin)
    {
        if (dynGroup.Deal.ExchShares == null)
            return prin;
        var exchShare = dynGroup.Deal.ExchShares.SingleOrDefault(es =>
            es.ClassGroupName == exchClass.Tranche.TrancheName && es.TrancheName == parentClass.Tranche.TrancheName);
        if (exchShare == null)
            return prin;

        var pctShare = exchShare.Quantity / parentClass.Tranche.OriginalBalance;
        var cashflow = prin * pctShare;
        return cashflow;
    }

    /// <summary>
    ///     An exchangeable (combined / recombinable / MACR) class receives the
    ///     proportional sum of its component tranches' interest — the same
    ///     exchange-share basis used for principal — because a holder of the
    ///     combined class holds slices of each underlying and collects each
    ///     underlying's coupon. Interest is credited to the exchange class's own
    ///     tranche cashflow(s) (balance-weighted across them, even split at zero
    ///     balance) so the output reads it directly.
    /// </summary>
    private void PayExchangeInterest(DynamicGroup dynGroup, DynamicClass exchClass,
        IReadOnlyList<(DynamicTranche Tranche, double Proportion)> components, DateTime cashflowDate,
        IRateProvider rateProvider = null)
    {
        // A class that states its OWN coupon accrues from it, and does not receive its
        // components' interest passed through (#4572).
        //
        // The pass-through below is right for a COMBINATION exchange — Class M-2 IS M-2A plus
        // M-2B, and its holder collects each underlying's coupon. It is wrong for a
        // coupon-STRIPPING exchange, where the received class carries a lower stated coupon and
        // the stripped margin goes to a separate interest-only class. On STACR 2025-DNA1,
        // M-2R/S/T/U state four different coupons (SOFR+0.60/0.75/0.90/1.05) and every one of
        // them was handed the identical pass-through amount — their coupons were never read, so
        // the cashflow reported `Coupon: 0`. Worse, the strip was ADDED where it should be
        // subtracted: M-2AR came out at M-2A + M-2AI when it is M-2A minus M-2AI.
        //
        // Accruing from the stated coupon also restores the invariant the document is built on:
        // received equals surrendered. M-2R + M-2I now sums to M-2A + M-2B, because the
        // published coupons are designed to. The pass-through summed to 1.696x that.

        // A PRINCIPAL-ONLY exchange class (every one of its tranches sent as cashflowType "PO")
        // receives its components' principal and none of their interest: a coupon strip's PO
        // class carries the principal while its interest-only sibling carries the coupon. The
        // stated-coupon split below cannot express that, because a stated 0% coupon is
        // indistinguishable from one never sent (the controller reads a missing FixedCoupon as
        // 0) and so falls back to the full pass-through. Only a class that is PO in every
        // tranche: one mixing PO with paying tranches is not principal-only, and keeps the
        // pass-through rather than a partial split.
        var classTranches = exchClass.DynamicTranches;
        if (classTranches != null && classTranches.Count > 0 &&
            classTranches.All(t => t.Tranche.CashflowTypeEnum == CashflowType.PrincipalOnly))
            return;

        // Interest is credited to the component's DynamicTranche cashflows, not the
        // DynamicClass wrapper (which aggregates principal but not interest), so read
        // it from the tranches before applying the exchange share.
        // What the COMPONENT TRANCHES were actually paid, at their stated proportions (#73).
        var interest = components.Sum(c =>
        {
            var ccf = c.Tranche.GetCashflow(cashflowDate);
            return ccf == null ? 0 : ccf.Interest * c.Proportion;
        });
        if (Math.Abs(interest) < 1e-9)
            return;
        // The part of that interest which is prepayment penalties, at the same proportions: it goes
        // where the interest goes, so the class reports it apart as its components do (and it is
        // left out of the class's accrued interest at settlement, as theirs is).
        var penalty = components.Sum(c =>
        {
            var ccf = c.Tranche.GetCashflow(cashflowDate);
            return ccf == null ? 0 : ccf.PrepaymentPenalty * c.Proportion;
        });

        // A document can state where the penalties go apart from the interest: by balance, so all of them
        // on the part exchanged, or none to a class it leaves out (an interest-only strip). They are then
        // taken out of what the coupons split, and paid whole after it.
        var stated = 0.0;
        if (StatedPenalties(exchClass) is { } basis)
        {
            stated = basis == ExchangePenalties.ByBalance ? penalty : 0;
            interest -= penalty;
            penalty = 0;
        }

        PayExchangeInterest(exchClass, components, cashflowDate, rateProvider, interest, penalty);
        if (stated == 0)
            return;
        var own = exchClass.DynamicTranches;
        var balance = own.Sum(t => t.GetCashflow(cashflowDate).BeginBalance);
        foreach (var dynTran in own)
        {
            var cf = dynTran.GetCashflow(cashflowDate);
            var part = balance > 0.01 ? cf.BeginBalance / balance : 1.0 / own.Count;
            cf.Interest += stated * part;
            cf.PrepaymentPenalty += stated * part;
        }
    }

    /// <summary>The basis an exchange class's document states for its penalties, or null when it states none.</summary>
    private static string? StatedPenalties(DynamicClass exchClass) =>
        exchClass.DynamicGroup.Deal.ExchShares?.FirstOrDefault(es => es.PrepaymentPenalties != null &&
            string.Equals(es.ClassGroupName, exchClass.Tranche.TrancheName, StringComparison.OrdinalIgnoreCase))
            ?.PrepaymentPenalties;

    /// <summary>Pays an exchange class its part of what its components received, penalties included.</summary>
    private static void PayExchangeInterest(DynamicClass exchClass,
        IReadOnlyList<(DynamicTranche Tranche, double Proportion)> components, DateTime cashflowDate,
        IRateProvider? rateProvider, double interest, double penalty)
    {
        if (Math.Abs(interest) < 1e-9)
            return;

        // Split what the components RECEIVED by this class's stated coupon, when it states one.
        if (rateProvider != null &&
            SplitExchangeInterestByStatedCoupon(exchClass, components, cashflowDate, rateProvider,
                interest, penalty))
            return;

        var tranches = exchClass.DynamicTranches;
        if (tranches == null || tranches.Count == 0)
            return;

        var totalBal = tranches.Sum(t => t.GetCashflow(cashflowDate).BeginBalance);
        foreach (var dynTran in tranches)
        {
            var cf = dynTran.GetCashflow(cashflowDate);
            var part = totalBal > 0.01 ? cf.BeginBalance / totalBal : 1.0 / tranches.Count;
            cf.Interest += interest * part;
            cf.PrepaymentPenalty += penalty * part;
        }
    }

    /// <summary>
    ///     Split the interest the components ACTUALLY received across the received class by its
    ///     own stated coupon. Returns false when it states none, leaving the caller's straight
    ///     pass-through in place (#4572).
    /// </summary>
    /// <summary>A coupon computed each period and stated for the class: Floating, or a Formula marked as its own.</summary>
    private static bool Stated(ITranche tranche) =>
        tranche.CouponTypeEnum == CouponType.Floating ||
        (tranche.CouponTypeEnum == CouponType.Formula && tranche.StatedCoupon);

    /// <summary>
    ///     The tranches a coupon computed off other classes is computed on: its own group's, as when the
    ///     class was paid its interest. A class whose Formula names another (<c>WAC('A')</c>), exchanged for
    ///     one that states its coupon, was looked up among the exchange class's own tranches and not found.
    ///     Any other coupon reads none.
    /// </summary>
    private static IEnumerable<DynamicTranche> OnItsGroup(DynamicTranche tranche) =>
        tranche.Tranche.CouponTypeEnum == CouponType.Formula
            ? tranche.DynamicGroup.DynamicClasses.SelectMany(dc => dc.DynamicTranches)
            : tranche.DynamicTranches;

    private static bool SplitExchangeInterestByStatedCoupon(DynamicClass exchClass,
        IReadOnlyList<(DynamicTranche Tranche, double Proportion)> components, DateTime cashflowDate,
        IRateProvider rateProvider, double receivedInterest, double receivedPenalty = 0)
    {
        var tranches = exchClass.DynamicTranches;
        if (tranches == null || tranches.Count == 0)
            return false;

        // ONLY a coupon the document STATES for this class — Fixed, Floating, or a Formula the class
        // marks as its own stated coupon (`statedCoupon`: a floater's printed first-period rate
        // wrapped around its formula). An unmarked `Formula` (`eff_wac`) or a `TrancheWac` coupon is
        // DERIVED from the deal rather than stated against the class, so it carries no independent
        // economics and the straight pass-through is still right.
        // `ExchangeClass_MirrorsSumOfComponents_PrincipalAndInterest` caught the first version of
        // this fix for exactly that.
        foreach (var dynTran in tranches)
            if (!Stated(dynTran.Tranche) && dynTran.Tranche.CouponTypeEnum != CouponType.Fixed)
                return false;

        // A FLOATING coupon (or a stated Formula) at 0% this period is a rate the formula computed, an
        // inverse floater at its floor: the class is paid nothing for it. Only a FIXED 0% stays
        // ambiguous (a missing FixedCoupon is sent as 0), so it keeps the pass-through below, as before. Without this an
        // inverse interest-only class at its 0% floor fell back to the pass-through and was paid all
        // of its components' interest, on top of the sibling class that was paid its own share.
        var coupons = new List<double>(tranches.Count);
        var ownWeight = 0.0;
        var allComputed = true;
        var allZero = true;
        foreach (var dynTran in tranches)
        {
            var coupon = dynTran.Coupon(rateProvider, cashflowDate, OnItsGroup(dynTran));
            var computed = Stated(dynTran.Tranche);
            allComputed &= computed;
            if (double.IsNaN(coupon) || double.IsInfinity(coupon))
                return false;
            if (Math.Abs(coupon) < 1e-9)
            {
                if (!computed)
                    return false;
                coupon = 0.0;
            }
            else
            {
                allZero = false;
            }

            coupons.Add(coupon);
            ownWeight += dynTran.TrancheBalance(dynTran.GetCashflow(cashflowDate)) * coupon;
        }

        // Every tranche of the class floats (or states its Formula) and every one's RATE is 0% this period: it is owed
        // nothing. A zero weight from a zero balance (a class in its retirement period) is not this,
        // and keeps the pass-through below as before.
        if (allComputed && allZero)
        {
            foreach (var dynTran in tranches)
            {
                var cf = dynTran.GetCashflow(cashflowDate);
                cf.Coupon = 0.0;
                cf.EffectiveCoupon = 0.0;
            }

            return true;
        }

        // The components' own coupon-weighted balance. The ratio of the two is the share of the
        // period's interest this class's stated coupon entitles it to.
        // The COMPONENTS' coupon-weighted balance, on the same basis and at the same
        // proportions the received interest was summed at. Both sides must use one basis.
        var parentWeight = 0.0;
        foreach (var c in components)
        {
            var pcf = c.Tranche.GetCashflow(cashflowDate);
            if (pcf == null) continue;
            parentWeight += c.Tranche.TrancheBalance(pcf) *
                            c.Tranche.Coupon(rateProvider, cashflowDate, OnItsGroup(c.Tranche)) * c.Proportion;
        }

        if (Math.Abs(parentWeight) < 1e-9 || ownWeight <= 0)
            return false;

        // CONSERVATION IS INHERITED, NOT RE-DERIVED. `receivedInterest` is what the components
        // were actually paid, so a shortfall is already baked into it and this only decides how
        // it is SHARED — pro-rata by stated coupon. An earlier version accrued the class's own
        // coupon independently instead, which paid an exchangeable MORE than the deal collected
        // (1.85x on an uneven shortfall) because it replaced the pass-through's built-in
        // guarantee with nothing. The two shortfall tests exist to keep that from coming back.
        //
        // Note the year fraction cancels: both weights are balance x coupon over the SAME
        // period, so the accrual calendar never enters. That also removes the 30/34 stub
        // discrepancy an absolute accrual had to work around.
        var share = ownWeight / parentWeight;

        // Distribute WITHIN the class by the same coupon weight the share was computed from.
        // Balance-weighting would be inconsistent, and it matters: a class can hold tranches
        // with different coupons — harmony wires a MACR interest-only strip into its P&I
        // sibling's class (harmony#4586), so class M-2 holds M-2 at SOFR+1.35 and M-2I at
        // 0.75. Splitting that by balance hands each half the interest; splitting by coupon
        // weight gives the P&I class its coupon and the strip its own.
        for (var i = 0; i < tranches.Count; i++)
        {
            var dynTran = tranches[i];
            var cf = dynTran.GetCashflow(cashflowDate);
            var w = dynTran.TrancheBalance(cf) * coupons[i];
            var part = share * (ownWeight > 1e-9 ? w / ownWeight : 1.0 / tranches.Count);
            cf.Interest += receivedInterest * part;
            cf.PrepaymentPenalty += receivedPenalty * part;
            cf.Coupon = coupons[i];
            cf.EffectiveCoupon = coupons[i];
        }

        return true;
    }

    // The deal's pay rules in execution order (a stable sort, ties in the order the deal lists them),
    // sorted once per deal: they are filled when the request is read and never change in a run.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IDeal, IPayRule[]> SortedPayRules = new();

    private static IPayRule[] PayRulesInOrder(IDeal deal) =>
        SortedPayRules.GetValue(deal, d => d.PayRules.OrderBy(pr => pr.RuleExecutionOrder).ToArray());

    public void ExecutePayRules(IDeal deal, DynamicGroup dynGroup, IPayRuleExecutor payRuleExecutor,
        List<TriggerValue> triggerValues, PeriodCashflows adjPeriodCf)
    {
        dynGroup.ResetLockedOutClasses(adjPeriodCf.CashflowDate);
        // A group whose classes are all interest-only (an agency group holding only IO strips) has
        // no funded class: its notionals are not in Balance(), so the paid-off guard below stopped it
        // before its first rule, every period, and the run was refused for want of an INTEREST
        // structure the steps did state. Such a group runs its rules. (ComposableStructure only: it is
        // the engine a unified waterfall's groups run on, and the one that refuses the missing structure.)
        // A class issued with no balance (a REMIC residual, R or RR, that the group's classes are
        // listed with) funds nothing: an IO group holding one is still an IO group, and it stopped
        // the group's rules as the paid-off guard stops a funded group's (GNMA 2024-046, whose
        // group 1 holds IO classes and the residuals R12 and RR).
        var funded = dynGroup.DealClasses?.Any(dc => dc.Tranche.OriginalBalance > 0) == true ||
                     this is not ComposableStructure ||
                     !dynGroup.DynamicClasses.Any(dc => dc.Tranche.CashflowTypeEnum == CashflowType.InterestOnly);
        foreach (var payRule in PayRulesInOrder(deal))
        {
            if (payRule.ClassGroupName.StartsWith("GROUP_"))
            {
                var ruleGroupNum = payRule.ClassGroupName.Replace("GROUP_", "");
                if (ruleGroupNum != "0" && ruleGroupNum != dynGroup.GroupNum)
                    continue;
            }

            // TODO: summing the balance for every rule is expensive. Need to figure out how to avoid it.
            if (funded && dynGroup.Balance() <= 0)
                break;

            var ruleCfAlloc = payRuleExecutor.ExecutePayRule(payRule, triggerValues, dynGroup, adjPeriodCf);
            var totalCf = ruleCfAlloc.PrepayPrin + ruleCfAlloc.RecovPrin + ruleCfAlloc.SchedPrin;

            if (Math.Abs(totalCf) > .01) adjPeriodCf.DebitPrin(totalCf);
        }
    }

    internal void PayAccrualAndAccretionAccrualPhase(DateTime cfDate, DynamicGroup dynGroup,
        DynamicClass accretionClass, DynamicClass accrualClass, double accuralAmt)
    {
        var accAmt = accuralAmt;
        if (accretionClass != null)
        {
            accAmt = Math.Min(accuralAmt, accretionClass.Balance);
            accretionClass.Pay(cfDate, 0, accAmt);
        }

        accrualClass.Pay(cfDate, 0, -accAmt);

        if (accretionClass == null)
        {
            var accPayable = dynGroup.GetAccrualPayable(accrualClass.Tranche.TrancheName);
            if (accPayable != null)
                accPayable.PaySp(null, cfDate, accAmt, () => { });
            else if (dynGroup.AccrualPayable != null)
                dynGroup.AccrualPayable.PaySp(null, cfDate, accAmt, () => { });
            else if (dynGroup.ScheduledPayable != null)
                dynGroup.ScheduledPayable.PaySp(null, cfDate, accAmt, () => { });
            else
                throw new DealModelingException(dynGroup.Deal.DealName,
                    "Unable to distribute accrual to accretion classes. Accruals must be modeled with accretion classes.");
        }
    }

    private void PayExchClass(DynamicGroup dynamicGroup, IEnumerable<DynamicClass> dynamicClasses,
        DynamicClass parentClass, DateTime cashflowDate, double schedPrin, double unschedPrin)
    {
        var dynamicClassesList = dynamicClasses as IList<DynamicClass> ?? dynamicClasses.ToList();
        var exchToPay = dynamicClassesList.Where(dc =>
            dc.IsExchangable() && dc.DealStructure.ExchangableTranche == parentClass.Tranche.TrancheName);

        foreach (var exch in exchToPay)
        {
            var totalPrinToPay = unschedPrin + schedPrin;
            if (totalPrinToPay > exch.Balance)
            {
                var remainPrin = totalPrinToPay - exch.Balance;
                var exchSchedFactor = schedPrin / totalPrinToPay;
                var exchUnschedFactor = unschedPrin / totalPrinToPay;
                PayPseudoClass(exch, cashflowDate, exch.Balance * exchUnschedFactor, exch.Balance * exchSchedFactor);
                exch.Pay(cashflowDate, exch.Balance * exchUnschedFactor, exch.Balance * exchSchedFactor);
                var nextExchClass = dynamicGroup.NextExchangableClass(parentClass);
                PayExchClass(dynamicGroup, nextExchClass, parentClass, cashflowDate, remainPrin * exchSchedFactor,
                    remainPrin * exchUnschedFactor);
            }
            else
            {
                exch.Pay(cashflowDate, unschedPrin, schedPrin);
                PayPseudoClass(exch, cashflowDate, unschedPrin, schedPrin);
            }
        }
    }

    protected void WritedownClass(DynamicGroup dynamicGroup, IEnumerable<DynamicClass> dynamicClasses,
        DateTime cashflowDate, double writedownAmt)
    {
        var dynamicClassesList = dynamicClasses as IList<DynamicClass> ?? dynamicClasses.ToList();
        if (!dynamicClassesList.Any())
        {
            if (writedownAmt > 100)
                // Shouldn't end up in here but minor differences in collat balance vs tranche balance can cause this.
                if (dynamicGroup.BeginningBalance > 0 && writedownAmt / dynamicGroup.BeginningBalance > .00001)
                    throw new ArgumentException(
                        $"Attempting to write down class with {writedownAmt} but there are no classes to pay");
            return;
        }

        var totBal = dynamicClassesList.Where(dc => !dc.IsExchangable()).Sum(dc => dc.Balance);
        var totBeginBal = dynamicClassesList.Where(dc => !dc.IsExchangable()).Sum(dc => dc.BeginBalance(cashflowDate));

        double waterfallFactor = 1;
        if (writedownAmt > totBal)
            waterfallFactor = totBal / writedownAmt;

        foreach (var dynamicClass in dynamicClassesList.Where(dc => !dc.IsExchangable()))
        {
            var pmtFactor = 1.0;
            if (dynamicClass.DealStructure.ExchangableTranche == null)
                pmtFactor = dynamicClass.BeginBalance(cashflowDate) / totBeginBal;

            var adjWritedown = writedownAmt * pmtFactor * waterfallFactor;
            dynamicClass.Writedown(cashflowDate, adjWritedown);
            WritedownPseudoClass(dynamicClass, cashflowDate, adjWritedown);
            WritedownExchClass(dynamicGroup, dynamicClassesList, dynamicClass, cashflowDate, adjWritedown);
        }

        if (waterfallFactor < 1)
            WritedownClass(dynamicGroup, dynamicGroup.SubordinateClass(), cashflowDate,
                writedownAmt * (1 - waterfallFactor));
    }

    private void WritedownExchClass(DynamicGroup dynamicGroup, IEnumerable<DynamicClass> dynamicClasses,
        DynamicClass parentClass, DateTime cashflowDate, double writedownAmt)
    {
        var dynamicClassesList = dynamicClasses as IList<DynamicClass> ?? dynamicClasses.ToList();
        var exchToPay = dynamicClassesList.Where(dc => dc.IsExchangable() &&
                                                       dc.DealStructure.ExchangableTranche ==
                                                       parentClass.Tranche.TrancheName &&
                                                       dc.DealStructure.PayFromEnum != PayFromEnum.Exchange);

        foreach (var exch in exchToPay)
            if (writedownAmt > exch.Balance)
            {
                var remainWritedown = writedownAmt - exch.Balance;
                WritedownPseudoClass(exch, cashflowDate, exch.Balance);
                exch.Writedown(cashflowDate, exch.Balance);

                var nextExchClass = dynamicGroup.SubordinateExchangableClass(parentClass);
                WritedownExchClass(dynamicGroup, nextExchClass, parentClass, cashflowDate, remainWritedown);
            }
            else
            {
                exch.Writedown(cashflowDate, writedownAmt);
                WritedownPseudoClass(exch, cashflowDate, writedownAmt);
            }
    }

    protected void PayPseudoClass(DynamicClass dynClass, DateTime cashflowDate, double unsched, double sched)
    {
        var pseudoClasses = dynClass.DynamicGroup.ApplicablePseudoClasses(dynClass);
        foreach (var pseudoClass in pseudoClasses)
            pseudoClass.Pay(cashflowDate, unsched, sched);
    }

    protected void WritedownPseudoClass(DynamicClass dynClass, DateTime cashflowDate, double writedownAmt)
    {
        var pseudoClasses = dynClass.DynamicGroup.ApplicablePseudoClasses(dynClass);
        foreach (var pseudoClass in pseudoClasses)
            pseudoClass.Writedown(cashflowDate, writedownAmt);
    }

    public virtual double WritedownAmt(IDeal deal, DynamicGroup dynGroup, PeriodCashflows periodCf)
    {
        // Recovery the reinvestment loop spent bought collateral that kept the pool at par — it
        // is not a loss (graam-harmony#5596). Reading RecoveryPrincipal alone, which the loop has
        // already reduced by that spend, wrote reinvesting CLOs down by ~2.7x their real loss.
        // A deal whose losses are realized on liquidation strikes the loss the period the loan is
        // liquidated, its recovery's period (LiquidatedPrincipal). With a recovery lag,
        // DefaultedPrincipal here wrote such a deal's notes down by the gross default and left the
        // lagged recovery nothing to offset: it was paid out after the classes it belonged to.
        var defaulted = deal.LossesRealizedOnLiquidation ? periodCf.LiquidatedPrincipal : periodCf.DefaultedPrincipal;
        var writedownAmt = defaulted
                           - (periodCf.RecoveryPrincipal + periodCf.ReinvestedRecoveryPrincipal);
        var forbWritedown = periodCf.ForbearanceLiquidated - periodCf.ForbearanceRecovery -
                            periodCf.ForbearanceUnscheduled;
        return writedownAmt + forbWritedown;
    }

    /// <summary>
    ///     The period's Modification Loss Amount — the net reduction in collateral interest
    ///     caused by modified Reference Obligations, taken straight off the row the caller posts.
    ///
    ///     Its own channel rather than a term folded into <see cref="WritedownAmt" />, because it
    ///     runs a DIFFERENT ladder: a Modification Loss Priority interleaves interest bites the
    ///     Tranche Write-down Priority has no notion of. The engine cannot derive this amount —
    ///     it is a function of each loan's Original and Current Accrual Rates, which live
    ///     upstream — so it arrives as an input, exactly as defaulted and recovered principal do.
    /// </summary>
    public virtual double ModificationLossAmt(IDeal deal, DynamicGroup dynGroup, PeriodCashflows periodCf)
    {
        return periodCf.ModificationLoss;
    }

    public virtual List<TriggerValue> TestTriggers(IList<ITrigger> triggers, DynamicGroup dynGroup,
        DateTime cashflowDate, PeriodCashflows periodCf)
    {
        if (triggers != null)
            return triggers.Select(trigger => trigger.TestTrigger(dynGroup, cashflowDate, periodCf))
                .Where(triggerValue => triggerValue != null).ToList();
        return new List<TriggerValue>();
    }

    public virtual List<TriggerValue> ExecuteTriggers(DynamicGroup dynGroup, IList<ITrigger> triggers,
        PeriodCashflows adjPeriodCf, IPayRuleExecutor payRuleExecutor)
    {
        var triggerValues = TestTriggers(triggers, dynGroup, adjPeriodCf.CashflowDate, adjPeriodCf);
        if (triggerValues != null && triggerValues.Any())
        {
            foreach (var triggerResult in triggerValues)
                dynGroup.AddTriggerResult(adjPeriodCf.CashflowDate, triggerResult.TriggerName,
                    triggerResult.NumericValue, triggerResult.RequiredValue, triggerResult.TriggerResult);

            foreach (var triggerValue in triggerValues.Where(trigger => trigger != null))
            {
                if (triggerValue.TriggerResultType == TriggerValueType.Executer)
                {
                    if (payRuleExecutor != null)
                        ExecutePayRules(dynGroup.Deal, dynGroup, payRuleExecutor, triggerValues, adjPeriodCf);
                    if (triggerValue.TriggerExecuter.TriggerExecType == TriggerExecutionType.Terminate)
                        ExecuteTermination(dynGroup, adjPeriodCf,
                            redemptionInterest: RedemptionInterestOf(triggerValues));

                    return triggerValues;
                }

                if (triggerValue.TriggerExecuter != null)
                    throw new Exception(
                        $"Trigger Executer {triggerValue.TriggerExecuter.TriggerExecType} is not known");
            }
        }

        return triggerValues;
    }

    /// <summary>
    /// Executes deal termination: writedown remaining losses, then pay off all tranche balances.
    /// </summary>
    protected void ExecuteTermination(DynamicGroup dynGroup, PeriodCashflows adjPeriodCf,
        bool applyWritedown = true, RedemptionInterest redemptionInterest = RedemptionInterest.None)
    {
        // At termination, writedown remaining losses then pay off all balances.
        // Unabsorbed writedowns are expected at termination (subordinates may already be zero).
        //
        // `applyWritedown: false` when the caller has ALREADY allocated this period's write-down
        // (graam-harmony#4879). `WritedownAmt` is a function of the PERIOD, not of what is left
        // to absorb, so calling it here after a waterfall pass that already consumed it applies
        // the same loss twice — and the second pass is capped at the surviving balance, so it
        // eats exactly the amount the payoff below was going to redeem. A class that should be
        // paid its remaining balance at the call is written to zero instead.
        //
        // Measured on STACR 2025-DNA1 (M2A, CER 2.5%, 5% CPR, to call): the WRITEDOWN step
        // allocated 5,974,359 leaving 806,563, then this re-applied the period's write-down
        // capped at that 806,563 and the payoff found nothing. Published yield -37.92, modelled
        // -41.33. WAL is unaffected either way — a write-down and a redemption retire the
        // balance on the same date — so this only ever showed on yield.
        var writedown = applyWritedown ? WritedownAmt(dynGroup.Deal, dynGroup, adjPeriodCf) : 0;
        if (writedown > 0)
        {
            var subClasses = dynGroup.SubordinateClass().Where(dc => dc.Balance > 0).ToList();
            if (subClasses.Any())
            {
                var absorbable = subClasses.Sum(dc => dc.Balance);
                WritedownClass(dynGroup, subClasses, adjPeriodCf.CashflowDate, Math.Min(writedown, absorbable));
            }
        }

        PayTerminationInterestShortfall(dynGroup, adjPeriodCf);
        if (redemptionInterest == RedemptionInterest.ToPaymentDate)
            PayRedemptionMonthInterest(dynGroup, adjPeriodCf.CashflowDate);

        foreach (var dynClass in dynGroup.DynamicClasses)
            if (dynClass.DealStructure == null ||
                dynClass.DealStructure.PayFromEnum != PayFromEnum.Exchange)
                dynClass.Pay(adjPeriodCf.CashflowDate, dynClass.Balance, 0);
    }

    /// <summary>
    ///     Pays each class's accumulated interest shortfall out of the termination proceeds,
    ///     before the balances are retired.
    ///
    ///     A redemption price is par PLUS accrued and unpaid interest. Retiring balances alone
    ///     dropped whatever a class was owed and never paid, so a class carrying a shortfall at
    ///     the call forfeited it and its to-call yield understated what the redemption pays. On a
    ///     CLO called two years in at 2% CDR / 20% CPR / 30% severity, the three most junior
    ///     rated classes forfeited roughly 1.8M, 0.6M and 3.0M.
    ///
    ///     The proceeds are the collateral balance outstanding at the end of the terminating
    ///     period — the pool sold at par. They are applied in seniority order
    ///     (<c>SubordinationOrder</c> ascending), and within each level a class's unpaid interest
    ///     comes before its principal: level by level, the shortfall is paid first and then the
    ///     level's balance is charged against what remains. Classes sharing a level are paid pro
    ///     rata to what each is owed.
    ///
    ///     When the proceeds run out, the shortfall of every class they do not reach stays unpaid
    ///     on <c>AccumInterestShortfall</c> in the terminating row — a real loss to that class,
    ///     left visible rather than zeroed. Balance retirement is deliberately NOT gated on the
    ///     proceeds: termination has always retired every balance and deals whose liabilities are
    ///     not funded by the collateral balance depend on that, so a class's principal still
    ///     reduces the proceeds available below it but is paid regardless.
    ///
    ///     Exchangeable views are skipped (they mirror their components), as are pool-notional
    ///     strips' balances (a notional is not principal the proceeds must fund).
    /// </summary>
    /// <summary>
    ///     The call's terms for the redemption-month interest, from the termination trigger that fired
    ///     this period. Two call legs firing together (a dated call and a clean-up on the same Payment
    ///     Date) state the same Redemption Price; if they ever disagree, the one that pays more is the
    ///     price the notes are owed, so <c>ToPaymentDate</c> wins.
    /// </summary>
    protected static RedemptionInterest RedemptionInterestOf(IEnumerable<TriggerValue> triggerValues)
    {
        return triggerValues
            .Where(tv => tv?.TriggerResultType == TriggerValueType.Executer)
            .Select(tv => tv.TriggerExecuter)
            .OfType<TerminationTriggerExecuter>()
            .Any(ex => ex.RedemptionInterest == RedemptionInterest.ToPaymentDate)
            ? RedemptionInterest.ToPaymentDate
            : RedemptionInterest.None;
    }

    /// <summary>
    ///     Pays each note retired by the call the interest for the month of redemption
    ///     (<see cref="RedemptionInterest.ToPaymentDate" />), before the balances are retired.
    ///
    ///     A delay note's accrual period ends before its Payment Date — a calendar month paid on the
    ///     25th of the next — so on the Payment Date it is retired the note has already run the days
    ///     from the end of that period to the Payment Date. That stretch is <c>PayDelay</c> days back
    ///     from the Payment Date, counted on the note's own day counter: 24/360 for a 30/360 note
    ///     paid on the 25th. A note with no delay accrues to its Payment Date and has nothing to add.
    ///
    ///     Rate: the coupon the Payment Date already used (a capped class's capped rate), the "Note
    ///     Rate applicable to the Accrual Period otherwise in effect for such Payment Date". Balance:
    ///     what is being redeemed — after this Payment Date's regular principal, before the payoff
    ///     below; a notional strip on its notional. Strips with no stated coupon (excess interest,
    ///     residual) and exchangeable views (they mirror their components) get nothing.
    ///
    ///     Paid regardless of the pool's proceeds, like the balance retirement after it: the
    ///     Redemption Price is paid by whoever exercises the call.
    /// </summary>
    protected static void PayRedemptionMonthInterest(DynamicGroup dynGroup, DateTime cfDate)
    {
        foreach (var dynClass in dynGroup.DynamicClasses)
        {
            if (dynClass.Tranche.IsPseudo || dynClass.DealStructure == null ||
                dynClass.DealStructure.PayFromEnum == PayFromEnum.Exchange || dynClass.IsExchangable())
                continue;

            foreach (var dynTran in dynClass.DynamicTranches)
            {
                var type = dynTran.Tranche.CouponTypeEnum;
                if (type == CouponType.ExcessInterest || type == CouponType.Residual || type == CouponType.None)
                    continue;
                var frac = dynTran.RedemptionMonthYearFraction(cfDate);
                var balance = dynTran.Balance;
                if (frac <= 0 || balance <= 0.005)
                    continue;

                var cf = dynTran.GetCashflow(cfDate);
                var amount = balance * cf.Coupon * .01 * frac;
                if (!(amount > 0) || double.IsInfinity(amount))
                    continue;
                cf.Interest += amount;
                cf.RedemptionInterest += amount;
            }
        }
    }

    protected void PayTerminationInterestShortfall(DynamicGroup dynGroup, PeriodCashflows adjPeriodCf)
    {
        var cfDate = adjPeriodCf.CashflowDate;
        var proceeds = Math.Max(0, adjPeriodCf.Balance);

        var levels = dynGroup.DynamicClasses
            .Where(dc => !dc.Tranche.IsPseudo &&
                         dc.DealStructure != null &&
                         dc.DealStructure.PayFromEnum != PayFromEnum.Exchange &&
                         !dc.IsExchangable())
            .GroupBy(dc => dc.DealStructure.SubordinationOrder)
            .OrderBy(level => level.Key);

        foreach (var level in levels)
        {
            var classes = level.ToList();
            var owed = classes.ToDictionary(dc => dc,
                dc => dc.DynamicTranches.Sum(dt => Math.Max(0, dt.GetCashflow(cfDate).AccumInterestShortfall)));
            var totalOwed = owed.Values.Sum();

            if (totalOwed > 0 && proceeds > 0)
            {
                var available = Math.Min(totalOwed, proceeds);
                // Charge what was actually paid, not what was offered: PayInterestShortfall
                // skips a sub-cent share.
                proceeds -= classes.Where(dc => owed[dc] > 0)
                    .Sum(dc => dc.PayInterestShortfall(cfDate, available * owed[dc] / totalOwed));
            }

            proceeds -= classes
                .Where(dc => dc.RecievesPrincipal() && !dc.IsNotionalBalance)
                .Sum(dc => Math.Max(0, dc.Balance));
        }
    }

    protected virtual PeriodCashflows AdjustPeriodCashflows(DynamicGroup dynGroup, PeriodCashflows periodCf)
    {
        return periodCf.Clone();
    }

    protected virtual CashflowAllocs BeginPeriod(IDeal deal, DynamicGroup dynGroup, PeriodCashflows periodCf)
    {
        var writedownAmt = WritedownAmt(deal, dynGroup, periodCf);
        var cfAlloc = new CashflowAllocs(periodCf.ScheduledPrincipal + periodCf.ForbearanceRecovery,
            periodCf.UnscheduledPrincipal + periodCf.ForbearanceUnscheduled, periodCf.RecoveryPrincipal, writedownAmt, periodCf.NetInterest);
        return cfAlloc;
    }

    public void PayExpenses(IFormulaExecutor formulaExecutor, DynamicGroup dynGroup, IRateProvider rateProvider,
        DateTime cfDate, List<TriggerValue> triggerValues, PeriodCashflows periodCf)
    {
        var netInterest = periodCf.NetInterest;
        // pay expenses
        var expenses = dynGroup.ExpenseClasses.SelectMany(dc => dc.DynamicTranches).OrderBy(e => e.Tranche.TrancheName)
            .Sum(ec =>
            {
                var functionName = RulesBuilder.GetTrancheCpnFormulaName(ec.Tranche);
                formulaExecutor.Reset(null, triggerValues, dynGroup, periodCf, Enumerable.Repeat(ec, 1));
                var expense = formulaExecutor.EvaluateDouble(functionName);
                if (expense > netInterest)
                {
                    var shortfall = netInterest - expense;
                    expense = netInterest;
                    ec.PayExpense(cfDate, netInterest, shortfall);
                    netInterest = 0;
                }
                else
                {
                    ec.PayExpense(cfDate, expense, 0);
                    netInterest -= expense;
                }

                return expense;
            });

        // compute wac
        // `+ periodCf.UnAdvancedInterest` was here, and it was the exact algebraic
        // inverse of the delinquency docking the amortizer used to apply: interest
        // arrived short by `interest * dq * (1 - adv)` and this added it straight
        // back, reconstructing the contractual net WAC. With the docking gone
        // (graam-harmony #4481 §1.1) the add-back is uncompensated and inflates
        // eff_wac by `1 + dq * (1 - adv)` — +113bp at dq=20/adv=0, which un-caps
        // every `MIN(fixed, eff_wac)` tranche whose fixed rate sits in that band.
        // This is a CASH path, not disclosure: eff_wac is the net-WAC cap exposed
        // to the rules engine (RulesHost.cs:101).
        var wac = 1200 * (periodCf.Interest - periodCf.ServiceFee - expenses) /
                  periodCf.BeginBalance;
        periodCf.Expenses = expenses;
        periodCf.EffectiveWac = wac;
    }

    public void PayAccrualStructures(DynamicGroup dynGroup, IRateProvider rateProvider, PeriodCashflows adjPeriodCf,
        List<TriggerValue> triggerValues, IList<DynamicClass> accrualClasses)
    {
        var allTrans = dynGroup.DynamicClasses.SelectMany(dt => dt.DynamicTranches).ToList();
        foreach (var accrualClass in accrualClasses.Where(acc => acc.DealStructure.PayFromEnum == PayFromEnum.Accrual))
        {
            var accretionDirectedClass = accrualClass.DynAcrretionClass;
            var accrualTranche =
                accrualClass.DynamicTranches.Single(dc => dc.Tranche.TrancheName == accrualClass.Tranche.TrancheName);
            accrualTranche.FormulaExecutor.Reset(new RulesResults(), triggerValues, dynGroup, adjPeriodCf, null);
            var accrualAmt = accrualTranche.Interest(accrualTranche.GetCashflow(adjPeriodCf.CashflowDate), rateProvider,
                allTrans);
            PayAccrualAndAccretionAccrualPhase(adjPeriodCf.CashflowDate, dynGroup, accretionDirectedClass, accrualClass,
                accrualAmt);
        }
    }

    public void PayInterestShortfallSupport(DynamicDeal dynDeal, DateTime cfDate)
    {
        var crossedTrancheCheck = new HashSet<DynamicClass>();

        foreach (var dynGroup in dynDeal.DynamicGroups)
        {
            var supoortsShortfallClasses = dynGroup.DynamicClasses.Where(dc => dc.ShortfallInterestSupport.Any());
            foreach (var dynClassSupports in supoortsShortfallClasses)
            foreach (var supportsShortfallClass in dynClassSupports.ShortfallInterestSupport)
            {
                var dynClassSupported = dynGroup.ClassByName(supportsShortfallClass);
                if (!crossedTrancheCheck.Add(dynClassSupported))
                    continue;

                if (dynClassSupported.DynamicTranches.Sum(c => c.GetCashflow(cfDate).AccumInterestShortfall) > 0)
                {
                    var supportsCf = dynClassSupports.GetCashflow(cfDate);
                    var supportAvailable = supportsCf.TotalPrincipal();
                    if (supportAvailable > 0)
                    {
                        var paid = 0.0;
                        var totalShortfall =
                            dynClassSupported.DynamicTranches.Sum(t => t.GetCashflow(cfDate).AccumInterestShortfall);
                        foreach (var dynTran in dynClassSupported.DynamicTranches)
                        {
                            var supportedTranCf = dynTran.GetCashflow(cfDate);
                            var factor = supportedTranCf.AccumInterestShortfall / totalShortfall;
                            var paybackAmt = Math.Min(supportAvailable * factor,
                                supportedTranCf.AccumInterestShortfall);
                            dynTran.PaybackInterestShortfall(supportedTranCf, paybackAmt);
                            paid += paybackAmt;
                        }

                        var totalPrin = supportsCf.ScheduledPrincipal + supportsCf.UnscheduledPrincipal;
                        var usp = supportsCf.UnscheduledPrincipal / totalPrin;
                        var sp = supportsCf.ScheduledPrincipal / totalPrin;

                        dynClassSupports.Pay(cfDate, -paid * usp, -paid * sp);
                        dynClassSupports.Writedown(cfDate, paid);
                    }
                }
            }
        }
    }

    public void CheckReserveFunds(DynamicGroup dynGroup, PeriodCashflows periodCf, ITrancheAllocator tranAllocator,
        IRateProvider rateProvider, List<TriggerValue> triggerValues, IPayRuleExecutor payRuleExecutor)
    {
        var fundsAccount = dynGroup.FundsAccount;
        if (fundsAccount == null)
            return;
        fundsAccount.NewPeriod();

        var interestAlloc = tranAllocator.GetInterestCollateralTranches(Enumerable.Repeat(dynGroup, 1).ToList(),
            rateProvider, periodCf.CashflowDate, Enumerable.Repeat(periodCf, 1).ToList());
        var excessInterest = interestAlloc.SingleOrDefault(res =>
            res.DynamicTranche.Tranche.TrancheName == fundsAccount.Tranche.TrancheName);
        if (excessInterest == null)
            return;
        fundsAccount.Deposit(excessInterest.Interest);

        var writedowns = dynGroup.DealClasses.Where(dc => dc.CumWritedown > 0)
            .OrderBy(dc => dc.DealStructure.SubordinationOrder).ToList();
        if (!writedowns.Any())
            return;

        foreach (var wd in writedowns)
        {
            var amtWithdrawn = fundsAccount.Debit(wd.CumWritedown);
            wd.Writeup(periodCf.CashflowDate, amtWithdrawn);
            dynGroup.ReservePayable.PayUsp(null, periodCf.CashflowDate, amtWithdrawn,
                () => ExecutePayRules(dynGroup.Deal, dynGroup, payRuleExecutor, triggerValues, periodCf));
        }
    }
}
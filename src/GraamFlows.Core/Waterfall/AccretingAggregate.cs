using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Objects.Util;
using GraamFlows.Util;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.Waterfall;

/// <summary>
///     An exchange class whose components are classes paid by an ACCRETING_PASS_THROUGH step (graam-flows#208), in
///     one group or across groups and subgroups: a Ginnie Mae HECM REMIC's MX classes and its Component classes.
///     The offering documents define each as the sum of its components ("the sum of the Interest Accrual Amounts
///     for the related REMIC Class or Classes", "the sum of the Deferred Interest Amounts …"), and a class's
///     factor assumes "the maximum possible amount of each Class is outstanding at all times": the class is
///     reported beside its components, never exchanged for them.
///     <para>Each Distribution Date, once its components are paid:</para>
///     <list type="bullet">
///         <item>A sum of principal-bearing classes: its principal, its accretion and its interest are theirs
///             summed, so its balance rises with their accretion and falls with their principal.</item>
///         <item>A sum of interest-only classes: its notional (which grows with the collateral), its Interest
///             Accrual Amount, its Deferred Interest Amount, the interest it is paid and the Deferred Interest
///             it is paid back are theirs summed.</item>
///         <item>A sum of both: a principal-bearing class whose balance is the principal-bearing classes' and the
///             interest-only classes' Deferred Interest Amounts ("The Class Principal Balance of Class MA will
///             increase or decrease, as applicable, with 100% of the sum of (a) the Class JA Principal Balance and
///             (b) the Class JI Deferred Interest Amount"). It accretes what neither is paid of its Interest Accrual
///             Amount, and the Deferred Interest paid back is its principal.</item>
///         <item>Its rate is the aggregate's: what its components accrued over what they held.</item>
///     </list>
///     A class can take a stated share of a component, from nothing to all of it ("50% of the Class DI Deferred
///     Interest Amount"): that share of every one of the component's amounts, its balance and Deferred Interest
///     Amount with them. The share is of the original balance and does not change, since nothing is exchanged.
///     <para>A principal-bearing sum can also take a principal-bearing class no accreting step pays (graam-flows#279):
///     a re-REMIC exchanges an accrual class backed by another trust's accrual class together with an accrual class of
///     its own pools. Its interest and principal are added as the others' are; an ordinary accrual class books its
///     accretion as principal below zero against its full interest, so it needs nothing apart.</para>
///     Anything else is refused by name: more of a component than there is, an interest-only class no accreting step
///     pays, or an ordinary class beside an accreting pass-through's interest-only class.
/// </summary>
public static class AccretingAggregate
{
    /// <summary>A component's kind: a principal-bearing class, or an interest-only one.</summary>
    public enum Kind
    {
        PrincipalBearing,
        InterestOnly,
    }

    /// <summary>What the class holds of a component this period: its share of each of the component's amounts.</summary>
    private readonly record struct Held(double BeginBalance, double Interest, double CapitalizedInterest,
        double UnscheduledPrincipal, double ScheduledPrincipal, double InterestShortfall,
        double InterestShortfallPayback, double AccumInterestShortfall)
    {
        public static Held Of(TrancheCashflow cf, double share) => new(cf.BeginBalance * share, cf.Interest * share,
            cf.CapitalizedInterest * share, cf.UnscheduledPrincipal * share, cf.ScheduledPrincipal * share,
            cf.InterestShortfall * share, cf.InterestShortfallPayback * share, cf.AccumInterestShortfall * share);
    }

    /// <summary>The classes the deal's accreting pass-through steps pay, by name.</summary>
    public static Dictionary<string, Kind> KindsOf(IDeal deal)
    {
        var kinds = new Dictionary<string, Kind>(StringComparer.OrdinalIgnoreCase);
        foreach (var cfg in deal.AccretingPassThroughs ?? Array.Empty<AccretingPassThroughConfig>())
        {
            foreach (var name in cfg.PrincipalClasses.Concat(cfg.SubordinateClasses))
                kinds[name] = Kind.PrincipalBearing;
            if (cfg.IoClass != null)
                kinds[cfg.IoClass] = Kind.InterestOnly;
        }

        return kinds;
    }

    /// <summary>
    ///     Pay <paramref name="exchClass" /> as the sum of its components when they are accreting classes (or
    ///     aggregates of them, settled earlier this period and recorded in <paramref name="kinds" />). Returns
    ///     false when none of them is, leaving the class to the exchange rules.
    /// </summary>
    public static bool TryPay(IDeal deal, DynamicClass exchClass,
        IReadOnlyList<(DynamicTranche Tranche, double Proportion)> components, DateTime date,
        Dictionary<string, Kind> kinds)
    {
        var name = exchClass.Tranche.TrancheName;
        var kindsOf = components.Select(c => kinds.TryGetValue(c.Tranche.Tranche.TrancheName, out var k) ? k : (Kind?)null)
            .ToList();
        if (kindsOf.All(k => k == null))
            return false;

        var others = components.Where((_, i) => kindsOf[i] == null).Select(c => c.Tranche.Tranche).ToList();
        if (others.Count > 0 && (kindsOf.Any(k => k == Kind.InterestOnly) ||
                                 others.Any(t => t.CashflowTypeEnum == CashflowType.InterestOnly)))
            throw new DealModelingException(deal.DealName,
                $"Class {name} is made of classes an accreting pass-through pays and of " +
                $"{string.Join(", ", others.Select(t => t.TrancheName))}, which none pays: such a sum is modelled only " +
                "of principal-bearing classes.");
        var over = components.Where(c => !(c.Proportion > 0 && c.Proportion <= 1 + 1e-9)).ToList();
        if (over.Count > 0)
            throw new DealModelingException(deal.DealName,
                $"Class {name} takes {string.Join(", ", over.Select(p => $"{p.Proportion * 100:0.####}% of {p.Tranche.Tranche.TrancheName}"))}: " +
                "a class over accreting classes takes a share of each, up to the whole of it.");
        var tranches = exchClass.DynamicTranches;
        if (tranches == null || tranches.Count == 0)
            return true;
        var kind = kindsOf.All(k => k == Kind.InterestOnly) ? Kind.InterestOnly : Kind.PrincipalBearing;
        var cfs = components.Select(c => Held.Of(c.Tranche.GetCashflow(date), c.Proportion)).ToList();
        // In a principal-bearing sum, what an interest-only class holds is its Deferred Interest Amount.
        var deferred = cfs.Select((_, i) => kind == Kind.PrincipalBearing && kindsOf[i] == Kind.InterestOnly).ToList();
        var open = cfs.Select((cf, i) => deferred[i]
            ? cf.AccumInterestShortfall - cf.InterestShortfall + cf.InterestShortfallPayback
            : cf.BeginBalance).Sum();
        var close = components.Select((c, i) => deferred[i] ? cfs[i].AccumInterestShortfall : c.Tranche.Balance * c.Proportion).Sum();
        var tolerance = Math.Max(0.01, 1e-6 * components.Sum(c => c.Tranche.Tranche.OriginalBalance * c.Proportion));
        Check(deal, name, date, "opens", exchClass.Balance, open, tolerance);

        if (kind == Kind.PrincipalBearing)
            PayPrincipalBearing(exchClass, tranches, cfs.Where((_, i) => !deferred[i]).ToList(),
                cfs.Where((_, i) => deferred[i]).ToList(), open, date);
        else
            PayInterestOnly(exchClass, tranches, cfs, close, date);

        Check(deal, name, date, "closes", exchClass.Balance, close, tolerance);
        kinds[name] = kind;
        return true;
    }

    private static void PayPrincipalBearing(DynamicClass exchClass, IList<DynamicTranche> tranches,
        IReadOnlyList<Held> cfs, IReadOnlyList<Held> interestOnly, double open, DateTime date)
    {
        // An interest-only component: what it was not paid accretes, and its Deferred Interest paid back is principal.
        var paidBack = interestOnly.Sum(cf => cf.InterestShortfallPayback);
        var accreted = cfs.Sum(cf => cf.CapitalizedInterest) + interestOnly.Sum(cf => cf.InterestShortfall);
        var interest = cfs.Sum(cf => cf.Interest) + interestOnly.Sum(cf => cf.Interest) - paidBack;
        var shares = Shares(tranches);
        for (var i = 0; i < tranches.Count; i++)
        {
            var cf = tranches[i].GetCashflow(date);
            cf.Interest += interest * shares[i];
            cf.CapitalizedInterest += accreted * shares[i];
            cf.Coupon = open > 0 ? (interest + accreted) / open * 1200 : 0;
            if (accreted > 0)
                tranches[i].AddToBalance(date, accreted * shares[i]);
        }

        if (accreted > 0)
        {
            exchClass.GetCashflow(date).CapitalizedInterest += accreted;
            exchClass.AddToBalance(date, accreted);
        }

        exchClass.Pay(date, cfs.Sum(cf => cf.UnscheduledPrincipal) + paidBack, cfs.Sum(cf => cf.ScheduledPrincipal));
    }

    private static void PayInterestOnly(DynamicClass exchClass, IList<DynamicTranche> tranches,
        IReadOnlyList<Held> cfs, double notionalClose, DateTime date)
    {
        var open = cfs.Sum(cf => cf.BeginBalance);
        var interest = cfs.Sum(cf => cf.Interest);
        var unpaid = cfs.Sum(cf => cf.InterestShortfall);
        var paidBack = cfs.Sum(cf => cf.InterestShortfallPayback);
        var deferred = cfs.Sum(cf => cf.AccumInterestShortfall);
        // Its Interest Accrual Amount: what was paid on it, and what was not and was added to the DIA.
        var accrual = interest - paidBack + unpaid;

        var classCf = exchClass.GetCashflow(date);
        Book(classCf, 1.0);
        exchClass.AddToBalance(date, notionalClose - exchClass.Balance);
        var shares = Shares(tranches);
        for (var i = 0; i < tranches.Count; i++)
        {
            Book(tranches[i].GetCashflow(date), shares[i]);
            tranches[i].AddToBalance(date, notionalClose * shares[i] - tranches[i].Balance);
        }

        void Book(TrancheCashflow cf, double part)
        {
            cf.Coupon = open > 0 ? accrual / open * 1200 : 0;
            cf.Interest += interest * part;
            cf.InterestShortfall = unpaid * part;
            cf.InterestShortfallPayback += paidBack * part;
            cf.AccumInterestShortfall = deferred * part;
        }
    }

    /// <summary>Each of the class's tranches' share: by original balance, evenly when it has none.</summary>
    private static double[] Shares(IList<DynamicTranche> tranches)
    {
        var total = tranches.Sum(t => t.Tranche.OriginalBalance);
        return tranches.Select(t => total > 0 ? t.Tranche.OriginalBalance / total : 1.0 / tranches.Count).ToArray();
    }

    private static void Check(IDeal deal, string name, DateTime date, string when, double aggregate, double sum,
        double tolerance)
    {
        if (Math.Abs(aggregate - sum) > tolerance)
            throw new DealModelingException(deal.DealName,
                $"Class {name} {when} {date:MM/dd/yyyy} at {aggregate:N2}, not the {sum:N2} its components hold: a class " +
                "over accreting classes is their sum, and its original balance must be theirs.");
    }
}

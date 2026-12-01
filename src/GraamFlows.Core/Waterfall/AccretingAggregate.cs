using GraamFlows.Objects.DataObjects;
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
///         <item>Its rate is the aggregate's: what its components accrued over what they held.</item>
///     </list>
///     Anything else is refused by name: a share of a component (a strip or a recombination), a component no
///     accreting step pays, or a sum mixing principal-bearing and interest-only classes.
/// </summary>
public static class AccretingAggregate
{
    /// <summary>A component's kind: a principal-bearing class, or an interest-only one.</summary>
    public enum Kind
    {
        PrincipalBearing,
        InterestOnly,
    }

    /// <summary>The classes the deal's accreting pass-through steps pay, by name.</summary>
    public static Dictionary<string, Kind> KindsOf(IDeal deal)
    {
        var kinds = new Dictionary<string, Kind>(StringComparer.OrdinalIgnoreCase);
        foreach (var cfg in deal.AccretingPassThroughs ?? Array.Empty<AccretingPassThroughConfig>())
        {
            foreach (var name in cfg.PrincipalClasses)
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

        var others = components.Where((_, i) => kindsOf[i] == null).Select(c => c.Tranche.Tranche.TrancheName).ToList();
        if (others.Count > 0)
            throw new DealModelingException(deal.DealName,
                $"Class {name} is made of classes an accreting pass-through pays and of {string.Join(", ", others)}, " +
                "which none pays: only a sum of accreting classes is modelled.");
        var parts = components.Where(c => Math.Abs(c.Proportion - 1) > 1e-9).ToList();
        if (parts.Count > 0)
            throw new DealModelingException(deal.DealName,
                $"Class {name} takes {string.Join(", ", parts.Select(p => $"{p.Proportion * 100:0.####}% of {p.Tranche.Tranche.TrancheName}"))}: " +
                "a class over accreting classes is modelled only as the sum of whole classes.");
        if (kindsOf.Distinct().Count() > 1)
            throw new DealModelingException(deal.DealName,
                $"Class {name} sums principal-bearing and interest-only accreting classes " +
                $"({string.Join(", ", components.Select(c => c.Tranche.Tranche.TrancheName))}): it is not modelled.");

        var tranches = exchClass.DynamicTranches;
        if (tranches == null || tranches.Count == 0)
            return true;
        var kind = kindsOf[0]!.Value;
        var cfs = components.Select(c => c.Tranche.GetCashflow(date)).ToList();
        var open = cfs.Sum(cf => cf.BeginBalance);
        var tolerance = Math.Max(0.01, 1e-6 * components.Sum(c => c.Tranche.Tranche.OriginalBalance));
        Check(deal, name, date, "opens", exchClass.Balance, open, tolerance);

        if (kind == Kind.PrincipalBearing)
            PayPrincipalBearing(exchClass, tranches, cfs, date);
        else
            PayInterestOnly(exchClass, tranches, cfs, components.Sum(c => c.Tranche.Balance), date);

        Check(deal, name, date, "closes", exchClass.Balance, components.Sum(c => c.Tranche.Balance), tolerance);
        kinds[name] = kind;
        return true;
    }

    private static void PayPrincipalBearing(DynamicClass exchClass, IList<DynamicTranche> tranches,
        IReadOnlyList<TrancheCashflow> cfs, DateTime date)
    {
        var accreted = cfs.Sum(cf => cf.CapitalizedInterest);
        var interest = cfs.Sum(cf => cf.Interest);
        var open = cfs.Sum(cf => cf.BeginBalance);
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

        exchClass.Pay(date, cfs.Sum(cf => cf.UnscheduledPrincipal), cfs.Sum(cf => cf.ScheduledPrincipal));
    }

    private static void PayInterestOnly(DynamicClass exchClass, IList<DynamicTranche> tranches,
        IReadOnlyList<TrancheCashflow> cfs, double notionalClose, DateTime date)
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

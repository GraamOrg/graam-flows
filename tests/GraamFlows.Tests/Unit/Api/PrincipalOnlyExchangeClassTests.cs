using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A coupon-strip exchange family: REMIC class A (6%) may be exchanged for a principal-only
///     class AO (0%, cashflowType "PO") and an interest-only class AI (6% on a notional of A), or
///     for AL, the same principal at a lower stated coupon. AO must receive A's principal and none of
///     A's interest; AI the interest. Before, AO's stated 0% read as no coupon at all (the
///     controller sends a missing FixedCoupon as 0), so it fell back to the full pass-through and
///     was paid A's 6% on top of its principal.
/// </summary>
public class PrincipalOnlyExchangeClassTests
{
    private static readonly DateTime FirstPayDate = new(2026, 4, 20);
    private const double ABalance = 60_000_000, BBalance = 40_000_000, Pool = ABalance + BBalance;

    private static TrancheDto Note(string name, double balance, double coupon, int order) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = coupon, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day
    };

    private static TrancheDto Mx(string name, string cashflowType, double coupon, int order,
        string? notional = null, string? classReference = null) => new()
    {
        TrancheName = name, ClassReference = classReference ?? name, OriginalBalance = ABalance,
        TrancheType = "Exchanged", CashflowType = cashflowType, CouponType = "Fixed", FixedCoupon = coupon,
        NotionalReference = notional, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day
    };

    private static ExchangeShareDto OfA(string exchangeTranche) => new()
    {
        ExchangeTranche = exchangeTranche,
        Shares = new List<ExShareDto> { new() { TrancheName = "A", ShareAmount = ABalance } }
    };

    /// <summary>One exchange class MX1 of two tranches (MX2 references it), on all of A.</summary>
    private static (TrancheDto, ExchangeShareDto)[] Family(TrancheDto first, TrancheDto second) =>
        new[] { (first, OfA("MX1")), (second, OfA("MX1")) };

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static WaterfallRequest Request(params (TrancheDto Mx, ExchangeShareDto Shares)[] family) => new()
    {
        ProjectionDate = FirstPayDate.AddMonths(-1),
        CollateralCashflows = Collateral(),
        Deal = new DealDto
        {
            DealName = "PO_EXCHANGE_CLASS", WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
            Tranches = new List<TrancheDto> { Note("A", ABalance, 6.0, 0), Note("B", BBalance, 4.0, 1) }
                .Concat(family.Select(f => f.Mx)).ToList(),
            ExchangeShares = family.Select(f => f.Shares).GroupBy(s => s.ExchangeTranche).Select(g => g.First()).ToList(),
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = new List<string>
                    { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" },
                Steps = new List<WaterfallStepDto>
                {
                    new() { Type = "INTEREST", Structure = Seq("A", "B") },
                    new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq("A", "B") },
                    new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq("A", "B") },
                    new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq("A", "B") },
                    new() { Type = "WRITEDOWN", Structure = Seq("B", "A") }
                }
            }
        }
    };

    /// <summary>2%/month scheduled + 3%/month prepaid on a 7% pool.</summary>
    private static List<PeriodCashflowDto> Collateral()
    {
        var periods = new List<PeriodCashflowDto>();
        var balance = Pool;
        for (var i = 0; i < 120 && balance > 1.0; i++)
        {
            var sched = i == 119 ? balance : balance * 0.02;
            var unsched = i == 119 ? 0.0 : balance * 0.03;
            periods.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = FirstPayDate.AddMonths(i), GroupNum = "1", BeginBalance = balance,
                Balance = balance - sched - unsched, ScheduledPrincipal = sched, UnscheduledPrincipal = unsched,
                Interest = balance * 7.0 / 1200, NetInterest = balance * 7.0 / 1200, Wac = 7.0
            });
            balance -= sched + unsched;
        }

        return periods;
    }

    private static Dictionary<string, List<TrancheCashflowDto>> Ok(WaterfallRequest r)
    {
        var ok = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(r).Result
            .Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeOfType<WaterfallResponse>().Subject.TrancheCashflows;
    }

    private static double Principal(TrancheCashflowDto c) => c.ScheduledPrincipal + c.UnscheduledPrincipal;

    [Fact]
    public void A_principal_only_exchange_class_gets_its_components_principal_and_no_interest()
    {
        var cf = Ok(Request((Mx("AO", "PO", 0.0, 10), OfA("AO"))));
        var a = cf["A"];
        var ao = cf["AO"];
        a.Sum(c => c.Interest).Should().BeGreaterThan(1_000_000, "A is paid its 6% coupon");
        for (var i = 0; i < a.Count; i++)
        {
            Principal(ao[i]).Should().BeApproximately(Principal(a[i]), 0.01, $"period {i + 1}: AO is A's principal");
            ao[i].Balance.Should().BeApproximately(a[i].Balance, 0.01, $"period {i + 1}");
            ao[i].Interest.Should().Be(0, $"period {i + 1}: a principal-only class is paid no interest");
        }
    }

    [Fact]
    public void A_zero_coupon_exchange_class_sent_as_principal_and_interest_is_unchanged()
    {
        // The same class sent as "PI" with FixedCoupon 0 keeps the straight pass-through it always
        // had: the engine cannot tell a stated 0% from a missing coupon, so it does not guess.
        var cf = Ok(Request((Mx("AO", "PI", 0.0, 10), OfA("AO"))));
        var a = cf["A"];
        for (var i = 0; i < a.Count; i++)
            cf["AO"][i].Interest.Should().BeApproximately(a[i].Interest, 0.01, $"period {i + 1}");
    }

    [Fact]
    public void The_strip_family_pays_what_its_component_pays_and_no_more()
    {
        // AO (PO) + AI (IO at A's 6% on A's notional) are A taken apart: in every period their
        // principal and interest together are A's principal and interest, the total cash.
        var cf = Ok(Request((Mx("AO", "PO", 0.0, 10), OfA("AO")), (Mx("AI", "IO", 6.0, 11, notional: "A"), OfA("AI"))));
        var a = cf["A"];
        for (var i = 0; i < a.Count; i++)
        {
            var family = Principal(cf["AO"][i]) + cf["AO"][i].Interest + Principal(cf["AI"][i]) + cf["AI"][i].Interest;
            family.Should().BeApproximately(Principal(a[i]) + a[i].Interest, 0.01,
                $"period {i + 1}: AO + AI is A's total cash");
            cf["AI"][i].Interest.Should().BeApproximately(a[i].Interest, 0.01, $"period {i + 1}: AI is A's coupon");
        }
    }

    [Fact]
    public void A_class_mixing_principal_only_and_paying_tranches_is_not_treated_as_principal_only()
    {
        // Two tranches of one exchange class, one "PO" and one "PI": not principal-only, so the
        // class keeps the pass-through, never a partial split between its tranches.
        var po = Mx("MX1", "PO", 0.0, 10);
        var pi = Mx("MX2", "PI", 0.0, 11, classReference: "MX1");
        var mixed = Ok(Request(Family(po, pi)));
        var allPi = Ok(Request(Family(Mx("MX1", "PI", 0.0, 10), pi)));
        // The class is reported under its own name or its tranches': compare whatever it reports.
        var reported = mixed.Keys.Where(k => k != "A" && k != "B").ToList();
        reported.Should().NotBeEmpty();
        allPi.Keys.Where(k => k != "A" && k != "B").Should().BeEquivalentTo(reported);
        foreach (var name in reported)
        {
            for (var i = 0; i < mixed[name].Count; i++)
                mixed[name][i].Interest.Should().BeApproximately(allPi[name][i].Interest, 0.01,
                    $"{name} period {i + 1}: a mixed class is paid as before");
            mixed[name].Sum(c => c.Interest).Should().BeGreaterThan(0, $"{name}: not paid as principal-only");
        }
    }
}

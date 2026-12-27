using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A coupon formula reads a collateral subgroup's net WAC (graam-flows#271):
///     <c>SUBGROUP_NET_WAC('1A')</c>, and several subgroups' together. A Ginnie Mae multifamily REMIC states
///     class rates on it: "the lesser of 3.50% and the Subgroup 1A WACR"; an interest-only class at the
///     aggregate interest accrued on the Subgroup 5Q and Subgroup 5R Trust Assets over their balance, less
///     2.25%. The subgroups here pay at different speeds and rates, so the group's net WAC is neither.
/// </summary>
public class SubgroupNetWacTests
{
    private static readonly DateTime FirstPayDate = new(2026, 10, 20);
    private const double Q = 40_000_000, R = 60_000_000, W = 100_000_000;
    private const int Months = 60;

    private static TrancheDto Class(string name, double balance, int order, string formula) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Formula", CouponFormula = formula, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360"
    };

    private static PayableStructureDto Single(string tranche) => new() { Type = "SINGLE", Tranche = tranche };

    private static List<WaterfallStepDto> Steps(string tranche) => new()
    {
        new() { Type = "INTEREST", Structure = Single(tranche) },
        new() { Type = "PRINCIPAL", Source = "scheduled", Default = Single(tranche) },
        new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Single(tranche) },
        new() { Type = "PRINCIPAL", Source = "recovery", Default = Single(tranche) },
        new() { Type = "WRITEDOWN", Structure = Single(tranche) }
    };

    /// <summary>
    ///     Group 1 is subgroups Q and R, paying A at <paramref name="a" />; group 2 is subgroup W, paying B at
    ///     <paramref name="b" />.
    /// </summary>
    private static WaterfallRequest Request(string a, string b = "group_net_wac", int? qPaysOffAt = null) => new()
    {
        ProjectionDate = FirstPayDate.AddMonths(-1),
        CollateralCashflows = Collateral(qPaysOffAt),
        Deal = new DealDto
        {
            DealName = "SUBGROUP_NET_WAC_TEST",
            WaterfallType = "ComposableStructure",
            InterestTreatment = "Guaranteed",
            Tranches = new List<TrancheDto> { Class("A", Q + R, 0, a), Class("B", W, 1, b) },
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = new List<string>
                    { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" },
                Steps = Steps("A"),
                Groups = new List<GroupWaterfallDto> { new() { GroupNum = "2", Steps = Steps("B") } }
            }
        }
    };

    // Each subgroup's two loans, by balance share, net rate and monthly paydown: its own net WAC drifts.
    private static readonly Dictionary<string, (string Group, double Balance, (double Share, double Rate, double Paydown)[] Loans)>
        Pools = new()
        {
            ["Q"] = ("1", Q, new[] { (0.5, 3.0, 0.01), (0.5, 5.0, 0.06) }),
            ["R"] = ("1", R, new[] { (0.3, 6.0, 0.02), (0.7, 4.0, 0.005) }),
            ["W"] = ("2", W, new[] { (0.5, 7.0, 0.03), (0.5, 8.0, 0.01) })
        };

    private static List<PeriodCashflowDto> Collateral(int? qPaysOffAt)
    {
        var rows = new List<PeriodCashflowDto>();
        foreach (var (name, (group, balance, loans)) in Pools)
        {
            var open = loans.Select(l => l.Share * balance).ToArray();
            for (var i = 0; i < Months; i++)
            {
                var last = i == Months - 1 || (name == "Q" && i + 1 == qPaysOffAt);
                var begin = open.Sum();
                var net = open.Zip(loans, (o, l) => o * l.Rate / 1200).Sum();
                for (var k = 0; k < open.Length; k++)
                    open[k] = last ? 0 : open[k] * (1 - loans[k].Paydown);
                rows.Add(new PeriodCashflowDto
                {
                    Period = i + 1, CashflowDate = FirstPayDate.AddMonths(i), GroupNum = group, Subgroup = name,
                    BeginBalance = begin, Balance = open.Sum(), UnscheduledPrincipal = begin - open.Sum(),
                    Interest = net + begin * 0.5 / 1200, NetInterest = net, ServiceFee = begin * 0.5 / 1200
                });
                if (last)
                    break;
            }
        }

        return rows.OrderBy(r => r.Period).ToList();
    }

    private static double Expected(WaterfallRequest request, int period, params string[] subs)
    {
        var rows = request.CollateralCashflows.Where(r => r.Period == period && subs.Contains(r.Subgroup)).ToList();
        return rows.Count == 0 ? 0 : rows.Sum(r => r.NetInterest) / rows.Sum(r => r.BeginBalance) * 1200;
    }

    private static ActionResult<WaterfallResponse> Run(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);

    private static List<TrancheCashflowDto> Ok(WaterfallRequest request, string tranche)
    {
        var ok = Run(request).Result.Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeOfType<WaterfallResponse>().Subject.TrancheCashflows[tranche];
    }

    private static string Refusal(WaterfallRequest request)
    {
        var bad = Run(request).Result.Should().BeAssignableTo<ObjectResult>().Subject;
        bad.StatusCode.Should().BeGreaterThanOrEqualTo(400);
        return System.Text.Json.JsonSerializer.Serialize(bad.Value);
    }

    private static void ShouldAccrueAt(List<TrancheCashflowDto> rows, Func<int, double> rate)
    {
        rows.Count.Should().BeGreaterThanOrEqualTo(Months);
        for (var i = 0; i < Months; i++)
        {
            rows[i].Coupon.Should().BeApproximately(rate(i + 1), 1e-9, $"period {i + 1}");
            rows[i].Interest.Should().BeApproximately(rows[i].BeginBalance * rate(i + 1) / 1200, 0.01, $"period {i + 1}");
        }
    }

    [Fact]
    public void A_class_accrues_at_one_subgroups_net_wac_not_its_groups()
    {
        var request = Request("SUBGROUP_NET_WAC('Q')");
        ShouldAccrueAt(Ok(request, "A"), p => Expected(request, p, "Q"));
        Expected(request, 30, "Q").Should().NotBeApproximately(Expected(request, 30, "Q", "R"), 0.1);
        Expected(request, 30, "Q").Should().NotBeApproximately(Expected(request, 1, "Q"), 0.1);
    }

    [Fact]
    public void The_lesser_of_a_fixed_rate_and_a_subgroups_net_wac()
    {
        var request = Request("MIN(3.5, SUBGROUP_NET_WAC('Q'))");
        ShouldAccrueAt(Ok(request, "A"), p => Math.Min(3.5, Expected(request, p, "Q")));
        Expected(request, 1, "Q").Should().BeGreaterThan(3.5);
        Expected(request, Months, "Q").Should().BeLessThan(3.5);
    }

    [Theory]
    [InlineData("SUBGROUP_NET_WAC('Q,R') - 2.25")]
    [InlineData("SUBGROUP_NET_WAC('Q', 'R') - 2.25")]
    [InlineData("group_net_wac - 2.25")]
    public void Several_subgroups_are_weighted_by_their_opening_balances(string formula)
    {
        // Q and R are all of group 1, so the group's own net WAC is the same number.
        var request = Request(formula);
        ShouldAccrueAt(Ok(request, "A"), p => Expected(request, p, "Q", "R") - 2.25);
    }

    [Fact]
    public void Another_groups_subgroup_is_read_whichever_group_runs_first()
    {
        var request = Request("SUBGROUP_NET_WAC('W')", "SUBGROUP_NET_WAC('R')");
        ShouldAccrueAt(Ok(request, "A"), p => Expected(request, p, "W"));
        ShouldAccrueAt(Ok(request, "B"), p => Expected(request, p, "R"));
    }

    [Fact]
    public void A_subgroup_paid_off_adds_nothing_and_alone_has_no_rate()
    {
        var both = Request("SUBGROUP_NET_WAC('Q,R')", qPaysOffAt: 12);
        ShouldAccrueAt(Ok(both, "A"), p => Expected(both, p, "Q", "R"));
        Expected(both, 13, "Q", "R").Should().BeApproximately(Expected(both, 13, "R"), 1e-12);

        var alone = Request("SUBGROUP_NET_WAC('Q')", qPaysOffAt: 12);
        ShouldAccrueAt(Ok(alone, "A"), p => p <= 12 ? Expected(alone, p, "Q") : 0);
    }

    private static double Opening(WaterfallRequest request, int period, string sub) =>
        request.CollateralCashflows.Where(r => r.Period == period && r.Subgroup == sub).Sum(r => r.BeginBalance);

    [Theory]
    [InlineData(null)]
    [InlineData(12)]
    public void A_pools_rate_with_one_subgroups_assumed(int? qPaysOffAt)
    {
        // "the WACR, with the Interest Rates for the certificates included in Subgroup Q assumed to be 3.60%"
        var request = Request("(SUBGROUP_BEGIN_BALANCE('R') * SUBGROUP_NET_WAC('R') + SUBGROUP_BEGIN_BALANCE('Q') * 3.6)" +
                              " / SUBGROUP_BEGIN_BALANCE('Q,R')", qPaysOffAt: qPaysOffAt);
        ShouldAccrueAt(Ok(request, "A"), p =>
        {
            double q = Opening(request, p, "Q"), r = Opening(request, p, "R");
            return (r * Expected(request, p, "R") + q * 3.6) / (q + r);
        });
    }

    [Fact]
    public void A_subgroups_share_of_the_balance_times_its_excess()
    {
        // The product of Q's share of the balance and Q's WACR less 1.35%: 0 once Q has paid off.
        var request = Request("SUBGROUP_BEGIN_BALANCE('Q') / SUBGROUP_BEGIN_BALANCE('Q', 'R') * (SUBGROUP_NET_WAC('Q') - 1.35)",
            qPaysOffAt: 12);
        ShouldAccrueAt(Ok(request, "A"), p =>
            Opening(request, p, "Q") / (Opening(request, p, "Q") + Opening(request, p, "R")) *
            (Expected(request, p, "Q") - 1.35));
        Opening(request, 13, "Q").Should().Be(0);
    }

    [Theory]
    [InlineData("SUBGROUP_BEGIN_BALANCE('Z')", "SUBGROUP_BEGIN_BALANCE('Z') names subgroup Z")]
    [InlineData("SUBGROUP_BEGIN_BALANCE('Q,Q')", "twice")]
    [InlineData("SUBGROUP_BEGIN_BALANCE()", "names no subgroup")]
    public void A_balance_of_a_subgroup_the_deal_does_not_have_is_refused(string formula, string why) =>
        Refusal(Request(formula)).Replace("\\u0027", "'").Should().Contain(why);

    [Fact]
    public void An_accreting_subgroups_net_wac_is_struck_on_its_accrued_interest()
    {
        var request = Request("SUBGROUP_NET_WAC('Q')");
        foreach (var row in request.CollateralCashflows)
            row.AccruedInterest = row.BeginBalance * 4.5 / 1200;
        ShouldAccrueAt(Ok(request, "A"), _ => 4.5);
    }

    [Theory]
    [InlineData("SUBGROUP_NET_WAC('Z')", "which the collateral does not state")]
    [InlineData("SUBGROUP_NET_WAC('Q,Z')", "names subgroup Z")]
    [InlineData("SUBGROUP_NET_WAC('Q,Q')", "twice")]
    [InlineData("SUBGROUP_NET_WAC('Q,')", "empty")]
    [InlineData("SUBGROUP_NET_WAC()", "names no subgroup")]
    public void A_subgroup_the_deal_does_not_have_is_refused(string formula, string why) =>
        Refusal(Request(formula)).Should().Contain(why);

    [Fact]
    public void Collateral_stated_with_no_subgroups_is_refused()
    {
        var request = Request("SUBGROUP_NET_WAC('Q')");
        request.CollateralCashflows = request.CollateralCashflows.Where(r => r.Subgroup != "R").ToList();
        request.Deal.Tranches[0].OriginalBalance = Q;
        foreach (var row in request.CollateralCashflows)
            row.Subgroup = null;
        Refusal(request).Should().Contain("which the collateral does not state");
    }

    [Fact]
    public void A_subgroup_name_two_groups_state_is_each_groups_own()
    {
        // W's rows named Q too: group 1 and group 2 each hold a subgroup Q, and each reads its own.
        var request = Request("SUBGROUP_NET_WAC('Q')", "SUBGROUP_NET_WAC('Q')");
        var expected = Enumerable.Range(1, Months).ToDictionary(p => p, p => (Expected(request, p, "Q"), Expected(request, p, "W")));
        foreach (var row in request.CollateralCashflows.Where(r => r.Subgroup == "W"))
            row.Subgroup = "Q";
        ShouldAccrueAt(Ok(request, "A"), p => expected[p].Item1);
        ShouldAccrueAt(Ok(request, "B"), p => expected[p].Item2);
    }

    [Fact]
    public void Held_interest_only_classes_named_with_collateral_that_has_principal_are_refused()
    {
        var request = Request("SUBGROUP_NET_WAC('Q,R')");
        foreach (var row in request.CollateralCashflows.Where(r => r.Subgroup == "Q"))
        {
            row.Notional = true;
            row.UnscheduledPrincipal = 0;
        }

        Refusal(request).Should().Contain("no net WAC together");
    }
}

using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A notional on classes and collateral together, each at its own share: a Ginnie Mae REMIC's "60% of the
///     Group 9 Trust Assets and 10% of Class HA" is notionalReference "GROUP_9,HA" with notionalWeights
///     {GROUP_9: 0.6, HA: 0.1}. It falls by the sum, over its references, of each one's weight times its
///     principal (a class's, a group's collateral's, a subgroup's), so every period it is that weighted sum of
///     their balances. Without a weight for every reference a mix is refused, as before.
///     <para>
///         Synthetic deal: Group 1's collateral is stated by Subgroups X and Y and pays Class A; Group 2's pays
///         C then D, and takes losses. These tests drive the DTO -> controller -> engine path.
///     </para>
/// </summary>
public class MixedNotionalTests
{
    private static readonly DateTime FirstPayDate = new(2026, 10, 20);
    private const double X = 40_000_000, Y = 60_000_000, G2 = 80_000_000;

    private sealed record Notional(string Name, string Group, string Reference, Dictionary<string, double>? Weights,
        double Balance, bool Exchange = false, string? Component = null);

    private static TrancheDto Class(string name, double balance, int order) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = 4.0, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360"
    };

    private static TrancheDto Io(Notional n, int order) => new()
    {
        TrancheName = n.Name, OriginalBalance = n.Balance, TrancheType = n.Exchange ? "Exchanged" : "Offered",
        CashflowType = "IO", CouponType = n.Exchange ? "None" : "Fixed", FixedCoupon = 1.0,
        SubordinationOrder = order, FirstPayDate = FirstPayDate, PayFrequency = 12, PayDay = FirstPayDate.Day,
        DayCount = "30/360", PayFrom = n.Exchange ? null : "Notional", NotionalReference = n.Reference,
        NotionalWeights = n.Weights
    };

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static List<WaterfallStepDto> Steps(IEnumerable<string> interest, string[] principal, string[] writedown) =>
        new()
        {
            new() { Type = "INTEREST", Structure = Seq(interest.ToArray()) },
            new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq(principal) },
            new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq(principal) },
            new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq(principal) },
            new() { Type = "WRITEDOWN", Structure = Seq(writedown) }
        };

    private static WaterfallRequest Request(params Notional[] notionals)
    {
        var ios = notionals.Where(n => !n.Exchange).ToList();
        return new WaterfallRequest
        {
            ProjectionDate = FirstPayDate.AddMonths(-1),
            CollateralCashflows = Collateral(),
            Deal = new DealDto
            {
                DealName = "MIXED_NOTIONAL_TEST",
                WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed",
                Tranches = new[] { Class("A", X + Y, 0), Class("C", 50_000_000, 1), Class("D", 30_000_000, 2) }
                    .Concat(notionals.Select((n, i) => Io(n, 10 + i))).ToList(),
                ExchangeShares = notionals.Where(n => n.Exchange).Select(n => new ExchangeShareDto
                {
                    ExchangeTranche = n.Name,
                    Shares = new List<ExShareDto> { new() { TrancheName = n.Component!, ShareAmount = n.Balance } }
                }).ToList(),
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    ExecutionOrder = new List<string>
                        { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" },
                    Steps = Steps(new[] { "A" }.Concat(ios.Where(n => n.Group == "1").Select(n => n.Name)),
                        new[] { "A" }, new[] { "A" }),
                    Groups = new List<GroupWaterfallDto>
                    {
                        new()
                        {
                            GroupNum = "2",
                            Steps = Steps(new[] { "C", "D" }.Concat(ios.Where(n => n.Group == "2").Select(n => n.Name)),
                                new[] { "C", "D" }, new[] { "D", "C" })
                        }
                    }
                }
            }
        };
    }

    /// <summary>
    ///     Group 1 by subgroup: X 1%/month scheduled + 6% prepaid, Y 1% + 2%. Group 2: 1% + 3%, with 0.4% a
    ///     month lost, to zero in 120 months.
    /// </summary>
    private static List<PeriodCashflowDto> Collateral()
    {
        var periods = new List<PeriodCashflowDto>();
        double x = X, y = Y, g2 = G2;
        for (var i = 0; i < 240; i++)
        {
            var date = FirstPayDate.AddMonths(i);
            PeriodCashflowDto Row(string group, string? sub, double begin, double sched, double prin, double loss) => new()
            {
                Period = i + 1, CashflowDate = date, GroupNum = group, Subgroup = sub, BeginBalance = begin,
                Balance = begin - prin - loss, ScheduledPrincipal = sched, UnscheduledPrincipal = prin - sched,
                DefaultedPrincipal = loss, CollateralLoss = loss, Interest = begin * 5.0 / 1200,
                NetInterest = begin * 5.0 / 1200, Wac = 5.0
            };

            var last = i == 239;
            if (x > 0.005)
            {
                var (s, p) = last ? (x, x) : (x * 0.01, x * 0.07);
                periods.Add(Row("1", "X", x, s, p, 0));
                x -= p;
            }

            var (ys, yp) = last ? (y, y) : (y * 0.01, y * 0.03);
            periods.Add(Row("1", "Y", y, ys, yp, 0));
            y -= yp;
            if (g2 > 0.005)
            {
                var end = i == 119;
                var (s, p, l) = end ? (g2, g2, 0.0) : (g2 * 0.01, g2 * 0.04, g2 * 0.004);
                periods.Add(Row("2", null, g2, s, p, l));
                g2 -= p + l;
            }
        }

        return periods;
    }

    /// <summary>{date: each collateral balance a reference names, after that date's distribution}.</summary>
    private static Dictionary<DateTime, Dictionary<string, double>> CollateralBalances()
    {
        var rows = Collateral();
        return rows.Select(r => r.CashflowDate).Distinct().ToDictionary(d => d, d =>
        {
            var on = rows.Where(r => r.CashflowDate == d).ToList();
            return new Dictionary<string, double>
            {
                ["GROUP_1"] = on.Where(r => r.GroupNum == "1").Sum(r => r.Balance),
                ["GROUP_2"] = on.Where(r => r.GroupNum == "2").Sum(r => r.Balance),
                ["SUBGROUP_X"] = on.Where(r => r.Subgroup == "X").Sum(r => r.Balance)
            };
        });
    }

    private static ActionResult<WaterfallResponse> Run(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);

    private static Dictionary<string, List<TrancheCashflowDto>> Ok(WaterfallRequest request)
    {
        var result = Run(request).Result;
        if (result is ObjectResult { StatusCode: >= 400 } bad)
            throw new Xunit.Sdk.XunitException(System.Text.Json.JsonSerializer.Serialize(bad.Value));
        return result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WaterfallResponse>().Subject
            .TrancheCashflows;
    }

    private static string Refusal(WaterfallRequest request)
    {
        var bad = Run(request).Result.Should().BeAssignableTo<ObjectResult>().Subject;
        bad.StatusCode.Should().BeGreaterThanOrEqualTo(400);
        return bad.Value!.ToString()!;
    }

    /// <summary>
    ///     The notional's balance after every distribution is its weights times its references' balances: a
    ///     class's from its own rows (0 once retired), a collateral reference's from the collateral.
    /// </summary>
    private static void IsTheWeightedSum(Dictionary<string, List<TrancheCashflowDto>> cf, Notional n)
    {
        var collateral = CollateralBalances();
        var rows = cf[n.Name];
        rows.Should().NotBeEmpty();
        foreach (var row in rows)
        {
            var expected = n.Weights!.Sum(kv => kv.Value * (collateral[row.CashflowDate].TryGetValue(kv.Key, out var c)
                ? c
                : cf[kv.Key].SingleOrDefault(r => r.CashflowDate == row.CashflowDate)?.Balance ?? 0));
            row.Balance.Should().BeApproximately(expected, 0.005, $"{n.Name} on {row.CashflowDate:yyyy-MM-dd}");
        }

        rows.Sum(r => r.ScheduledPrincipal + r.UnscheduledPrincipal).Should().BeApproximately(0, 0.005,
            "a notional class is paid no principal");
        rows[^1].Balance.Should().BeLessThan(0.005, "it is retired with its references");
    }

    private static readonly Notional GroupAndClass = new("N1", "1", "GROUP_2,A",
        new Dictionary<string, double> { ["GROUP_2"] = 0.6, ["A"] = 0.1 }, 0.6 * G2 + 0.1 * (X + Y));

    [Fact]
    public void A_notional_on_another_groups_collateral_and_a_class_is_their_weighted_sum_every_period()
    {
        // Group 2's collateral, losses and all, and Group 1's Class A: 60% and 10%.
        IsTheWeightedSum(Ok(Request(GroupAndClass)), GroupAndClass);
    }

    [Fact]
    public void A_notional_on_its_own_groups_class_and_another_groups_collateral_is_their_weighted_sum()
    {
        var n = new Notional("N2", "2", "GROUP_1,C", new Dictionary<string, double> { ["GROUP_1"] = 0.6, ["C"] = 0.1 },
            0.6 * (X + Y) + 0.1 * 50_000_000);
        IsTheWeightedSum(Ok(Request(n)), n);
    }

    [Fact]
    public void A_notional_on_a_subgroup_and_another_groups_class_is_their_weighted_sum()
    {
        var n = new Notional("N3", "1", "SUBGROUP_X,C",
            new Dictionary<string, double> { ["SUBGROUP_X"] = 0.7, ["C"] = 0.2 }, 0.7 * X + 0.2 * 50_000_000);
        IsTheWeightedSum(Ok(Request(n)), n);
    }

    [Fact]
    public void A_notional_on_two_groups_collateral_together_is_their_weighted_sum()
    {
        var n = new Notional("N4", "1", "GROUP_1,GROUP_2",
            new Dictionary<string, double> { ["GROUP_1"] = 0.5, ["GROUP_2"] = 0.5 }, 0.5 * (X + Y + G2));
        IsTheWeightedSum(Ok(Request(n)), n);
    }

    [Fact]
    public void An_mx_interest_only_class_stating_a_weighted_mix_is_their_weighted_sum()
    {
        // Received for all of N1, its notional stated apart from it: the same mix, settled on the MX path.
        var mx = new Notional("IM", "0", "GROUP_2,A", GroupAndClass.Weights, GroupAndClass.Balance, Exchange: true,
            Component: "N1");
        var cf = Ok(Request(GroupAndClass, mx));
        IsTheWeightedSum(cf, mx);
        cf["IM"].Select(r => r.Balance).Should().Equal(cf["N1"].Select(r => r.Balance),
            (a, b) => Math.Abs(a - b) < 0.005);
    }

    [Fact]
    public void An_mx_interest_only_class_of_two_groups_follows_a_subgroup_of_one_and_a_class_of_the_other()
    {
        // GNMA 2024-004's CS shape: received for an interest-only class on Subgroup X (Group 1) and one on
        // Class C (Group 2), its notional stated on both. It is in no one group; the subgroup is Group 1's.
        var onX = new Notional("SX", "1", "SUBGROUP_X", new Dictionary<string, double> { ["SUBGROUP_X"] = 1.0 }, X);
        var onC = new Notional("SC", "2", "C", new Dictionary<string, double> { ["C"] = 1.0 }, 50_000_000);
        var mx = new Notional("CS", "0", "SUBGROUP_X,C",
            new Dictionary<string, double> { ["SUBGROUP_X"] = 1.0, ["C"] = 1.0 }, X + 50_000_000, Exchange: true,
            Component: "SX");
        var request = Request(onX, onC, mx);
        request.Deal.ExchangeShares!.Single().Shares = new List<ExShareDto>
            { new() { TrancheName = "SX", ShareAmount = X }, new() { TrancheName = "SC", ShareAmount = 50_000_000 } };
        var cf = Ok(request);
        IsTheWeightedSum(cf, mx);
        foreach (var row in cf["CS"])
            row.Interest.Should().BeApproximately(
                new[] { "SX", "SC" }.Sum(c => cf[c].SingleOrDefault(r => r.CashflowDate == row.CashflowDate)?.Interest ?? 0),
                0.01, $"its components' interest on {row.CashflowDate:yyyy-MM-dd}");
    }

    [Fact]
    public void A_notional_class_follows_another_groups_subgroup()
    {
        var n = new Notional("N6", "2", "SUBGROUP_X,C",
            new Dictionary<string, double> { ["SUBGROUP_X"] = 0.7, ["C"] = 0.2 }, 0.7 * X + 0.2 * 50_000_000);
        IsTheWeightedSum(Ok(Request(n)), n);
    }

    [Fact]
    public void A_mix_naming_a_subgroup_no_group_states_is_refused()
    {
        Refusal(Request(new Notional("N7", "2", "SUBGROUP_Z,C",
                new Dictionary<string, double> { ["SUBGROUP_Z"] = 0.7, ["C"] = 0.2 }, 38_000_000)))
            .Should().Contain("follows subgroup Z, which the collateral does not state");
    }

    private static readonly Notional HalfOfGroup2 = new("N5", "1", "GROUP_2", null, 0.5 * G2);

    [Fact]
    public void An_unweighted_notional_on_one_groups_collateral_follows_it_from_its_begin_share_as_before()
    {
        // 50% of Group 2's Trust Assets, stated with no weight: the share it began each period at, which
        // stays 50% to the cent.
        var collateral = CollateralBalances();
        foreach (var row in Ok(Request(HalfOfGroup2))["N5"])
            row.Balance.Should().BeApproximately(0.5 * collateral[row.CashflowDate]["GROUP_2"], 0.005,
                $"N5 on {row.CashflowDate:yyyy-MM-dd}");
    }

    [Fact]
    public void A_notional_on_one_groups_collateral_weighted_at_its_share_is_the_unweighted_one_to_the_cent()
    {
        var plain = Ok(Request(HalfOfGroup2))["N5"];
        Ok(Request(HalfOfGroup2 with { Weights = new Dictionary<string, double> { ["GROUP_2"] = 0.5 } }))["N5"]
            .Select(r => r.Balance).Should().Equal(plain.Select(r => r.Balance), (a, b) => Math.Abs(a - b) < 0.005);
    }

    [Fact]
    public void A_mix_with_no_weights_is_refused_as_before()
    {
        Refusal(Request(GroupAndClass with { Weights = null }))
            .Should().Contain("mixes the collateral group with classes");
        Refusal(Request(new Notional("N3", "1", "SUBGROUP_X,C", null, 0.7 * X)))
            .Should().Contain("mixes a subgroup's collateral with other references");
        Refusal(Request(GroupAndClass, new Notional("IM", "0", "GROUP_2,A", null, GroupAndClass.Balance,
                Exchange: true, Component: "N1")))
            .Should().Contain("is not a tranche of this deal");
    }

    [Fact]
    public void A_mix_missing_a_weight_or_weighting_a_name_it_does_not_follow_is_refused()
    {
        Refusal(Request(GroupAndClass with { Weights = new Dictionary<string, double> { ["GROUP_2"] = 0.6 } }))
            .Should().Contain("with none for A").And.Contain("none is taken as 1");
        Refusal(Request(GroupAndClass with
            {
                Weights = new Dictionary<string, double> { ["GROUP_2"] = 0.6, ["A"] = 0.1, ["C"] = 0.1 }
            }))
            .Should().Contain("for C, which its notionalReference ('GROUP_2,A') does not name");
        Refusal(Request(GroupAndClass with
            {
                Weights = new Dictionary<string, double> { ["GROUP_2"] = 0.0, ["A"] = 0.1 }
            }))
            .Should().Contain("a share is a positive number");
    }

    [Fact]
    public void A_mix_naming_a_group_the_deal_does_not_have_or_a_reference_twice_is_refused()
    {
        Refusal(Request(GroupAndClass with
            {
                Reference = "GROUP_7,A", Weights = new Dictionary<string, double> { ["GROUP_7"] = 0.6, ["A"] = 0.1 }
            }))
            .Should().Contain("follows 'GROUP_7', which is not a tranche of this deal");
        Refusal(Request(GroupAndClass with
            {
                Reference = "GROUP_2,A,GROUP_2"
            }))
            .Should().Contain("names a reference twice");
    }
}

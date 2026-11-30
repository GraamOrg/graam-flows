using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A notional on several subgroups' collateral at one percentage, "60% of the Subgroup X and Y
///     Trust Assets": notionalReference "SUBGROUP_X,SUBGROUP_Y". It falls as their balance does, together,
///     whatever the third subgroup W does.
///     <para>
///         Two classes state it. A notional class (payFrom "Notional"). And an interest-only EXCHANGE
///         class whose components are interest-only classes on each subgroup, the shape of a Ginnie Mae
///         MX class received for an IO on each of several subgroups (GNMA 2025-029's SG, "60% of the
///         Subgroup 1B, 1C and 1D Trust Assets", for SC, SD and SE). With no notional of its own an
///         exchange IO is reset to the pool every period, which is four subgroups there, and its
///         yields came out at -25% for a printed -2%.
///     </para>
///     These tests drive the DTO -> controller -> engine path.
/// </summary>
public class SubgroupsNotionalTests
{
    private static readonly DateTime FirstPayDate = new(2026, 10, 20);
    private const double X = 40_000_000, Y = 60_000_000, W = 100_000_000;

    private static TrancheDto Class(string name, double balance, int order, bool io = false, string? notional = null,
        string type = "Offered") => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = type, CashflowType = io ? "IO" : "PI",
        CouponType = type == "Exchanged" ? "None" : "Fixed", FixedCoupon = io ? 1.0 : 4.0,
        SubordinationOrder = order, FirstPayDate = FirstPayDate, PayFrequency = 12, PayDay = FirstPayDate.Day,
        DayCount = "30/360", PayFrom = io && type != "Exchanged" ? "Notional" : null, NotionalReference = notional
    };

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static WaterfallRequest Weighted(Dictionary<string, double>? xyWeights, Dictionary<string, double>? mxWeights,
        double xyBalance, double mxBalance)
    {
        var request = Request();
        var byName = request.Deal.Tranches.ToDictionary(t => t.TrancheName);
        byName["XY"].NotionalWeights = xyWeights;
        byName["XY"].OriginalBalance = xyBalance;
        byName["SG"].NotionalWeights = mxWeights;
        byName["SG"].OriginalBalance = mxBalance;
        return request;
    }

    private static WaterfallRequest Request(string? mxNotional = "SUBGROUP_X,SUBGROUP_Y",
        string xyNotional = "SUBGROUP_X,SUBGROUP_Y", int? xPaysOffAt = null) => new()
    {
        ProjectionDate = FirstPayDate.AddMonths(-1),
        CollateralCashflows = Collateral(xPaysOffAt),
        Deal = new DealDto
        {
            DealName = "SUBGROUPS_NOTIONAL_TEST",
            WaterfallType = "ComposableStructure",
            InterestTreatment = "Guaranteed",
            Tranches = new List<TrancheDto>
            {
                Class("A", X + Y + W, 0),
                Class("SX", 0.6 * X, 1, io: true, notional: "SUBGROUP_X"),
                Class("SY", 0.6 * Y, 2, io: true, notional: "SUBGROUP_Y"),
                Class("XY", 0.6 * (X + Y), 3, io: true, notional: xyNotional),
                Class("SG", 0.6 * (X + Y), 4, io: true, notional: mxNotional, type: "Exchanged")
            },
            ExchangeShares = new List<ExchangeShareDto>
            {
                new()
                {
                    ExchangeTranche = "SG",
                    Shares = new List<ExShareDto>
                    {
                        new() { TrancheName = "SX", ShareAmount = 0.6 * X },
                        new() { TrancheName = "SY", ShareAmount = 0.6 * Y }
                    }
                }
            },
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = new List<string>
                    { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" },
                Steps = new List<WaterfallStepDto>
                {
                    new() { Type = "INTEREST", Structure = Seq("A", "SX", "SY", "XY") },
                    new() { Type = "PRINCIPAL", Source = "scheduled", Default = new PayableStructureDto { Type = "SINGLE", Tranche = "A" } },
                    new() { Type = "PRINCIPAL", Source = "unscheduled", Default = new PayableStructureDto { Type = "SINGLE", Tranche = "A" } },
                    new() { Type = "PRINCIPAL", Source = "recovery", Default = new PayableStructureDto { Type = "SINGLE", Tranche = "A" } },
                    new() { Type = "WRITEDOWN", Structure = Seq("A") }
                }
            }
        }
    };

    /// <summary>X: 1%/month scheduled + 6% prepaid; Y: 1% + 2%; W: 1% + 0.5%. X optionally pays off in full.</summary>
    private static List<PeriodCashflowDto> Collateral(int? xPaysOffAt)
    {
        var periods = new List<PeriodCashflowDto>();
        double x = X, y = Y, w = W;
        for (var i = 0; i < 360 && x + y + w > 1.0; i++)
        {
            var date = FirstPayDate.AddMonths(i);
            PeriodCashflowDto Row(string sub, double begin, double sched, double prin) => new()
            {
                Period = i + 1, CashflowDate = date, GroupNum = "1", Subgroup = sub, BeginBalance = begin,
                Balance = begin - prin, ScheduledPrincipal = sched, UnscheduledPrincipal = prin - sched,
                Interest = begin * 5.0 / 1200, NetInterest = begin * 5.0 / 1200, Wac = 5.0
            };

            var last = i == 359;
            if (x > 0.005)
            {
                var payoff = last || i + 1 == xPaysOffAt;
                var xs = payoff ? x : x * 0.01;
                var xp = payoff ? x : x * 0.07;
                periods.Add(Row("X", x, xs, xp));
                x -= xp;
            }

            var ys = last ? y : y * 0.01;
            var yp = last ? y : y * 0.03;
            periods.Add(Row("Y", y, ys, yp));
            y -= yp;
            var ws = last ? w : w * 0.01;
            var wp = last ? w : w * 0.015;
            periods.Add(Row("W", w, ws, wp));
            w -= wp;
        }

        return periods;
    }

    private static ActionResult<WaterfallResponse> Run(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);

    private static Dictionary<string, List<TrancheCashflowDto>> Ok(WaterfallRequest request)
    {
        var ok = Run(request).Result.Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeOfType<WaterfallResponse>().Subject.TrancheCashflows;
    }

    private static string Refusal(WaterfallRequest request)
    {
        var bad = Run(request).Result.Should().BeAssignableTo<ObjectResult>().Subject;
        bad.StatusCode.Should().BeGreaterThanOrEqualTo(400);
        return bad.Value!.ToString()!;
    }

    private static List<double> SubgroupBalances(WaterfallRequest request, params string[] subs)
    {
        var rows = request.CollateralCashflows.Where(r => subs.Contains(r.Subgroup)).ToList();
        return rows.GroupBy(r => r.Period).OrderBy(g => g.Key).Select(g => g.Sum(r => r.Balance)).ToList();
    }

    [Fact]
    public void A_notional_class_on_two_subgroups_falls_as_their_balance_does_together()
    {
        var request = Request();
        var xy = Ok(request)["XY"];
        var both = SubgroupBalances(request, "X", "Y");
        for (var i = 0; i < 60; i++)
            xy[i].Balance.Should().BeApproximately(0.6 * both[i], 0.01, $"period {i + 1}");
    }

    [Fact]
    public void An_exchange_io_on_its_components_subgroups_falls_as_they_do_and_is_paid_their_interest()
    {
        var request = Request();
        var cf = Ok(request);
        var both = SubgroupBalances(request, "X", "Y");
        for (var i = 0; i < 60; i++)
        {
            cf["SG"][i].Balance.Should().BeApproximately(0.6 * both[i], 0.01, $"period {i + 1}: 60% of X and Y");
            cf["SG"][i].Balance.Should().BeApproximately(cf["SX"][i].Balance + cf["SY"][i].Balance, 0.01,
                $"period {i + 1}: the notionals exchanged for it");
            cf["SG"][i].Interest.Should().BeApproximately(cf["SX"][i].Interest + cf["SY"][i].Interest, 0.01,
                $"period {i + 1}: its components' interest");
        }

        cf["SG"].Sum(c => c.ScheduledPrincipal + c.UnscheduledPrincipal).Should().BeApproximately(0, 1.0,
            "an interest-only class receives no principal: its notional runs off as its balance");
    }

    [Fact]
    public void Without_its_notional_an_exchange_io_runs_on_the_pool()
    {
        // The shape this reference is for: with none, its notional is the whole pool (X, Y and W).
        var request = Request(mxNotional: null);
        var sg = Ok(request)["SG"];
        var pool = SubgroupBalances(request, "X", "Y", "W");
        sg[12].Balance.Should().BeApproximately(pool[12], 1.0);
    }

    [Fact]
    public void A_paid_off_subgroup_leaves_the_notional_on_the_other()
    {
        var request = Request(xPaysOffAt: 24);
        var cf = Ok(request);
        var y = SubgroupBalances(request, "Y");
        for (var i = 24; i < 48; i++)
        {
            cf["XY"][i].Balance.Should().BeApproximately(0.6 * y[i], 0.01, $"period {i + 1}");
            cf["SG"][i].Balance.Should().BeApproximately(0.6 * y[i], 0.01, $"period {i + 1}");
        }
    }

    [Fact]
    public void One_subgroup_alone_runs_as_before()
    {
        var request = Request(xyNotional: "SUBGROUP_X");
        var xRows = SubgroupBalances(request, "X");
        var xy = Ok(request)["XY"];
        for (var i = 0; i < 24; i++)
            xy[i].Balance.Should().BeApproximately(0.6 * (X + Y) / X * xRows[i], 0.01, $"period {i + 1}");
    }

    [Fact]
    public void Subgroups_mixed_with_classes_or_named_twice_or_not_stated_are_refused()
    {
        Refusal(Request(xyNotional: "SUBGROUP_X,A")).Should().Contain("or subgroups only");
        Refusal(Request(xyNotional: "SUBGROUP_X,SUBGROUP_X")).Should().Contain("names a subgroup twice");
        Refusal(Request(mxNotional: "SUBGROUP_X,A")).Should().Contain("mixes subgroups' collateral with classes");
        Refusal(Request(mxNotional: "SUBGROUP_X,SUBGROUP_X")).Should().Contain("names a subgroup twice");
        Refusal(Request(mxNotional: "SUBGROUP_X,SUBGROUP_Z")).Should().Contain("follows subgroup Z, which the collateral does not state");
        Refusal(Request(xyNotional: "SUBGROUP_Y,SUBGROUP_Z")).Should().Contain("follows subgroup Z, which the collateral does not state");
    }

    [Fact]
    public void A_notional_at_a_different_share_of_each_subgroup_falls_at_each_share()
    {
        // "60% of the Subgroup X and 80% of the Subgroup Y Trust Assets" (GNMA 2025-152's HS shape:
        // 71.43% of 9B and 82.14% of 9C), for a notional class and an exchange IO alike.
        var weights = new Dictionary<string, double> { ["SUBGROUP_X"] = 0.6, ["SUBGROUP_Y"] = 0.8 };
        var request = Weighted(weights, new Dictionary<string, double>(weights), 0.6 * X + 0.8 * Y, 0.6 * X + 0.8 * Y);
        var cf = Ok(request);
        var x = SubgroupBalances(request, "X");
        var y = SubgroupBalances(request, "Y");
        for (var i = 0; i < 60; i++)
        {
            var want = 0.6 * x[i] + 0.8 * y[i];
            cf["XY"][i].Balance.Should().BeApproximately(want, 0.01, $"period {i + 1}");
            cf["SG"][i].Balance.Should().BeApproximately(want, 0.01, $"period {i + 1}");
        }

        cf["XY"].Sum(c => c.ScheduledPrincipal + c.UnscheduledPrincipal).Should().BeApproximately(0, 1.0);
    }

    [Fact]
    public void Subgroup_weights_that_miss_a_subgroup_or_name_another_are_refused()
    {
        Refusal(Weighted(new Dictionary<string, double> { ["SUBGROUP_X"] = 0.6 }, null, 0.6 * X, 0.6 * (X + Y)))
            .Should().Contain("with none for SUBGROUP_Y");
        Refusal(Weighted(new Dictionary<string, double> { ["SUBGROUP_X"] = 0.6, ["SUBGROUP_Y"] = 0.8, ["SUBGROUP_W"] = 1.0 },
                null, 0.6 * X + 0.8 * Y, 0.6 * (X + Y)))
            .Should().Contain("does not name");
    }

    [Fact]
    public void The_api_keeps_a_weight_keyed_by_a_subgroup_as_sent()
    {
        // The API rewrites every snake_case key to camelCase before binding; a notionalWeights key is
        // a name (a class, or "SUBGROUP_9B"), so it is kept. Rewritten, it arrived as "SUBGROUP9B".
        var body = "{\"deal\":{\"tranches\":[{\"tranche_name\":\"HS\",\"notional_weights\":" +
                   "{\"SUBGROUP_9B\":0.7142857,\"SUBGROUP_9C\":0.8214283,\"M_1\":1.0}}]}}";
        var normalized = GraamFlows.Api.Json.ApiJson.NormalizeKeys(body, GraamFlows.Api.Json.ApiJson.NameKeyedFields);
        normalized.Should().Contain("\"trancheName\"").And.Contain("\"notionalWeights\"");
        normalized.Should().Contain("\"SUBGROUP_9B\"").And.Contain("\"SUBGROUP_9C\"").And.Contain("\"M_1\"");
    }
}

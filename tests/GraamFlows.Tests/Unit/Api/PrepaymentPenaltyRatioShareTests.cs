using System.Text.Json;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Json;
using GraamFlows.Api.Models;
using GraamFlows.Cli.Services;
using GraamFlows.Domain;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     PREPAYMENT_PENALTY shares that follow class balances, end after a number of dates, or take what
///     the others leave (graam-flows#248). A sequential deal, A then B then C with an IO on the pool, is
///     paid out here in the test, and each penalty is checked against shares worked out from those
///     balances. All on invented deals.
/// </summary>
public class PrepaymentPenaltyRatioShareTests
{
    private static readonly DateTime FirstPayDate = new(2026, 10, 16);
    private const double A = 30_000_000, B = 45_000_000, C = 25_000_000, Pool = A + B + C;
    private const double Wac = 5.5;
    private const int Periods = 60;
    private static readonly string[] Named = { "A", "B", "C" };

    private static readonly List<string> StepAfterInterest = new()
    {
        "INTEREST", "PREPAYMENT_PENALTY", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY",
        "WRITEDOWN"
    };

    private static readonly List<string> StepLast = new()
    {
        "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN",
        "PREPAYMENT_PENALTY"
    };

    private static PayableStructureDto Seq(params string[] tranches) => new()
        { Type = "SEQ", Tranches = tranches.ToList() };

    private static TrancheDto Class(string name, double balance, int order, string cashflowType = "PI",
        double coupon = 4.5) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = cashflowType,
        CouponType = "Fixed", FixedCoupon = coupon, SubordinationOrder = order, ClassReference = name,
        FirstPayDate = FirstPayDate, PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360"
    };

    private static PrepaymentPenaltyShareDto Fixed(string name, double pct, int? through = null) =>
        new() { Tranche = name, Pct = pct, ThroughPeriod = through };

    private static PrepaymentPenaltyShareDto Ratio(string name, double multiplier, string? balances,
        int? through = null, params string[] classes) => new()
    {
        Tranche = name, ThroughPeriod = through,
        Ratio = new PrepaymentPenaltyRatioDto
        {
            MultiplierPct = multiplier, Balances = balances,
            Classes = (classes.Length == 0 ? Named : classes).ToList()
        }
    };

    /// <summary>A share at 100% by the balances of classes other than the paid one.</summary>
    private static PrepaymentPenaltyShareDto RatioOf(string name, string[] of, string balances = "before",
        double multiplier = 100, params string[] classes)
    {
        var share = Ratio(name, multiplier, balances, null, classes);
        share.Ratio!.Of = of.ToList();
        return share;
    }

    private static PrepaymentPenaltyShareDto Rest(string name = "IO") => new() { Tranche = name, Remaining = true };

    private static double Penalty(int period) => 1_000.0 * (period + 1);

    private static List<WaterfallStepDto> Steps(string a, string b, string c, string io,
        params PrepaymentPenaltyShareDto[] shares)
    {
        var steps = new List<WaterfallStepDto>
        {
            new() { Type = "INTEREST", Structure = Seq(a, b, c, io) },
            new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq(a, b, c) },
            new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq(a, b, c) },
            new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq(a, b, c) },
            new() { Type = "WRITEDOWN", Structure = Seq(c, b, a) }
        };
        if (shares.Length > 0)
            steps.Add(new WaterfallStepDto { Type = "PREPAYMENT_PENALTY", Shares = shares.ToList() });
        return steps;
    }

    private static WaterfallRequest Request(params PrepaymentPenaltyShareDto[] shares) => new()
    {
        ProjectionDate = FirstPayDate.AddMonths(-1),
        CollateralCashflows = Collateral("1"),
        Deal = new DealDto
        {
            DealName = "PENALTY_RATIO_TEST",
            WaterfallType = "ComposableStructure",
            InterestTreatment = "Guaranteed",
            Tranches = new List<TrancheDto>
            {
                Class("A", A, 0), Class("B", B, 1), Class("C", C, 2), Class("IO", Pool, 3, "IO", 0.5)
            },
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = StepAfterInterest, Steps = Steps("A", "B", "C", "IO", shares)
            }
        }
    };

    /// <summary>Level principal over the periods: A retires in the 18th and B in the 45th.</summary>
    private static List<PeriodCashflowDto> Collateral(string group) =>
        Enumerable.Range(0, Periods).Select(i =>
        {
            var balance = Pool * (Periods - i) / Periods;
            return new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = FirstPayDate.AddMonths(i), GroupNum = group,
                BeginBalance = balance, Balance = balance - Pool / Periods,
                ScheduledPrincipal = Pool / Periods * 0.4, UnscheduledPrincipal = Pool / Periods * 0.6,
                Interest = balance * Wac / 1200, NetInterest = balance * Wac / 1200, Wac = Wac,
                PrepaymentPenalty = Penalty(i)
            };
        }).ToList();

    /// <summary>The balances of A, B and C once <paramref name="paid" /> level payments are made in sequence.</summary>
    private static Dictionary<string, double> Balances(int paid)
    {
        var principal = Pool * paid / Periods;
        var result = new Dictionary<string, double>();
        foreach (var (name, original) in new[] { ("A", A), ("B", B), ("C", C) })
        {
            var toClass = Math.Min(principal, original);
            result[name] = Math.Round(original - toClass, 4);
            principal -= toClass;
        }

        return result;
    }

    /// <summary>name's balance over the sum of <paramref name="of" />'s, after that many payments; 0 once retired.</summary>
    private static double Fraction(string name, int paid, params string[] of)
    {
        var balances = Balances(paid);
        return balances[name] == 0 ? 0 : balances[name] / (of.Length == 0 ? Named : of).Sum(n => balances[n]);
    }

    private static ActionResult<WaterfallResponse> Run(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);

    private static WaterfallResponse Ok(WaterfallRequest request)
    {
        var result = Run(request).Result;
        if (result is BadRequestObjectResult bad)
            throw new Xunit.Sdk.XunitException(bad.Value?.ToString());
        return result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WaterfallResponse>().Subject;
    }

    private static string Refusal(WaterfallRequest request) =>
        Run(request).Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value!.ToString()!;

    /// <summary>Every class's penalty in every period, and that they total what was collected.</summary>
    private static void Check(WaterfallResponse response, Func<int, Dictionary<string, double>> expected,
        int periods = Periods)
    {
        var cf = response.TrancheCashflows;
        for (var i = 0; i < periods; i++)
        {
            var want = expected(i);
            foreach (var name in new[] { "A", "B", "C", "IO" })
                cf[name][i].PrepaymentPenalty.Should()
                    .BeApproximately(want.GetValueOrDefault(name), 1e-4, $"{name} period {i + 1}");
            want.Values.Sum().Should().BeApproximately(Penalty(i), 1e-6);
        }
    }

    private static Dictionary<string, double> Split(int i, params (string Name, double Share)[] shares)
    {
        var result = shares.ToDictionary(s => s.Name, s => Penalty(i) * s.Share);
        result["IO"] = Penalty(i) - result.Values.Sum();
        return result;
    }

    public static IEnumerable<object[]> Orders() => new[]
        { new object[] { StepAfterInterest }, new object[] { StepLast } };

    [Theory]
    [MemberData(nameof(Orders))]
    public void A_ratio_before_payments_reads_the_balances_the_date_opened_with(List<string> order)
    {
        var request = Request(Ratio("B", 60, "before"), Rest());
        request.Deal.UnifiedWaterfall!.ExecutionOrder = order;
        Check(Ok(request), i => Split(i, ("B", 0.6 * Fraction("B", i))));
    }

    [Theory]
    [MemberData(nameof(Orders))]
    public void A_ratio_after_payments_reads_the_balances_the_date_closed_with(List<string> order)
    {
        var request = Request(Ratio("B", 60, "after"), Rest());
        request.Deal.UnifiedWaterfall!.ExecutionOrder = order;
        Check(Ok(request), i => Split(i, ("B", 0.6 * Fraction("B", i + 1))));
        // The two bases differ: on the first date by A's payment out of the denominator.
        Fraction("B", 1).Should().BeGreaterThan(Fraction("B", 0) + 0.005);
    }

    [Fact]
    public void Before_and_after_shares_in_one_step_each_read_their_own_balances()
    {
        Check(Ok(Request(Ratio("A", 50, "before"), Ratio("C", 50, "after"), Rest())),
            i => Split(i, ("A", 0.5 * Fraction("A", i)), ("C", 0.5 * Fraction("C", i + 1))));
    }

    [Fact]
    public void Each_share_ends_on_its_own_last_period()
    {
        Check(Ok(Request(Ratio("A", 100, "after", 12), Ratio("B", 60, "after", 24), Rest())),
            i => Split(i, ("A", i < 12 ? Fraction("A", i + 1) : 0), ("B", i < 24 ? 0.6 * Fraction("B", i + 1) : 0)));
    }

    [Fact]
    public void A_fixed_share_can_end_too()
    {
        Check(Ok(Request(Fixed("A", 30, 13), Fixed("B", 20), Rest())),
            i => Split(i, ("A", i < 13 ? 0.3 : 0), ("B", i < 45 ? 0.2 : 0))); // B retires on the 45th
    }

    [Theory]
    [InlineData(null)]
    [InlineData(24)]
    public void A_fixed_share_beside_a_remainder_ends_when_its_class_retires(int? through)
    {
        // A opens the 18th date with a balance and retires on it: that date is paid, the 19th is not.
        Balances(17)["A"].Should().BeGreaterThan(0);
        Balances(18)["A"].Should().Be(0);
        foreach (var order in new[] { StepAfterInterest, StepLast })
        {
            var request = Request(Fixed("A", 6.5, through), Rest());
            request.Deal.UnifiedWaterfall!.ExecutionOrder = order;
            Check(Ok(request), i => Split(i, ("A", i < 18 ? 0.065 : 0)));
        }

        // The same beside a share paid after the date's payments.
        Check(Ok(Request(Fixed("A", 6.5, through), Ratio("C", 50, "after"), Rest())),
            i => Split(i, ("A", i < 18 ? 0.065 : 0), ("C", 0.5 * Fraction("C", i + 1))));
    }

    [Fact]
    public void A_fixed_share_of_an_interest_only_class_beside_a_remainder_is_paid_to_the_end()
    {
        // The remainder is C's here. The IO's notional is not principal of its own.
        var request = Request(Fixed("IO", 25), Fixed("A", 10), Rest("C"));
        var cf = Ok(request).TrancheCashflows;
        for (var i = 0; i < Periods; i++)
        {
            var a = i < 18 ? 0.1 : 0;
            cf["IO"][i].PrepaymentPenalty.Should().BeApproximately(Penalty(i) * 0.25, 1e-6, $"period {i + 1}");
            cf["A"][i].PrepaymentPenalty.Should().BeApproximately(Penalty(i) * a, 1e-6, $"period {i + 1}");
            cf["C"][i].PrepaymentPenalty.Should().BeApproximately(Penalty(i) * (0.75 - a), 1e-6, $"period {i + 1}");
        }
    }

    [Fact]
    public void With_no_remainder_a_fixed_share_is_paid_after_its_class_retires()
    {
        Check(Ok(Request(Fixed("A", 30), Fixed("IO", 70))), i => Split(i, ("A", 0.3)));
    }

    [Fact]
    public void A_shared_class_retired_by_the_first_group_on_a_date_is_still_paid_by_the_second()
    {
        // Both groups pay C first, a payment each a date: of its 15, group 1 pays the last on the 8th date.
        var request = TwoGroups(Fixed("C", 20), Rest("IO2"));
        request.Deal.Tranches.RemoveAll(t => t.TrancheName == "C2");
        request.Deal.Tranches.Single(t => t.TrancheName == "C").OriginalBalance = 15 * Pool / Periods;
        request.Deal.UnifiedWaterfall!.Steps = Steps("C", "A", "B", "IO", Fixed("IO", 100));
        var group = request.Deal.UnifiedWaterfall.Groups![0];
        group.Steps = Steps("C", "A2", "B2", "IO2", Fixed("C", 20), Rest("IO2"));
        group.SharesClasses = true;
        var cf = Ok(request).TrancheCashflows;
        cf["C"][6].Balance.Should().BeApproximately(Pool / Periods, 1);
        cf["C"][7].Balance.Should().BeApproximately(0, 0.01);
        for (var i = 0; i < 12; i++)
            cf["IO2"][i].PrepaymentPenalty.Should()
                .BeApproximately(Penalty(i) * (i < 8 ? 0.8 : 1), 1e-6, $"period {i + 1}");
    }

    [Fact]
    public void Shares_over_the_penalties_are_met_in_the_order_stated()
    {
        // 180% of B's fraction passes 100% of the penalties while B is most of what is left.
        var over = Enumerable.Range(0, Periods).Count(i => 1.8 * Fraction("B", i) > 1);
        over.Should().BeInRange(10, Periods - 10);
        Check(Ok(Request(Ratio("B", 180, "before"), Ratio("C", 100, "before"), Rest())), i =>
        {
            var b = Math.Min(1.8 * Fraction("B", i), 1);
            return Split(i, ("B", b), ("C", Math.Min(Fraction("C", i), 1 - b)));
        });
        Check(Ok(Request(Ratio("C", 100, "before"), Rest(), Ratio("B", 180, "before"))), i =>
        {
            var c = Fraction("C", i);
            return Split(i, ("C", c), ("B", Math.Min(1.8 * Fraction("B", i), 1 - c)));
        });
    }

    [Fact]
    public void When_every_class_of_the_ratio_is_retired_the_remainder_takes_it_all()
    {
        // A and B are both gone after the 45th payment: nothing over nothing.
        var cf = Ok(Request(Ratio("A", 100, "after", null, "A", "B"), Ratio("B", 100, "after", null, "A", "B"),
            Rest()));
        Check(cf, i => Split(i, ("A", Fraction("A", i + 1, "A", "B")), ("B", Fraction("B", i + 1, "A", "B"))));
        cf.TrancheCashflows["IO"][50].PrepaymentPenalty.Should().BeApproximately(Penalty(50), 1e-6);
    }

    [Fact]
    public void On_a_redemption_date_balances_after_payments_are_nil_and_before_are_not()
    {
        WaterfallRequest Called(string balances)
        {
            var request = Request(Ratio("B", 60, balances), Rest());
            request.Deal.Triggers = new List<TriggerDto>
            {
                new()
                {
                    TriggerName = "CALL", TriggerType = "DATE_TERMINATION", IsMandatory = true, GroupNum = "1",
                    TriggerParam = FirstPayDate.AddMonths(9).ToString("yyyy-MM-dd")
                }
            };
            return request;
        }

        var after = Ok(Called("after"));
        after.TrancheCashflows["B"].Should().HaveCount(10);
        after.TrancheCashflows["B"][9].Balance.Should().BeApproximately(0, 0.01);
        Check(after, i => Split(i, ("B", i < 9 ? 0.6 * Fraction("B", i + 1) : 0)), 10);
        Check(Ok(Called("before")), i => Split(i, ("B", 0.6 * Fraction("B", i))), 10);
    }

    [Fact]
    public void The_shares_change_no_other_amount_and_the_ledger_balances()
    {
        var plain = Request();
        plain.Deal.UnifiedWaterfall!.ExecutionOrder = StepLast.Take(5).ToList();
        plain.CollateralCashflows.ForEach(p => p.PrepaymentPenalty = 0);
        var without = Ok(plain).TrancheCashflows;
        var request = Request(Ratio("B", 60, "after", 24), Rest());
        request.ReportCashLedger = true;
        var response = Ok(request);
        foreach (var name in new[] { "A", "B", "C", "IO" })
            for (var i = 0; i < Periods; i++)
            {
                var row = response.TrancheCashflows[name][i];
                (row.Interest - row.PrepaymentPenalty).Should().BeApproximately(without[name][i].Interest, 1e-6);
                row.Balance.Should().Be(without[name][i].Balance);
            }

        var step = response.CashLedger!.Steps.Single(s => s.Step == "PREPAYMENT_PENALTY");
        step.Paid.Should().BeApproximately(Enumerable.Range(0, Periods).Sum(Penalty), 1e-3);
        step.Periods.Should().Be(Periods);
        step.PeriodsOff.Should().Be(0);
    }

    [Fact]
    public void All_to_the_remaining_class_is_the_same_run_as_a_fixed_100()
    {
        var remaining = Ok(Request(Rest())).TrancheCashflows;
        var fixedShare = Ok(Request(Fixed("IO", 100))).TrancheCashflows;
        JsonSerializer.Serialize(remaining, ApiJson.Options).Should()
            .Be(JsonSerializer.Serialize(fixedShare, ApiJson.Options));
    }

    [Theory]
    [InlineData("before", 0)]
    [InlineData("after", 1)]
    public void An_interest_only_class_is_paid_by_the_balances_of_the_classes_it_strips(string balances, int paid)
    {
        // The IO by A's and C's balances, and the rest to B.
        var cf = Ok(Request(RatioOf("IO", new[] { "A", "C" }, balances, 80), Rest("B"))).TrancheCashflows;
        for (var i = 0; i < Periods; i++)
        {
            var share = 0.8 * (Fraction("A", i + paid) + Fraction("C", i + paid));
            if (i + paid == Periods)
                share = 0;
            cf["IO"][i].PrepaymentPenalty.Should().BeApproximately(Penalty(i) * share, 1e-4, $"period {i + 1}");
            cf["B"][i].PrepaymentPenalty.Should().BeApproximately(Penalty(i) * (1 - share), 1e-4, $"period {i + 1}");
        }
    }

    [Fact]
    public void Naming_the_paid_class_as_the_numerator_is_the_same_run_as_leaving_it_out()
    {
        var named = Ok(Request(RatioOf("B", new[] { "B" }), Rest())).TrancheCashflows;
        var absent = Ok(Request(Ratio("B", 100, "before"), Rest())).TrancheCashflows;
        JsonSerializer.Serialize(named, ApiJson.Options).Should()
            .Be(JsonSerializer.Serialize(absent, ApiJson.Options));
    }

    [Fact]
    public void Ratios_that_cover_one_denominator_need_no_remaining_class()
    {
        Check(Ok(Request(RatioOf("A", new[] { "A" }), RatioOf("IO", new[] { "C", "B" }))),
            i => Split(i, ("A", Fraction("A", i))));
    }

    [Fact]
    public void A_penalty_collected_once_every_class_of_the_ratios_is_retired_is_refused()
    {
        var request = Request(RatioOf("B", new[] { "A" }, "before", 100, "A", "B"),
            RatioOf("IO", new[] { "B" }, "before", 100, "A", "B"));
        Refusal(request).Should().Contain("classes that are all retired"); // C is paid 15 more dates
    }

    [Fact]
    public void A_ratio_of_principal_reads_what_the_date_pays_the_classes()
    {
        // Ginnie Mae 2020-091's Group 2: 13.5% by the principal allocated to AJ and to B, to their strips, and the
        // rest to two classes at fixed shares. A is a million larger here, so the 19th payment is part A's, part B's.
        var request = Request(RatioOf("A", new[] { "A" }, "principal", 40), RatioOf("IO", new[] { "B", "C" }, "principal", 40),
            Fixed("C", 60));
        request.Deal.Tranches[0].OriginalBalance += 1_000_000;
        request.Deal.Tranches[1].OriginalBalance -= 1_000_000;
        double Paid(int i) => i < 18 ? 1 : i == 18 ? 1_000_000 / (Pool / Periods) : 0;
        Check(Ok(request), i => Split(i, ("A", 0.4 * Paid(i)), ("C", 0.6)));
    }

    /// <summary>The request with its collateral in two subgroups: 1A is a quarter of it and 1B the rest.</summary>
    private static WaterfallRequest BySubgroup(params PrepaymentPenaltyShareDto[] shares)
    {
        var request = Request(shares);
        request.CollateralCashflows = new[] { ("1A", 0.25), ("1B", 0.75) }.SelectMany(s => Collateral("1").Select(r =>
        {
            r.Subgroup = s.Item1;
            r.BeginBalance *= s.Item2;
            r.Balance *= s.Item2;
            r.ScheduledPrincipal *= s.Item2;
            r.UnscheduledPrincipal *= s.Item2;
            r.Interest *= s.Item2;
            r.NetInterest *= s.Item2;
            r.PrepaymentPenalty *= s.Item2;
            return r;
        })).ToList();
        return request;
    }

    private static PrepaymentPenaltyShareDto Of(string subgroup, PrepaymentPenaltyShareDto share)
    {
        share.Subgroup = subgroup;
        return share;
    }

    [Fact]
    public void Each_subgroups_penalties_are_paid_by_its_own_shares()
    {
        // Ginnie Mae 2026-011: "in respect of Subgroup 1A to Class AI and in respect of Subgroup 1B to Class BI".
        Check(Ok(BySubgroup(Of("1A", Fixed("C", 100)), Of("1B", Fixed("IO", 100)))), i => Split(i, ("C", 0.25)));
        // One class in both, and a subgroup's own ratio and remainder.
        Check(Ok(BySubgroup(Of("1A", Fixed("IO", 100)), Of("1B", Ratio("B", 60, "before")), Of("1B", Rest()))),
            i => Split(i, ("B", 0.75 * 0.6 * Fraction("B", i))));
    }

    [Fact]
    public void A_misstated_subgroup_of_the_penalties_is_refused()
    {
        Refusal(BySubgroup(Of("1A", Fixed("C", 100)), Fixed("IO", 100)))
            .Should().Contain("State the subgroup of every share, or of none");
        Refusal(BySubgroup(Of("1A", Fixed("C", 100)))).Should().Contain("State the shares of every subgroup");
        Refusal(BySubgroup(Of("1A", Fixed("C", 100)), Of("1Z", Fixed("IO", 100))))
            .Should().Contain("group 1's collateral states no such subgroup");
        Refusal(BySubgroup(Of("1A", Fixed("C", 60)), Of("1B", Fixed("IO", 100)))).Should().Contain("total 60%");
        Refusal(Request(Of("1A", Fixed("IO", 100)))).Should().Contain("states no such subgroup");
    }

    /// <summary>A and its MX classes: AH at a lower coupon, and AI, the interest-only strip of the rest.</summary>
    private static WaterfallRequest Exchanged(string? ah, string? ai, params PrepaymentPenaltyShareDto[] shares)
    {
        var request = Request(shares);
        foreach (var (name, type, coupon) in new[] { ("AH", "PI", 3.0), ("AI", "IO", 1.5) })
        {
            var mx = Class(name, A, 9, type, coupon);
            mx.TrancheType = "Exchanged";
            mx.NotionalReference = type == "IO" ? "A" : null;
            request.Deal.Tranches.Add(mx);
        }

        request.Deal.ExchangeShares = new[] { ("AH", ah), ("AI", ai) }.Select(x => new ExchangeShareDto
        {
            ExchangeTranche = x.Item1, PrepaymentPenalties = x.Item2,
            Shares = new List<ExShareDto> { new() { TrancheName = "A", ShareAmount = A } }
        }).ToList();
        return request;
    }

    [Fact]
    public void An_exchange_class_can_be_passed_the_penalties_by_balance_and_its_strip_none()
    {
        foreach (var share in new[] { Ratio("A", 100, "before"), Ratio("A", 100, "after"), Fixed("A", 40) })
        {
            var stated = Ok(Exchanged("byBalance", "none", share, Rest())).TrancheCashflows;
            var absent = Ok(Exchanged(null, null, share, Rest())).TrancheCashflows;
            for (var i = 0; i < 18; i++)
            {
                var label = $"period {i + 1}";
                var a = stated["A"][i];
                stated["AH"][i].PrepaymentPenalty.Should().BeApproximately(a.PrepaymentPenalty, 1e-6, label);
                stated["AI"][i].PrepaymentPenalty.Should().Be(0, label);
                // The coupons split only the rest of A's interest, 3.0 and 1.5 of its 4.5.
                var coupon = a.Interest - a.PrepaymentPenalty;
                (stated["AH"][i].Interest - stated["AH"][i].PrepaymentPenalty).Should()
                    .BeApproximately(coupon * 2 / 3, 1e-6, label);
                stated["AI"][i].Interest.Should().BeApproximately(coupon / 3, 1e-6, label);
                // Unstated, the penalties go as the interest does.
                absent["AH"][i].PrepaymentPenalty.Should().BeApproximately(a.PrepaymentPenalty * 2 / 3, 1e-6, label);
                absent["AI"][i].PrepaymentPenalty.Should().BeApproximately(a.PrepaymentPenalty / 3, 1e-6, label);
            }
        }
    }

    [Theory]
    [InlineData("pro rata", null, "'AH' states prepaymentPenalties 'pro rata'")]
    [InlineData(null, "byBalance", "'AI' states prepaymentPenalties \"byBalance\"")]
    public void A_misstated_exchange_penalty_basis_is_refused(string? ah, string? ai, string says)
    {
        Refusal(Exchanged(ah, ai, Fixed("A", 40), Rest())).Should().Contain(says);
    }

    [Fact]
    public void An_exchange_penalty_basis_on_another_balance_or_on_several_classes_is_refused()
    {
        var smaller = Exchanged("byBalance", null, Fixed("A", 40), Rest());
        smaller.Deal.ExchangeShares![0].Shares[0].ShareAmount = A / 2;
        Refusal(smaller).Should().Contain("same balance as the part of 'A'");
        var several = Exchanged("none", null, Fixed("A", 40), Rest());
        several.Deal.ExchangeShares![0].Shares.Add(new ExShareDto { TrancheName = "B", ShareAmount = B });
        Refusal(several).Should().Contain("'AH' states prepaymentPenalties and is exchanged for 2 classes");
    }

    [Fact]
    public void Periods_are_counted_from_the_class_first_date_not_from_the_run()
    {
        // The run opens on the class's 9th Distribution Date: four of the first twelve are left.
        var request = Request(Fixed("B", 40, 12), Rest());
        request.Deal.Tranches.ForEach(t => t.FirstPayDate = FirstPayDate.AddMonths(-8));
        Check(Ok(request), i => Split(i, ("B", i < 4 ? 0.4 : 0)));
    }

    [Fact]
    public void A_quarterly_deal_counts_its_own_Distribution_Dates()
    {
        var request = Request(Fixed("B", 40, 2), Rest());
        request.Deal.Tranches.ForEach(t => t.PayFrequency = 4);
        var cf = Ok(request).TrancheCashflows;
        // The first date pays one month's penalties, each later one three months'.
        var paid = cf["B"].Where(r => r.PrepaymentPenalty > 0).ToList();
        paid.Select(r => r.CashflowDate).Should().Equal(FirstPayDate, FirstPayDate.AddMonths(3));
        paid[0].PrepaymentPenalty.Should().BeApproximately(0.4 * Penalty(0), 1e-6);
        paid[1].PrepaymentPenalty.Should().BeApproximately(0.4 * (Penalty(1) + Penalty(2) + Penalty(3)), 1e-6);
    }

    private static WaterfallRequest TwoGroups(params PrepaymentPenaltyShareDto[] second)
    {
        var request = Request(Ratio("B", 60, "after"), Rest());
        request.Deal.Tranches.AddRange(new[]
            { Class("A2", A, 4), Class("B2", B, 5), Class("C2", C, 6), Class("IO2", Pool, 7, "IO", 0.5) });
        request.Deal.UnifiedWaterfall!.Groups = new List<GroupWaterfallDto>
            { new() { GroupNum = "2", Steps = Steps("A2", "B2", "C2", "IO2", second) } };
        request.CollateralCashflows.AddRange(Collateral("2"));
        return request;
    }

    [Fact]
    public void Each_collateral_group_reads_its_own_classes_and_its_own_first_date()
    {
        // Group 1 starts a month after group 2, so each group's 6th date is in another month.
        var request = TwoGroups(Ratio("C2", 150, "before", 6, "A2", "B2", "C2"), Rest("IO2"));
        request.Deal.UnifiedWaterfall!.Steps[^1].Shares![0].ThroughPeriod = 6;
        foreach (var t in request.Deal.Tranches.Where(t => !t.TrancheName.EndsWith('2')))
            t.FirstPayDate = null;
        request.Deal.GroupFirstPayDates = new Dictionary<string, DateTime>
            { ["1"] = FirstPayDate.AddMonths(1), ["2"] = FirstPayDate };
        var cf = Ok(request).TrancheCashflows;
        for (var i = 0; i < 12; i++)
        {
            var label = $"period {i + 1}";
            cf["B"][i].CashflowDate.Should().Be(FirstPayDate.AddMonths(i + 1), label);
            cf["B"][i].PrepaymentPenalty.Should()
                .BeApproximately(i < 6 ? Penalty(i) * 0.6 * Fraction("B", i + 1) : 0, 1e-4, label);
            cf["C2"][i].PrepaymentPenalty.Should()
                .BeApproximately(i < 6 ? Penalty(i) * 1.5 * Fraction("C", i) : 0, 1e-4, label);
        }
    }

    [Fact]
    public void The_command_line_runner_pays_the_same_shares_as_the_API()
    {
        var shares = new[] { Ratio("B", 60, "after", 24), Fixed("A", 10, 12), Rest() };
        var asset = new Asset
        {
            AssetName = "L1", AssetId = "L1", InterestRateType = InterestRateType.FRM,
            OriginalDate = FirstPayDate.AddMonths(-1), OriginalBalance = Pool, CurrentBalance = Pool,
            BalanceAtIssuance = Pool, OriginalInterestRate = Wac, CurrentInterestRate = Wac,
            OriginalAmortizationTerm = 120, GroupNum = "1",
            PrepaymentPenalties = new List<PrepaymentPenaltyStep> { new(FirstPayDate.AddYears(-1), 5) }
        };
        var result = new WaterfallRunner().Run(new DealModelFile { Deal = Request(shares).Deal },
            new List<IAsset> { asset }, FirstPayDate, 10, 0, 0, 0);
        var cf = result.TrancheCashflows;
        var pool = result.CollateralCashflows!.PeriodCashflows.OrderBy(p => p.CashflowDate).ToList();

        for (var i = 0; i < 30; i++)
        {
            var label = $"period {i + 1}";
            var collected = pool[i].PrepaymentPenalty;
            collected.Should().BeGreaterThan(0, label);
            var paid = Pool - pool[i].Balance;
            var balanceB = B - Math.Clamp(paid - A, 0, B);
            var b = i < 24 ? 0.6 * balanceB / pool[i].Balance : 0;
            var a = i < 12 ? 0.1 : 0;
            cf["B"][i].PrepaymentPenalty.Should().BeApproximately(collected * b, 1e-3, label);
            cf["A"][i].PrepaymentPenalty.Should().BeApproximately(collected * a, 1e-3, label);
            cf["IO"][i].PrepaymentPenalty.Should().BeApproximately(collected * (1 - a - b), 1e-3, label);
        }

        var undated = Request(shares).Deal;
        undated.Tranches[1].FirstPayDate = null;
        var act = () => new WaterfallRunner().Run(new DealModelFile { Deal = undated }, new List<IAsset> { asset },
            FirstPayDate.AddMonths(-1), 10, 0, 0, 0);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'B'*firstPayDate*");
    }

    [Fact]
    public void The_fields_are_read_from_json_and_a_misspelt_ratio_field_is_refused()
    {
        const string json = """
            { "tranche": "B", "throughPeriod": 24,
              "ratio": { "multiplierPct": 180, "classes": ["A", "B"], "balances": "after" } }
            """;
        var share = JsonSerializer.Deserialize<PrepaymentPenaltyShareDto>(json, ApiJson.Options)!;
        share.Should().BeEquivalentTo(Ratio("B", 180, "after", 24, "A", "B"));
        var act = () => JsonSerializer.Deserialize<PrepaymentPenaltyShareDto>(
            json.Replace("multiplierPct", "multiplier"), ApiJson.Options);
        act.Should().Throw<JsonException>();
    }

    public static IEnumerable<object[]> Refused()
    {
        object[] Case(string says, params PrepaymentPenaltyShareDto[] shares) => new object[] { says, shares };
        yield return Case("'B') states more than one of", new PrepaymentPenaltyShareDto
            { Tranche = "B", Pct = 10, Remaining = true }, Rest());
        var both = Ratio("B", 60, "after");
        both.Pct = 60;
        yield return Case("'B') states more than one of", both, Rest());
        yield return Case("('B') is 0%", new PrepaymentPenaltyShareDto { Tranche = "B" }, Rest());
        yield return Case("('B') states a ratio on balances ''", Ratio("B", 60, null), Rest());
        yield return Case("('B') states a ratio on balances 'during'", Ratio("B", 60, "during"), Rest());
        yield return Case("('B') states a ratio with multiplierPct 0", Ratio("B", 0, "after"), Rest());
        yield return Case("('B') states a ratio with multiplierPct unstated", new PrepaymentPenaltyShareDto
        {
            Tranche = "B", Ratio = new PrepaymentPenaltyRatioDto { Classes = new() { "B" }, Balances = "after" }
        }, Rest());
        yield return Case("('B') states a ratio with no classes", new PrepaymentPenaltyShareDto
        {
            Tranche = "B", Ratio = new PrepaymentPenaltyRatioDto { MultiplierPct = 60, Balances = "after" }
        }, Rest());
        yield return Case("('B') states throughPeriod 0", Fixed("B", 10, 0), Rest());
        yield return Case("('IO') takes the remaining penalties and states throughPeriod 5", Fixed("B", 10),
            new PrepaymentPenaltyShareDto { Tranche = "IO", Remaining = true, ThroughPeriod = 5 });
        yield return Case("'IO' and 'C' each take the remaining", Fixed("B", 10), Rest(), Rest("C"));
        yield return Case("share of 'B' changes from date to date", Ratio("B", 60, "after"), Fixed("IO", 40));
        yield return Case("share of 'B' changes from date to date", Fixed("B", 60, 12), Fixed("IO", 40));
        yield return Case("'A', 'B' total 110%", Fixed("A", 60, 12), Fixed("B", 50), Rest());
        yield return Case("'B' is named by two", Fixed("B", 60), Ratio("B", 60, "after"), Rest());
        yield return Case("does not name 'B' among", Ratio("B", 60, "after", null, "A", "C"), Rest());
        yield return Case("'B's prepayment penalty share names a class twice",
            Ratio("B", 60, "after", null, "A", "B", "A"), Rest());
        yield return Case("names 'X', a class this deal does not carry", Ratio("B", 60, "after", null, "B", "X"),
            Rest());
        yield return Case("names 'IO', which is not a class with a principal balance",
            Ratio("B", 60, "after", null, "B", "IO"), Rest());
        yield return Case("names 'X', a class this deal does not carry", Fixed("B", 60), Rest("X"));
        yield return Case("('IO') states a ratio 'of' no classes", RatioOf("IO", new string[0]), Rest("C"));
        yield return Case("does not name 'C' among", RatioOf("IO", new[] { "C" }, "before", 100, "A", "B"), Rest("C"));
        yield return Case("names a class twice", RatioOf("IO", new[] { "A", "A" }), Rest("C"));
        // Neither covers its denominator once: C's part, then A's twice, then balances after payments.
        yield return Case("changes from date to date", RatioOf("A", new[] { "A" }), RatioOf("IO", new[] { "B" }));
        yield return Case("changes from date to date", RatioOf("A", new[] { "A" }),
            RatioOf("IO", new[] { "A", "B", "C" }));
        yield return Case("changes from date to date", RatioOf("A", new[] { "A" }, "after"),
            RatioOf("IO", new[] { "B", "C" }, "after"));
        yield return Case("total 90%, not 100%", Fixed("B", 50), Fixed("IO", 40));
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_misstated_share_is_refused(string says, PrepaymentPenaltyShareDto[] shares)
    {
        Refusal(Request(shares)).Should().Contain(says);
    }

    [Fact]
    public void A_dated_share_of_a_class_with_no_first_date_is_refused()
    {
        var request = Request(Fixed("B", 40, 12), Rest());
        request.Deal.Tranches[1].FirstPayDate = null;
        Refusal(request).Should().Contain("'B'").And.Contain("firstPayDate");
    }

    [Fact]
    public void A_ratio_on_a_class_two_groups_pay_or_on_another_groups_class_is_refused()
    {
        var shared = TwoGroups(Fixed("IO2", 100));
        shared.Deal.UnifiedWaterfall!.Groups![0].Steps = Steps("A2", "B2", "C", "IO2", Fixed("IO2", 100));
        shared.Deal.UnifiedWaterfall.Groups[0].SharesClasses = true;
        shared.Deal.Tranches.RemoveAll(t => t.TrancheName == "C2");
        Refusal(shared).Should().Contain("names 'C', a class several collateral groups pay");

        Refusal(TwoGroups(Ratio("B2", 60, "before", null, "B2", "A"), Rest("IO2")))
            .Should().Contain("names 'A', a class this deal does not carry in group '2'");
    }
}

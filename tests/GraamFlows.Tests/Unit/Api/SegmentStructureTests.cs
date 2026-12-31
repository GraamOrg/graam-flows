using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A SEGMENT: a part of some classes' principal the order pays by name, with a balance of its own, whose
///     payments go on to those classes by an order of their own ("payments allocated to Segment 1 and Segment 2 will
///     be aggregated and ... allocated in the following order of priority: 1. To X, until retired 2. To Y"). The
///     deals here are synthetic. These tests drive the DTO -> controller -> engine path.
/// </summary>
public class SegmentStructureTests
{
    private static readonly DateTime FirstPayDate = new(2026, 10, 16);
    private const double Pool = 1_000_000;

    private static TrancheDto Class(string name, double balance, int order) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = 4.0, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360"
    };

    private static PayableStructureDto Single(string t) => new() { Type = "SINGLE", Tranche = t };

    private static PayableStructureDto Seq(params PayableStructureDto[] children) =>
        new() { Type = "SEQ", Children = children.ToList() };

    private static PayableStructureDto Spac(string variable, PayableStructureDto child) =>
        new() { Type = "SPAC", ScheduleVariable = variable, Children = new List<PayableStructureDto> { child } };

    private static PayableStructureDto Split(double[] shares, params PayableStructureDto[] legs) =>
        new() { Type = "SPLIT", Shares = shares.ToList(), Children = legs.ToList() };

    private static WaterfallRequest Request((string Name, double Balance)[] classes, PayableStructureDto principal,
        params (string Name, double Value)[] holds) => new()
    {
        ProjectionDate = FirstPayDate.AddMonths(-1),
        CollateralCashflows = Collateral(),
        Deal = new DealDto
        {
            DealName = "SEGMENT_TEST",
            WaterfallType = "ComposableStructure",
            InterestTreatment = "Guaranteed",
            Tranches = classes.Select((c, i) => Class(c.Name, c.Balance, i)).ToList(),
            ScheduledVariables = holds.Select(h => new ScheduledVariableDto
            {
                VariableName = h.Name, BeginDate = FirstPayDate.AddMonths(-1), EndDate = new DateTime(2100, 1, 16),
                Value = h.Value
            }).ToList(),
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = new List<string>
                    { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" },
                Steps = new List<WaterfallStepDto>
                {
                    new() { Type = "INTEREST", Structure = new PayableStructureDto { Type = "SEQ", Tranches = classes.Select(c => c.Name).ToList() } },
                    new() { Type = "PRINCIPAL", Source = "scheduled", Default = principal },
                    new() { Type = "PRINCIPAL", Source = "unscheduled", Default = principal },
                    new() { Type = "PRINCIPAL", Source = "recovery", Default = principal },
                    new() { Type = "WRITEDOWN", Structure = new PayableStructureDto { Type = "SEQ", Tranches = classes.Select(c => c.Name).Reverse().ToList() } }
                }
            }
        }
    };

    /// <summary>2%/month scheduled + 3%/month prepaid, to zero.</summary>
    private static List<PeriodCashflowDto> Collateral()
    {
        var periods = new List<PeriodCashflowDto>();
        var balance = Pool;
        for (var i = 0; i < 240 && balance > 1.0; i++)
        {
            var sched = i == 239 ? balance : balance * 0.02;
            var unsched = i == 239 ? 0.0 : balance * 0.03;
            periods.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = FirstPayDate.AddMonths(i), GroupNum = "1",
                BeginBalance = balance, Balance = balance - sched - unsched, ScheduledPrincipal = sched,
                UnscheduledPrincipal = unsched, Interest = balance * 5.0 / 1200, NetInterest = balance * 5.0 / 1200, Wac = 5.0
            });
            balance -= sched + unsched;
        }

        return periods;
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
        var bad = Run(request).Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        return System.Text.Json.JsonSerializer.Serialize(bad.Value);
    }

    private static double Principal(TrancheCashflowDto r) => r.ScheduledPrincipal + r.UnscheduledPrincipal;

    private static PayableStructureDto Segment(string? name, double? balance, params PayableStructureDto[] order) =>
        new() { Type = "SEGMENT", Segment = name, SegmentBalance = balance, Children = order.ToList() };

    private static double Paid(PeriodCashflowDto r) => r.ScheduledPrincipal + r.UnscheduledPrincipal;

    // Segments 1 ($200,000) and 2 ($300,000) hold X ($400,000) and Y ($100,000); A is a class of its own.
    private const double S1 = 200_000, S2 = 300_000, A = 500_000, X = 400_000, Y = 100_000;
    private static readonly (string, double)[] Classes = { ("A", A), ("X", X), ("Y", Y) };
    private static PayableStructureDto Order() => Seq(Single("X"), Single("Y"));

    [Fact]
    public void Each_segment_is_paid_from_its_own_balance_and_their_sum_by_the_classes_order()
    {
        // "1. To Segment 1. 2. Pro rata, to A and Segment 2": A waits for Segment 1 alone, though X, which its
        // payments go to, still has a balance; and A and Segment 2 share by the segment's balance, not X and Y's.
        var cf = Ok(Request(Classes, Seq(Segment("1", S1, Order()),
            new PayableStructureDto { Type = "PRORATA", Children = new() { Single("A"), Segment("2", S2, Order()) } })));

        double pool = 0;
        var rows = Collateral();
        for (var i = 0; i < rows.Count; i++)
        {
            pool += Paid(rows[i]);
            var toA = Math.Max(pool - S1, 0) * A / (A + S2);
            var toSegments = pool - toA;
            cf["A"][i].Balance.Should().BeApproximately(A - toA, 0.01, $"period {i + 1}");
            cf["X"][i].Balance.Should().BeApproximately(Math.Max(X - toSegments, 0), 0.01, $"period {i + 1}");
            cf["Y"][i].Balance.Should().BeApproximately(Math.Min(Y, X + Y - toSegments), 0.01, $"period {i + 1}");
        }

        cf.Values.SelectMany(r => r).Sum(Principal).Should().BeApproximately(Pool, 1e-3);
    }

    [Fact]
    public void A_schedule_over_segments_counts_the_segments_balances_and_a_segment_paid_again_later_is_the_same_one()
    {
        // "1. To Segments 1 and 2, in that order, to their Aggregate Scheduled Balance. 2. To A. 3. To Segments 1 and 2".
        var segments = Seq(Segment("1", S1, Order()), Segment("2", S2, Order()));
        var request = Request(Classes, new PayableStructureDto
            { Type = "PAC", ScheduleVariable = "SEG_SCHED", Senior = segments, Support = Single("A") });
        var rows = Collateral();
        double Scheduled(int i) => Math.Max(S1 + S2 - 10_000.0 * (i + 1), 0);
        request.Deal!.ScheduledVariables!.AddRange(rows.Select((r, i) => new ScheduledVariableDto
        {
            VariableName = "SEG_SCHED", BeginDate = r.CashflowDate,
            EndDate = i + 1 < rows.Count ? rows[i + 1].CashflowDate.AddDays(-1) : new DateTime(2100, 1, 16), Value = Scheduled(i)
        }));

        var cf = Ok(request);
        var aRetires = cf["A"].FindIndex(r => r.Balance < 0.01);
        aRetires.Should().BeGreaterThan(5);
        var expected = S1 + S2;
        for (var i = 0; i < aRetires; i++)
        {
            // Paid to the schedule, or by all the month's principal where that does not reach it.
            expected = Math.Max(Scheduled(i), expected - Paid(rows[i]));
            (cf["X"][i].Balance + cf["Y"][i].Balance).Should().BeApproximately(expected, 0.01, $"period {i + 1}");
        }

        cf.Values.SelectMany(r => r).Sum(Principal).Should().BeApproximately(Pool, 1e-3);
    }

    [Fact]
    public void A_second_run_of_the_same_deal_opens_every_segment_at_its_stated_balance()
    {
        WaterfallRequest Deal() => Request(Classes, Seq(Segment("1", S1, Order()), Single("A"), Segment("2", S2, Order())));
        var (first, second) = (Ok(Deal()), Ok(Deal()));
        foreach (var name in new[] { "A", "X", "Y" })
            second[name].Select(r => r.Balance).Should().Equal(first[name].Select(r => r.Balance));
    }

    private static WaterfallRequest WithNotional(string reference)
    {
        var request = Request(Classes, Seq(Segment("1", S1, Order()),
            new PayableStructureDto { Type = "PRORATA", Children = new() { Single("A"), Segment("2", S2, Order()) } }));
        var io = Class("IO", S2 / 10, 3);
        (io.CashflowType, io.PayFrom, io.NotionalReference) = ("IO", "Notional", reference);
        request.Deal!.Tranches!.Add(io);
        request.Deal.UnifiedWaterfall!.Steps.Single(s => s.Type == "INTEREST").Structure!.Tranches!.Add("IO");
        return request;
    }

    [Fact]
    public void A_notional_on_a_segment_falls_as_the_segments_balance_does()
    {
        var cf = Ok(WithNotional("SEGMENT_2"));
        var rows = Collateral();
        double pool = 0;
        for (var i = 0; i < cf["IO"].Count; i++)
        {
            pool += Paid(rows[i]);
            var toSegment2 = Math.Max(pool - S1, 0) * S2 / (A + S2);
            cf["IO"][i].Balance.Should().BeApproximately((S2 - toSegment2) / 10, 0.01, $"period {i + 1}");
        }

        Refusal(WithNotional("SEGMENT_9")).Should().Contain("Segment 9");
        Refusal(WithNotional("SEGMENT_1,SEGMENT_2")).Should().Contain("State one Segment alone");
    }

    [Fact]
    public void A_segment_states_its_name_its_balance_and_one_order()
    {
        Refusal(Request(Classes, Seq(Segment(null, S1, Order()), Single("A"), Segment("2", S2, Order()))))
            .Should().Contain("A SEGMENT states its name");
        Refusal(Request(Classes, Seq(Segment("1", null, Order()), Single("A"), Segment("2", S2, Order()))))
            .Should().Contain("its balance");
        Refusal(Request(Classes, Seq(Segment("1", S1, Single("X"), Single("Y")), Single("A"), Segment("2", S2, Order()))))
            .Should().Contain("states 2 children");
        Refusal(Request(Classes, Seq(Segment("1", 0, Order()), Single("A"), Segment("2", S2, Order()))))
            .Should().Contain("state one over 0");
        Refusal(Request(Classes, Seq(Segment("1", S1, Order()), Single("A"), Segment("1", S2, Order()))))
            .Should().Contain("state one balance");
    }
}

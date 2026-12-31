using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A leg paid down to a fixed balance and held there (graam-harmony#6682): SPAC('variable', child). Two
///     shapes the Ginnie Mae supplements print, both synthetic here:
///     <list type="bullet">
///         <item>The held leg directly a SPLIT leg (GNMA 2013-040: "1. Concurrently: a. … to A …; c. … to B, until the
///             Class Principal Balance of B is reduced to $11,000,000; 2. To B, until retired").</item>
///         <item>The held leg the last step of a SEQ inside a SPLIT leg (GNMA 2015-037: "(1) … to X; (2) To C, until
///             the Class Principal Balance of C is reduced to $4,500,000"; then "To C, until retired").</item>
///     </list>
///     Either way the held class is paid down to exactly its hold and never below while the SPLIT's other leg has
///     room: the share it cannot take goes to that leg, and only what neither leg can take goes to the next step.
///     These tests drive the DTO -> controller -> engine path.
/// </summary>
public class SpacHeldLegTests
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
            DealName = "SPAC_TEST",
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

    [Fact]
    public void A_held_split_leg_is_paid_to_its_hold_its_share_then_goes_to_the_other_leg_and_the_next_step_pays_it_last()
    {
        const double a = 600_000, b = 400_000, hold = 300_000;
        var cf = Ok(Request(new[] { ("A", a), ("B", b) },
            Seq(Split(new[] { 60.0, 40.0 }, Single("A"), Spac("B_HELD", Single("B"))), Single("B")),
            ("B_HELD", hold)));

        var (ca, cb) = (cf["A"], cf["B"]);
        var aRetires = ca.FindIndex(r => r.Balance < 0.01);
        aRetires.Should().BeGreaterThan(0);
        var held = cb.FindIndex(r => Math.Abs(r.Balance - hold) < 1e-6);
        held.Should().BeGreaterThan(0).And.BeLessThan(aRetires, "B reaches its hold while A still has room");
        for (var i = 0; i < aRetires; i++)
            cb[i].Balance.Should().BeGreaterThanOrEqualTo(hold - 1e-6, $"period {i + 1}: B is held while A has room");
        // Held, B's 40% goes to the SPLIT's other leg: A is paid the pool's whole principal.
        var pool = Collateral().ToDictionary(r => r.CashflowDate, r => r.ScheduledPrincipal + r.UnscheduledPrincipal);
        for (var i = held + 1; i < aRetires; i++)
        {
            Principal(cb[i]).Should().BeApproximately(0, 1e-6, $"period {i + 1}: B is held");
            Principal(ca[i]).Should().BeApproximately(pool[ca[i].CashflowDate], 1e-4, $"period {i + 1}");
        }

        cb[^1].Balance.Should().BeLessThan(0.01, "step 2 pays B the rest once A is retired");
        cb.Skip(aRetires + 1).Take(3).Should().OnlyContain(r => Principal(r) > 0);
    }

    [Fact]
    public void A_held_last_step_of_a_leg_is_held_and_its_legs_surplus_goes_to_the_other_leg_not_past_the_split()
    {
        // 2015-037's shape: leg one SEQ(X, SPAC(C)), leg two Y; then C until retired. Summed by its leaves, leg
        // one counted C's held $150,000 as room: it took more than it could pay, and the excess went past the
        // SPLIT to step 2, paying C below its hold while Y still had room.
        const double x = 200_000, c = 300_000, y = 500_000, hold = 150_000;
        var cf = Ok(Request(new[] { ("X", x), ("C", c), ("Y", y) },
            Seq(Split(new[] { 70.0, 30.0 }, Seq(Single("X"), Spac("C_HELD", Single("C"))), Single("Y")), Single("C")),
            ("C_HELD", hold)));

        var (cc, cy) = (cf["C"], cf["Y"]);
        var yRetires = cy.FindIndex(r => r.Balance < 0.01);
        yRetires.Should().BeGreaterThan(0);
        for (var i = 0; i < yRetires; i++)
            cc[i].Balance.Should().BeGreaterThanOrEqualTo(hold - 1e-6, $"period {i + 1}: C is held while Y has room");
        cc.Take(yRetires).Should().Contain(r => Math.Abs(r.Balance - hold) < 1e-6, "C is paid down to exactly its hold");
        cc[^1].Balance.Should().BeLessThan(0.01, "step 2 pays C the rest once Y is retired");

        // Every dollar of the pool's principal is paid to a class.
        var paid = cf.Values.SelectMany(r => r).Sum(Principal);
        paid.Should().BeApproximately(Pool, 1e-4);
    }

    [Fact]
    public void A_class_held_in_a_scheduled_leg_and_paid_the_rest_there_counts_once_against_the_schedule()
    {
        // "1. To A and B, until reduced to their Aggregate Scheduled Balance: a. Concurrently, while A is outstanding:
        // 60% to A and 40% to B; b. To B. 2. To S, until retired. 3. To A and B, as in step 1". B is held where A's
        // retirement leaves it, then paid the rest. Its room in both steps was counted against the schedule, B's part
        // above the hold twice, so the leg was paid past the schedule by that much.
        const double a = 240_000, b = 260_000, s = 500_000, hold = 100_000;
        var order = Seq(Split(new[] { 60.0, 40.0 }, Single("A"), Spac("B_HELD", Single("B"))), Single("B"));
        var request = Request(new[] { ("A", a), ("B", b), ("S", s) },
            new PayableStructureDto { Type = "PAC", ScheduleVariable = "AB_SCHED", Senior = order, Support = Single("S") },
            ("B_HELD", hold));
        var dates = Collateral().Select(r => r.CashflowDate).ToList();
        double Scheduled(int i) => Math.Max(a + b - 15_000.0 * (i + 1), 0);
        request.Deal!.ScheduledVariables!.AddRange(dates.Select((d, i) => new ScheduledVariableDto
        {
            VariableName = "AB_SCHED", BeginDate = d, EndDate = i + 1 < dates.Count ? dates[i + 1].AddDays(-1) : new DateTime(2100, 1, 16),
            Value = Scheduled(i)
        }));

        var cf = Ok(request);
        var sRetires = cf["S"].FindIndex(r => r.Balance < 0.01);
        sRetires.Should().BeGreaterThan(5);
        var checkedHeld = 0;
        var expected = a + b;
        var pool = Collateral();
        for (var i = 0; i < sRetires; i++)
        {
            // Paid to the schedule, or by all the month's principal where that does not reach it.
            expected = Math.Max(Scheduled(i), expected - pool[i].ScheduledPrincipal - pool[i].UnscheduledPrincipal);
            (cf["A"][i].Balance + cf["B"][i].Balance).Should().BeApproximately(expected, 0.01, $"period {i + 1}");
            if (cf["A"][i].Balance > 0.01)
                cf["B"][i].Balance.Should().BeApproximately(b - (a - cf["A"][i].Balance) * 40 / 60, 0.01, $"period {i + 1}");
            else
                checkedHeld++;
        }

        checkedHeld.Should().BeGreaterThan(0, "the schedule is still being paid after A retires");
        cf.Values.SelectMany(r => r).Sum(Principal).Should().BeApproximately(Pool, 1e-4);
    }

    [Fact]
    public void A_spac_states_its_variable_and_one_child()
    {
        Refusal(Request(new[] { ("A", 600_000.0), ("B", 400_000.0) },
                Seq(Split(new[] { 60.0, 40.0 }, Single("A"), Spac("", Single("B"))), Single("B"))))
            .Should().Contain("A SPAC structure requires a scheduleVariable");
        var two = Spac("B_HELD", Single("B"));
        two.Children!.Add(Single("A"));
        Refusal(Request(new[] { ("A", 600_000.0), ("B", 400_000.0) },
                Seq(Split(new[] { 60.0, 40.0 }, Single("A"), two), Single("B")), ("B_HELD", 300_000)))
            .Should().Contain("A SPAC structure holds one payable");
    }
}

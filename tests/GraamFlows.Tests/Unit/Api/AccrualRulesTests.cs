using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     An ACCRUAL step with rules (graam-flows#259): the order an Accrual Amount is paid in changes
///     with the period's triggers, as a PRINCIPAL step's does. Each run is checked period by period
///     against the document's rule computed here. All on an invented deal.
/// </summary>
public class AccrualRulesTests
{
    private static readonly DateTime FirstPayDate = new(2026, 10, 16);
    private const double A = 60_000_000, VA = 10_000_000, ZA = 30_000_000, Pool = A + VA + ZA;
    private const double Coupon = 4.5, Wac = 5.5;

    // "the remaining principal balance of the Group Assets, after giving effect to their reduction"
    private const string Assets = "begin_balance - sp - usp - dp";
    private const string OnBalance = Assets + " < 70000000";
    private const string EveryOtherMonth = "curr_month % 2 == 0";

    private static PayableStructureDto Seq(params string[] tranches) => new()
        { Type = "SEQ", Tranches = tranches.ToList() };

    private static WaterfallRuleDto Rule(PayableStructureDto structure, string? pass = null) => new()
    {
        When = pass == null ? null : new RuleConditionDto { Pass = new List<string> { pass } },
        Structure = structure
    };

    private static TrancheDto Class(string name, double balance, int order) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = Coupon, SubordinationOrder = order,
        FirstPayDate = FirstPayDate, PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360"
    };

    private static TriggerDto Trigger(string formula, string group = "1") => new()
    {
        TriggerName = "Below" + group, TriggerType = "FORMULA_CONDITION", TriggerFormula = formula,
        GroupNum = group
    };

    private static List<WaterfallStepDto> Steps(string a, string v, string z, WaterfallStepDto accrual) => new()
    {
        new() { Type = "INTEREST", Structure = Seq(a, v, z) },
        new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq(a, v, z) },
        new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq(a, v, z) },
        new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq(a, v, z) },
        accrual,
        new() { Type = "WRITEDOWN", Structure = Seq(z, v, a) }
    };

    /// <summary>The Z's accrual: to the Z itself while the trigger passes, to VA then the Z while it fails.</summary>
    private static WaterfallStepDto Conditional(string v = "VA", string z = "ZA", string group = "1") => new()
    {
        Type = "ACCRUAL", Tranche = z,
        Rules = new List<WaterfallRuleDto> { Rule(Seq(z), "Below" + group), Rule(Seq(v, z)) }
    };

    private static WaterfallStepDto Unconditional(params string[] order) =>
        new() { Type = "ACCRUAL", Tranche = "ZA", Structure = Seq(order) };

    private static WaterfallRequest Request(WaterfallStepDto accrual, string formula = OnBalance) => new()
    {
        ProjectionDate = FirstPayDate.AddMonths(-1),
        CollateralCashflows = Collateral("1"),
        Deal = new DealDto
        {
            DealName = "ACCRUAL_RULES_TEST",
            WaterfallType = "ComposableStructure",
            InterestTreatment = "Guaranteed",
            Tranches = new List<TrancheDto> { Class("A", A, 0), Class("VA", VA, 1), Class("ZA", ZA, 2) },
            Triggers = new List<TriggerDto> { Trigger(formula) },
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = new List<string>
                {
                    "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "ACCRUAL",
                    "WRITEDOWN"
                },
                Steps = Steps("A", "VA", "ZA", accrual)
            }
        }
    };

    private static List<PeriodCashflowDto> Collateral(string group)
    {
        var periods = new List<PeriodCashflowDto>();
        var balance = Pool;
        for (var i = 0; i < 240 && balance > 1.0; i++)
        {
            var sched = i == 239 ? balance : balance * 0.02;
            var unsched = i == 239 ? 0.0 : balance * 0.01;
            periods.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = FirstPayDate.AddMonths(i), GroupNum = group,
                BeginBalance = balance, Balance = balance - sched - unsched,
                ScheduledPrincipal = sched, UnscheduledPrincipal = unsched,
                Interest = balance * Wac / 1200, NetInterest = balance * Wac / 1200, Wac = Wac
            });
            balance -= sched + unsched;
        }

        return periods;
    }

    private static ActionResult<WaterfallResponse> Run(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);

    private static WaterfallResponse Ok(WaterfallRequest request) =>
        Run(request).Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WaterfallResponse>().Subject;

    private static string Refusal(WaterfallStepDto accrual) =>
        Run(Request(accrual)).Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value!.ToString()!;

    /// <summary>
    ///     The rule, period by period: the pool's principal to A, VA, ZA in order; ZA's coupon added to
    ///     ZA and paid to VA until retired, then ZA, or to ZA alone in a period the condition is met.
    /// </summary>
    private static List<(double A, double VA, double ZA)> Expected(Func<PeriodCashflowDto, bool> met)
    {
        var (a, va, za) = (A, VA, ZA);
        var rows = new List<(double, double, double)>();
        foreach (var p in Collateral("1"))
        {
            var accrual = za * Coupon / 1200;
            var prin = p.ScheduledPrincipal + p.UnscheduledPrincipal;
            var toA = Math.Min(prin, a); a -= toA; prin -= toA;
            var toVa = Math.Min(prin, va); va -= toVa; prin -= toVa;
            za -= Math.Min(prin, za);
            var accToVa = met(p) ? 0.0 : Math.Min(accrual, va);
            va -= accToVa;
            za += accToVa;
            rows.Add((a, va, za));
        }

        return rows;
    }

    private static void Matches(WaterfallResponse run, List<(double A, double VA, double ZA)> expected,
        string a = "A", string v = "VA", string z = "ZA")
    {
        var cf = run.TrancheCashflows;
        for (var i = 0; i < expected.Count; i++)
        {
            var label = $"period {i + 1}";
            cf[a][i].Balance.Should().BeApproximately(expected[i].A, 1.0, label);
            cf[v][i].Balance.Should().BeApproximately(expected[i].VA, 1.0, label);
            cf[z][i].Balance.Should().BeApproximately(expected[i].ZA, 1.0, label);
        }
    }

    [Fact]
    public void The_accrual_is_paid_by_whether_the_assets_are_below_a_balance()
    {
        var expected = Expected(p => p.Balance < 70_000_000);
        // The condition matters: VA is still outstanding when it is first met.
        expected.Zip(Collateral("1")).First(x => x.Second.Balance < 70_000_000).First.VA.Should().BeGreaterThan(0);
        expected.Should().NotBeEquivalentTo(Expected(_ => false));

        Matches(Ok(Request(Conditional())), expected);
    }

    [Fact]
    public void The_order_is_chosen_afresh_each_period()
    {
        Matches(Ok(Request(Conditional(), EveryOtherMonth)), Expected(p => p.CashflowDate.Month % 2 == 0));
    }

    [Theory]
    [InlineData("1 == 1", true)]
    [InlineData("1 == 0", false)]
    public void A_condition_always_or_never_met_pays_as_that_structure_alone_does(string formula, bool met)
    {
        var alone = met ? Unconditional("ZA") : Unconditional("VA", "ZA");

        Ok(Request(Conditional(), formula)).TrancheCashflows.Should()
            .BeEquivalentTo(Ok(Request(alone, formula)).TrancheCashflows);
    }

    [Fact]
    public void Each_collateral_group_follows_its_own_condition()
    {
        var request = Request(Conditional());
        request.CollateralCashflows.AddRange(Collateral("2"));
        request.Deal.Tranches.AddRange(new[] { Class("B", A, 3), Class("VB", VA, 4), Class("ZB", ZA, 5) });
        request.Deal.Triggers!.Add(Trigger(EveryOtherMonth, "2"));
        request.Deal.UnifiedWaterfall!.Groups = new List<GroupWaterfallDto>
        {
            new() { GroupNum = "2", Steps = Steps("B", "VB", "ZB", Conditional("VB", "ZB", "2")) }
        };

        var run = Ok(request);

        Matches(run, Expected(p => p.Balance < 70_000_000));
        Matches(run, Expected(p => p.CashflowDate.Month % 2 == 0), "B", "VB", "ZB");
    }

    [Fact]
    public void Rules_that_cannot_say_where_the_accrual_goes_are_refused()
    {
        WaterfallStepDto With(params WaterfallRuleDto[] rules) =>
            new() { Type = "ACCRUAL", Tranche = "ZA", Rules = rules.ToList() };
        var both = Conditional();
        both.Structure = Seq("VA", "ZA");

        Refusal(both).Should().Contain("ZA").And.Contain("both a structure and rules");
        Refusal(With(Rule(Seq("ZA"), "Below1"))).Should().Contain("ZA").And.Contain("the last");
        Refusal(With(Rule(Seq("VA", "ZA")), Rule(Seq("ZA"), "Below1"))).Should().Contain("the last");
        Refusal(With(Rule(Seq("VA", "ZA")), Rule(Seq("ZA")))).Should().Contain("the last");
        Refusal(With(Rule(Seq(), "Below1"), Rule(Seq("ZA")))).Should().Contain("names no classes");
    }
}

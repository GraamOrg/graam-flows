using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A clean-up call each collateral group states for itself. STACR 2019-FTR3 redeems each Reference
///     Pool's class at 10% of that pool, and the four pools reach it months apart: the first call ended
///     the deal, and every other pool's class lost the rest of its principal. Two synthetic groups of one
///     class each, a million paying 100,000 and 50,000 a month: group 1 is called first.
/// </summary>
public class GroupCleanUpCallTests
{
    private static readonly DateTime First = new(2026, 6, 25), Closing = new(2026, 5, 25);
    private const double Pool = 1_000_000;

    private static PayableStructureDto One(string name) => new() { Type = "SEQ", Tranches = new List<string> { name } };

    private static List<WaterfallStepDto> Steps(string name) => new()
    {
        new() { Type = "INTEREST", Structure = One(name) },
        new() { Type = "PRINCIPAL", Source = "scheduled", Default = One(name) },
        new() { Type = "PRINCIPAL", Source = "unscheduled", Default = One(name) },
        new() { Type = "PRINCIPAL", Source = "recovery", Default = One(name) },
        new() { Type = "WRITEDOWN", Structure = One(name) }
    };

    private static TrancheDto Class(string name, double balance, string type = "Offered") => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = type, CashflowType = "PI",
        ClassReference = name, CouponType = "Fixed", FixedCoupon = 6, SubordinationOrder = 0, FirstPayDate = First,
        FirstSettleDate = Closing, PayFrequency = 12, PayDay = 25, DayCount = "30/360",
        GroupNum = type == "Exchanged" ? "0" : name[1..]
    };

    private static IEnumerable<PeriodCashflowDto> Collateral(string g, double monthly, DateTime? first = null) =>
        Enumerable.Range(0, 24).Select(i => (i, Open: Math.Max(0, Pool - i * monthly)))
            .Where(x => x.Open > 0).Select(x => new PeriodCashflowDto
            {
                Period = x.i + 1, CashflowDate = (first ?? First).AddMonths(x.i), GroupNum = g, BeginBalance = x.Open,
                Balance = Math.Max(0, x.Open - monthly), UnscheduledPrincipal = Math.Min(monthly, x.Open),
                Interest = x.Open * 0.005, NetInterest = x.Open * 0.005, Wac = 6
            });

    // The threshold is a percentage of the DEAL's balance at issuance: 10% of one pool is 5% of it.
    private static TriggerDto Call(string g) => new()
    {
        TriggerName = "CleanUpCall", TriggerType = "COLLATERAL_VALUE", TriggerParam = "5.0001",
        IsMandatory = true, GroupNum = g
    };

    private static WaterfallResponse Run(params TriggerDto[] triggers) => Run(null, triggers);

    private static WaterfallResponse Run(Action<WaterfallRequest>? edit, params TriggerDto[] triggers)
    {
        var request = new WaterfallRequest
        {
            ProjectionDate = Closing, SettleDate = Closing,
            CollateralCashflows = Collateral("1", 100_000).Concat(Collateral("2", 50_000)).ToList(),
            Deal = new DealDto
            {
                DealName = "GROUP_CALL_TEST", WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed", ClosingDate = Closing, BalanceAtIssuance = 2 * Pool,
                Tranches = new List<TrancheDto> { Class("A1", Pool), Class("A2", Pool), Class("AX", 2 * Pool, "Exchanged") },
                ExchangeShares = new List<ExchangeShareDto>
                {
                    new()
                    {
                        ExchangeTranche = "AX",
                        Shares = new List<ExShareDto>
                        {
                            new() { TrancheName = "A1", ShareAmount = Pool }, new() { TrancheName = "A2", ShareAmount = Pool }
                        }
                    }
                },
                Triggers = triggers.ToList(),
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    ExecutionOrder = new List<string>
                    {
                        "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN"
                    },
                    Steps = Steps("A1"),
                    Groups = new List<GroupWaterfallDto> { new() { GroupNum = "2", Steps = Steps("A2") } }
                }
            }
        };
        edit?.Invoke(request);
        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);
        if (result.Result is BadRequestObjectResult bad)
            throw new Xunit.Sdk.XunitException(bad.Value?.ToString());
        return (WaterfallResponse)((OkObjectResult)result.Result!).Value!;
    }

    private static double Principal(WaterfallResponse run, string name) =>
        run.TrancheCashflows[name].Sum(f => f.ScheduledPrincipal + f.UnscheduledPrincipal);

    private static DateTime Last(WaterfallResponse run, string name) =>
        run.TrancheCashflows[name].Where(f => f.ScheduledPrincipal + f.UnscheduledPrincipal > 0.005).Max(f => f.CashflowDate);

    [Fact]
    public void Each_group_is_redeemed_on_its_own_call_and_the_other_runs_on()
    {
        var run = Run(Call("1"), Call("2"));

        Principal(run, "A1").Should().BeApproximately(Pool, 0.01);
        Last(run, "A1").Should().Be(First.AddMonths(8), "900,000 of group 1's million is paid by the ninth Payment Date");
        Principal(run, "A2").Should().BeApproximately(Pool, 0.01);
        Last(run, "A2").Should().Be(First.AddMonths(17));
        run.TrancheCashflows["A2"].Single(f => f.CashflowDate == First.AddMonths(12)).UnscheduledPrincipal
            .Should().BeApproximately(50_000, 0.01, "group 1's redemption does not reach group 2's collateral");
    }

    [Fact]
    public void A_class_exchanged_for_one_of_each_group_is_paid_through_the_last_groups_call()
    {
        var run = Run(Call("1"), Call("2"));

        Principal(run, "AX").Should().BeApproximately(2 * Pool, 0.01);
        Last(run, "AX").Should().Be(First.AddMonths(17));
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(3)]
    public void A_date_only_the_redeemed_group_carries_does_not_end_the_other(int days)
    {
        var run = Run(r => r.CollateralCashflows =
            Collateral("1", 100_000).Concat(Collateral("2", 50_000, First.AddDays(days))).ToList(), Call("1"), Call("2"));

        Principal(run, "A1").Should().BeApproximately(Pool, 0.01);
        Principal(run, "A2").Should().BeApproximately(Pool, 0.01, "group 2's collateral runs on after group 1's call");
    }

    [Fact]
    public void A_group_that_starts_after_the_others_call_is_still_paid()
    {
        var late = First.AddMonths(12);
        var run = Run(r =>
        {
            r.CollateralCashflows = Collateral("1", 100_000).Concat(Collateral("2", 50_000, late)).ToList();
            r.Deal.GroupFirstPayDates = new Dictionary<string, DateTime> { ["1"] = First, ["2"] = late };
            r.Deal.Tranches.RemoveAll(t => t.TrancheName == "AX");
            r.Deal.ExchangeShares = null;
            var a2 = r.Deal.Tranches.Single(t => t.TrancheName == "A2");
            (a2.FirstPayDate, a2.FirstSettleDate) = (late, late.AddMonths(-1));
        }, Call("1"), Call("2"));

        Last(run, "A1").Should().Be(First.AddMonths(8));
        Principal(run, "A2").Should().BeApproximately(Pool, 0.01);
    }

    [Fact]
    public void Groups_that_share_a_class_end_together_on_the_first_call()
    {
        var run = Run(r =>
        {
            var shared = Class("RS", 1000);
            shared.GroupNum = "0";
            r.Deal.Tranches.Add(shared);
            var waterfall = r.Deal.UnifiedWaterfall!;
            waterfall.Steps![0].Structure!.Tranches!.Add("RS");
            waterfall.Groups![0].Steps![0].Structure!.Tranches!.Add("RS");
            waterfall.Groups[0].SharesClasses = true;
        }, Call("1"), Call("2"));

        run.TrancheCashflows["A2"].Max(f => f.CashflowDate).Should().Be(First.AddMonths(8));
    }

    [Fact]
    public void A_mandatory_call_and_an_optional_one_are_not_of_one_kind()
    {
        var optional = Call("2");
        optional.IsMandatory = false;

        Run(Call("1"), optional).TrancheCashflows["A2"].Max(f => f.CashflowDate).Should().Be(First.AddMonths(8));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_call_the_other_group_does_not_state_ends_the_deal(bool otherStatesAnotherKind)
    {
        var other = new TriggerDto
        {
            TriggerName = "OptionalTermination", TriggerType = "DATE_TERMINATION",
            TriggerParam = First.AddMonths(20).ToString("yyyy-MM-dd"), IsMandatory = true, GroupNum = "2"
        };
        var run = otherStatesAnotherKind ? Run(Call("1"), other) : Run(Call("1"));

        run.TrancheCashflows["A2"].Max(f => f.CashflowDate).Should().Be(First.AddMonths(8));
    }
}

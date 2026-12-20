using System.Text.Json;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A group that holds only interest-only classes runs its rules, however its group has no funded
///     class to pay down. A REMIC residual listed in it (a class issued with no balance, as GNMA
///     2024-046 lists R12 and RR in its group 1 beside the group's IO classes) funds nothing, so it
///     does not turn the group into a funded one that has paid off: the run was refused for want of an
///     INTEREST structure the group's steps did state. The deal here is synthetic: group 1 an IO strip
///     on its own pool, group 2 a sequential class on its pool.
/// </summary>
public class InterestOnlyGroupWithResidualTests
{
    private static readonly DateTime FirstPay = new(2026, 10, 20);
    private const double Pool1 = 40_000_000, Pool2 = 60_000_000, Wac = 6.0, IoCoupon = 1.5;

    private static TrancheDto Class(string name, double balance, string group, double? coupon,
        string cashflowType = "PI", int order = 0) => new()
    {
        TrancheName = name, ClassReference = name, OriginalBalance = balance, TrancheType = "Offered",
        CashflowType = cashflowType, CouponType = coupon == null ? "None" : "Fixed", FixedCoupon = coupon,
        SubordinationOrder = order, GroupNum = group, FirstPayDate = FirstPay, PayDay = 20, DayCount = "30/360"
    };

    private static PayableStructureDto Seq(params string[] t) => new() { Type = "SEQ", Tranches = t.ToList() };

    private static List<WaterfallStepDto> Steps(string[] interest, string[] principal) => new()
    {
        new() { Type = "INTEREST", Structure = Seq(interest) },
        new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq(principal) },
        new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq(principal) },
        new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq(principal) },
        new() { Type = "WRITEDOWN", Structure = Seq(principal.Reverse().ToArray()) }
    };

    private static List<PeriodCashflowDto> Collateral(string group, double pool)
    {
        var rows = new List<PeriodCashflowDto>();
        var balance = pool;
        for (var i = 0; i < 120 && balance > 0.01; i++)
        {
            var interest = balance * Wac / 1200;
            var sched = i == 119 ? balance : balance * 0.006;
            var unsched = i == 119 ? 0.0 : (balance - sched) * 0.01;
            rows.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = FirstPay.AddMonths(i), GroupNum = group,
                BeginBalance = balance, Balance = balance - sched - unsched,
                ScheduledPrincipal = sched, UnscheduledPrincipal = unsched,
                Interest = interest, NetInterest = interest, Wac = Wac, NetWac = Wac
            });
            balance -= sched + unsched;
        }

        return rows;
    }

    private static WaterfallRequest Request(bool withResidual)
    {
        var tranches = new List<TrancheDto>
        {
            Class("IA", Pool1, "1", IoCoupon, "IO", 0),
            Class("A", Pool2, "2", 5.0, order: 1)
        };
        var groupOne = new[] { "IA" };
        if (withResidual)
        {
            tranches.Add(Class("RR", 0, "1", null, order: 2));
            groupOne = new[] { "IA", "RR" };
        }

        return new WaterfallRequest
        {
            ProjectionDate = FirstPay.AddMonths(-1),
            CollateralCashflows = Collateral("1", Pool1).Concat(Collateral("2", Pool2)).ToList(),
            Deal = new DealDto
            {
                DealName = "SYNTH_IO_GROUP", WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
                Tranches = tranches,
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    ExecutionOrder = new List<string>
                        { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" },
                    Steps = Steps(groupOne, groupOne),
                    Groups = new List<GroupWaterfallDto>
                    {
                        new() { GroupNum = "2", Steps = Steps(new[] { "A" }, new[] { "A" }) }
                    }
                }
            }
        };
    }

    private static WaterfallResponse Ok(WaterfallRequest request)
    {
        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request).Result;
        if (result is BadRequestObjectResult bad)
            throw new Xunit.Sdk.XunitException(JsonSerializer.Serialize(bad.Value));
        return result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WaterfallResponse>().Subject;
    }

    [Fact]
    public void AnInterestOnlyGroupWithAResidualRunsAsItDoesWithout()
    {
        var with = Ok(Request(withResidual: true));
        var without = Ok(Request(withResidual: false));

        with.TrancheCashflows["IA"].Select(cf => (cf.CashflowDate, cf.Interest, cf.Balance))
            .Should().Equal(without.TrancheCashflows["IA"].Select(cf => (cf.CashflowDate, cf.Interest, cf.Balance)));
        with.TrancheCashflows["A"].Select(cf => (cf.CashflowDate, cf.Interest, cf.Balance))
            .Should().Equal(without.TrancheCashflows["A"].Select(cf => (cf.CashflowDate, cf.Interest, cf.Balance)));
        with.TrancheCashflows["IA"][0].Interest.Should().BeApproximately(Pool1 * IoCoupon / 1200, 0.01,
            "the strip is paid its coupon on the pool");
    }
}

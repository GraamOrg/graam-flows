using System.Text.Json;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A re-REMIC group whose Underlying Certificates are accrual (Z) classes: "Principal will be distributed to
///     Class Z, when received as principal from the related Underlying Certificates ... The related Underlying
///     Certificates are also Accrual Classes" (GNMA 2024-019's Group 6). The group is paid as an accreting
///     pass-through: its class accretes with the certificates it holds and is paid when they are.
///     <para>
///         Synthetic: the child pays A then Z on one pool, Z's accrual to A until A is retired; the parent's
///         group holds 40% of Z.
///     </para>
/// </summary>
public class UnderlyingAccrualClassTests
{
    private static readonly DateTime FirstPay = new(2026, 10, 20);
    private const string ChildRows = "2:SYNTH_Z";
    private const double A = 20_000_000, Z = 10_000_000, Held = 0.4, Coupon = 4.5;

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static TrancheDto Class(string name, double balance, int order, double coupon = Coupon) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = coupon, SubordinationOrder = order, FirstPayDate = FirstPay,
        PayFrequency = 12, PayDay = FirstPay.Day, DayCount = "30/360"
    };

    private static readonly List<string> Order = new()
        { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "ACCRUAL", "WRITEDOWN" };

    private static List<WaterfallStepDto> Steps(string z, params string[] classes) => new()
    {
        new() { Type = "INTEREST", Structure = Seq(classes) },
        new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq(classes) },
        new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq(classes) },
        new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq(classes) },
        new() { Type = "ACCRUAL", Tranche = z, Structure = Seq(classes) },
        new() { Type = "WRITEDOWN", Structure = Seq(classes.Reverse().ToArray()) }
    };

    private static List<PeriodCashflowDto> Collateral()
    {
        var rows = new List<PeriodCashflowDto>();
        var balance = A + Z;
        for (var i = 0; i < 180 && balance > 0.01; i++)
        {
            var interest = balance * Coupon / 1200;
            var sched = i == 179 ? balance : balance * 0.006;
            var unsched = i == 179 ? 0 : balance * 0.012;
            rows.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = FirstPay.AddMonths(i), GroupNum = ChildRows, BeginBalance = balance,
                Balance = balance - sched - unsched, ScheduledPrincipal = sched, UnscheduledPrincipal = unsched,
                Interest = interest, NetInterest = interest, Wac = Coupon, NetWac = Coupon
            });
            balance -= sched + unsched;
        }

        return rows;
    }

    /// <summary>The parent: Group 1 holds 40% of the child's Z and pays <paramref name="classes" /> by <paramref name="step" />.</summary>
    private static WaterfallRequest Request(WaterfallStepDto step, params TrancheDto[] classes) => new()
    {
        ProjectionDate = FirstPay.AddMonths(-1),
        CollateralCashflows = Collateral(),
        Deal = new DealDto
        {
            DealName = "SYNTH_REREMIC_Z", WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
            Tranches = classes.ToList(),
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                Steps = new List<WaterfallStepDto> { step },
                Underlying = new List<UnderlyingDealDto>
                {
                    new()
                    {
                        Deal = new DealDto
                        {
                            DealName = "SYNTH_Z", WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
                            Tranches = new List<TrancheDto> { Class("A", A, 0), Class("Z", Z, 1) },
                            UnifiedWaterfall = new UnifiedWaterfallDto { ExecutionOrder = Order, Steps = Steps("Z", "A", "Z") }
                        },
                        CollateralGroup = ChildRows,
                        Holdings = new List<HoldingDto> { new() { Class = "Z", Fraction = Held } }
                    }
                }
            }
        }
    };

    private static WaterfallResponse Ok(WaterfallRequest request)
    {
        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request).Result;
        var ok = result.Should().BeOfType<OkObjectResult>(JsonSerializer.Serialize((result as ObjectResult)?.Value)).Subject;
        return ok.Value.Should().BeOfType<WaterfallResponse>().Subject;
    }

    private static double Cash(TrancheCashflowDto c) => c.Interest + c.ScheduledPrincipal + c.UnscheduledPrincipal;

    [Fact]
    public void A_class_on_a_held_accrual_class_accretes_with_it_and_is_paid_when_it_is()
    {
        var step = new WaterfallStepDto { Type = "ACCRETING_PASS_THROUGH", PrincipalClasses = new() { "PZ" } };
        var r = Ok(Request(step, Class("PZ", Held * Z, 0)));
        var held = r.UnderlyingDeals!["SYNTH_Z"].TrancheCashflows["Z"];
        var pz = r.TrancheCashflows["PZ"];

        // The child from its rules alone: the pool's principal and Z's accrual pay A, then Z.
        double a = A, z = Z;
        var i = 0;
        var accreting = 0;
        foreach (var p in Collateral())
        {
            if (z < 0.005)
                break;
            var accrual = z * Coupon / 1200;
            var cash = p.ScheduledPrincipal + p.UnscheduledPrincipal + accrual;
            var toA = Math.Min(a, cash);
            a -= toA;
            var toZ = Math.Min(z + accrual, cash - toA);
            z += accrual - toZ;
            if (toZ < 0.005)
                accreting++;
            held[i].Balance.Should().BeApproximately(z, 0.01, $"the held class, period {i + 1}");
            pz[i].Balance.Should().BeApproximately(Held * z, 0.01, $"period {i + 1}");
            Cash(pz[i]).Should().BeApproximately(Held * toZ, 0.01, $"period {i + 1}: paid only what the held class is");
            i++;
        }

        accreting.Should().BeGreaterThan(20);
        i.Should().BeGreaterThan(accreting, "the held class is then paid");
        pz[0].CapitalizedInterest.Should().BeApproximately(Held * Z * Coupon / 1200, 0.01);
        pz.Last().Balance.Should().BeApproximately(0, 0.01);
        r.UnderlyingCashflows!.Single().GroupCollateral[0].AccruedInterest
            .Should().BeApproximately(Held * Z * Coupon / 1200, 0.01);
    }

    [Fact]
    public void Two_classes_on_a_held_accrual_class_accrete_together_and_are_paid_in_their_order()
    {
        var step = new WaterfallStepDto
        {
            Type = "ACCRETING_PASS_THROUGH", PrincipalClasses = new() { "ZA", "ZB" }, PrincipalOrder = "PAY_ORDER",
            PayOrder = new List<AccretingPayDto>
            {
                new() { Pays = "INTEREST", Classes = new() { "ZA" } }, new() { Pays = "PRINCIPAL", Classes = new() { "ZA" } },
                new() { Pays = "INTEREST", Classes = new() { "ZB" } }, new() { Pays = "PRINCIPAL", Classes = new() { "ZB" } }
            }
        };
        var r = Ok(Request(step, Class("ZA", 1_500_000, 0), Class("ZB", 2_500_000, 1)));
        var held = r.UnderlyingDeals!["SYNTH_Z"].TrancheCashflows["Z"];
        var (za, zb) = (r.TrancheCashflows["ZA"], r.TrancheCashflows["ZB"]);
        double At(List<TrancheCashflowDto> c, DateTime d) => c.SingleOrDefault(x => x.CashflowDate == d)?.Balance ?? 0;
        foreach (var h in held)
            (At(za, h.CashflowDate) + At(zb, h.CashflowDate)).Should().BeApproximately(Held * h.Balance, 0.01);
        var retired = za.First(c => c.Balance < 0.005).CashflowDate;
        zb.Where(c => c.CashflowDate < retired).Sum(Cash).Should().BeApproximately(0, 0.01, "ZB is paid after ZA");
        za.Sum(Cash).Should().BeGreaterThan(1_500_000);
    }

    [Fact]
    public void Rows_of_any_other_group_state_no_accrued_interest()
    {
        // The group's rows are stated as they were for a group paid by ordinary steps.
        var request = UnderlyingWaterfallTests.Request();
        UnderlyingWaterfallTests.Ok(request).UnderlyingCashflows!
            .SelectMany(u => u.GroupCollateral).Should().OnlyContain(r => r.AccruedInterest == null);
    }
}

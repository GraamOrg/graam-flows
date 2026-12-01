using System.Text.Json;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     The ACCRETING_PASS_THROUGH step (graam-flows#208) on a synthetic group: a principal-bearing class A
///     at 6% and an IO whose notional is the collateral, $1,000 of collateral accruing 7.2%, and an IO
///     Deferred Interest Amount of $100 at closing (A + DIA = the collateral).
/// </summary>
public class AccretingPassThroughTests
{
    private static readonly DateTime FirstPayDate = new(2030, 2, 20);
    private const double Wacr = 7.2;
    private const double ACoupon = 6.0;

    /// <summary>Rows of collateral cash, each period accruing 7.2% and paying <paramref name="cash" />.</summary>
    private static List<PeriodCashflowDto> Collateral(params double[] cash)
    {
        var rows = new List<PeriodCashflowDto>();
        var balance = 1000.0;
        for (var m = 0; m < cash.Length; m++)
        {
            var accrued = balance * Wacr / 1200;
            var paid = Math.Min(cash[m], balance + accrued);
            rows.Add(new PeriodCashflowDto
            {
                Period = m + 1, CashflowDate = FirstPayDate.AddMonths(m), GroupNum = "1",
                BeginBalance = balance, AccruedInterest = accrued, UnscheduledPrincipal = paid,
                Balance = balance + accrued - paid,
            });
            balance += accrued - paid;
        }

        return rows;
    }

    private static TrancheDto Class(string name, double balance, string couponType, int order) => new()
    {
        TrancheName = name, OriginalBalance = balance, CouponType = couponType, FixedCoupon = ACoupon,
        SubordinationOrder = order, FirstPayDate = FirstPayDate, FirstSettleDate = FirstPayDate.AddMonths(-1),
        PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360",
    };

    private static WaterfallRequest Request(List<PeriodCashflowDto> rows, Action<WaterfallStepDto>? edit = null,
        List<WaterfallStepDto>? also = null, string? waterfallType = "ComposableStructure")
    {
        var step = new WaterfallStepDto
        {
            Type = "ACCRETING_PASS_THROUGH",
            PrincipalClasses = new() { "A" },
            IoClass = "IO",
            IoDeferredInterestAtClosing = 100,
        };
        edit?.Invoke(step);
        return new WaterfallRequest
        {
            ProjectionDate = FirstPayDate,
            CollateralCashflows = rows,
            Deal = new DealDto
            {
                DealName = "ACCRETING_PASS_THROUGH_TEST",
                WaterfallType = waterfallType,
                InterestTreatment = "Guaranteed",
                Tranches = new() { Class("A", 900, "Fixed", 0), Class("IO", 1000, "None", 1) },
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    Steps = new List<WaterfallStepDto> { step }.Concat(also ?? new()).ToList(),
                },
            },
        };
    }

    private static WaterfallResponse Ok(WaterfallRequest request)
    {
        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);
        var ok = result.Result.Should().BeOfType<OkObjectResult>(
            JsonSerializer.Serialize((result.Result as ObjectResult)?.Value)).Subject;
        return ok.Value.Should().BeOfType<WaterfallResponse>().Subject;
    }

    private static string Refusal(WaterfallRequest request)
    {
        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);
        var bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        return JsonSerializer.Serialize(bad.Value);
    }

    [Fact]
    public void A_shortfall_month_accretes_each_class_its_unpaid_share_and_grows_the_ios_deferred_interest()
    {
        // Accrued 6.00; A's IAA 4.50, the IO's (6.00 − 4.50) × 1,000 / (900 + 100) = 1.50; cash 2.00 pays
        // a third of each.
        var r = Ok(Request(Collateral(2.0)));
        var a = r.TrancheCashflows["A"][0];
        var io = r.TrancheCashflows["IO"][0];

        a.Interest.Should().BeApproximately(1.5, 1e-9);
        a.Balance.Should().BeApproximately(903.0, 1e-9, "its unpaid 3.00 is added to its principal");
        io.Interest.Should().BeApproximately(0.5, 1e-9);
        io.AccumInterestShortfall.Should().BeApproximately(101.0, 1e-9, "its unpaid 1.00 is added to its DIA");
        io.Balance.Should().BeApproximately(1004.0, 1e-9, "its notional is the collateral balance");
        (a.Balance + io.AccumInterestShortfall).Should().BeApproximately(1004.0, 1e-9);
    }

    [Fact]
    public void An_excess_month_pays_principal_pro_rata_with_the_deferred_interest_and_the_deferred_interest_last()
    {
        var r = Ok(Request(Collateral(2.0, 50.0)));
        var a = r.TrancheCashflows["A"][1];
        var io = r.TrancheCashflows["IO"][1];

        // Collateral 1,004 accrues 6.024: A's IAA 903 × 0.5% = 4.515, the IO's 6.024 − 4.515 = 1.509.
        var excess = 50.0 - 6.024;
        var principal = excess * 903 / (903 + 101);
        a.Interest.Should().BeApproximately(4.515, 1e-9);
        a.Balance.Should().BeApproximately(903 - principal, 1e-9);
        io.Interest.Should().BeApproximately(1.509 + (excess - principal), 1e-9, "the rest pays down its DIA");
        io.InterestShortfallPayback.Should().BeApproximately(excess - principal, 1e-9);
        io.AccumInterestShortfall.Should().BeApproximately(101 - (excess - principal), 1e-9);
        (a.Balance + io.AccumInterestShortfall).Should().BeApproximately(1004 + 6.024 - 50, 1e-9);
    }

    [Fact]
    public void When_the_collateral_pays_off_the_class_retires_and_the_deferred_interest_is_paid_in_full()
    {
        var r = Ok(Request(Collateral(2.0, 50.0, 1e9)));

        r.TrancheCashflows["A"][2].Balance.Should().BeApproximately(0, 1e-9);
        r.TrancheCashflows["IO"][2].AccumInterestShortfall.Should().BeApproximately(0, 1e-9);
        r.TrancheCashflows["IO"][2].Balance.Should().BeApproximately(0, 1e-9);
    }

    [Fact]
    public void A_group_whose_classes_and_deferred_interest_are_not_its_collateral_is_refused_naming_both()
    {
        // A + a stated DIA of 50 is 950, not the 1,000 of collateral.
        var error = Refusal(Request(Collateral(2.0), s => s.IoDeferredInterestAtClosing = 50));

        error.Should().Contain("opens 02/20/2030").And.Contain("950.00").And.Contain("1,000.00");
    }

    [Fact]
    public void The_step_runs_alone_in_its_group()
    {
        var interest = new WaterfallStepDto { Type = "INTEREST" };
        Refusal(Request(Collateral(2.0), also: new() { interest })).Should().Contain("INTEREST, which would run beside it");
    }

    [Fact]
    public void A_sequential_principal_order_is_refused_until_a_document_states_one()
    {
        Refusal(Request(Collateral(2.0), s => s.PrincipalOrder = "SEQUENTIAL"))
            .Should().Contain("SEQUENTIAL").And.Contain("Only PRO_RATA");
    }

    [Fact]
    public void An_io_with_no_deferred_interest_at_closing_stated_is_refused()
    {
        Refusal(Request(Collateral(2.0), s => s.IoDeferredInterestAtClosing = null))
            .Should().Contain("ioDeferredInterestAtClosing").And.Contain("never defaulted");
    }

    [Fact]
    public void A_class_the_deal_does_not_have_is_refused()
    {
        Refusal(Request(Collateral(2.0), s => s.PrincipalClasses = new() { "A", "B" }))
            .Should().Contain("names B, which the deal has no class for");
    }

    [Fact]
    public void Only_the_composable_engine_runs_it()
    {
        Refusal(Request(Collateral(2.0), waterfallType: null)).Should().Contain("ComposableStructure engine only");
    }

    [Fact]
    public void A_collateral_row_with_no_accrued_interest_is_refused()
    {
        var rows = Collateral(2.0);
        rows[0].AccruedInterest = null;
        Refusal(Request(rows)).Should().Contain("states no accruedInterest");
    }
}

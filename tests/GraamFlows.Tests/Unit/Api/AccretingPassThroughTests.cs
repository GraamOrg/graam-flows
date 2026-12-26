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
    private static List<PeriodCashflowDto> Collateral(params double[] cash) => CollateralFrom(1000.0, cash);

    private static List<PeriodCashflowDto> CollateralFrom(double balance, double[] cash)
    {
        var rows = new List<PeriodCashflowDto>();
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
    public void A_group_that_starts_a_month_later_is_paid_the_same_a_month_later()
    {
        var cash = new[] { 2.0, 50.0, 3.0, 1e9 };
        var asBefore = Ok(Request(Collateral(cash)));
        var request = Request(Collateral(cash));
        request.Deal.GroupFirstPayDates = new() { ["1"] = FirstPayDate.AddMonths(1) };
        foreach (var t in request.Deal.Tranches)
            (t.FirstPayDate, t.FirstSettleDate) = (null, null);
        var late = Ok(request);

        foreach (var name in new[] { "A", "IO" })
        {
            late.TrancheCashflows[name].Select(c => c.CashflowDate).Should()
                .Equal(asBefore.TrancheCashflows[name].Select(c => c.CashflowDate.AddMonths(1)));
            late.TrancheCashflows[name].Select(c => (c.Balance, c.Interest, c.AccumInterestShortfall)).Should()
                .Equal(asBefore.TrancheCashflows[name].Select(c => (c.Balance, c.Interest, c.AccumInterestShortfall)));
        }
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

    /// <summary>
    ///     $1,000,000 of collateral accruing 7.2% and paying 40% of what it holds each month: a line terminating
    ///     at its rate that never reaches a buyout, decaying to fractions of a cent.
    /// </summary>
    private static List<PeriodCashflowDto> Decaying(int months)
    {
        var cash = new double[months];
        var balance = 1_000_000.0;
        for (var m = 0; m < months; m++)
        {
            var due = balance * (1 + Wacr / 1200);
            cash[m] = 0.4 * due;
            balance = due - cash[m];
        }

        return CollateralFrom(1_000_000.0, cash);
    }

    [Fact]
    public void A_group_whose_classes_are_paid_down_retires_and_the_collaterals_last_cents_are_the_residuals()
    {
        // A + DIA is $0.50 short of the collateral, inside the 1e-6 tolerance ($1 on $1,000,000), as a document's
        // rep lines tie to its stated Trust Assets. The classes are paid down while the collateral still holds
        // that half dollar; the IO's rate, over A + DIA, then divided the collateral by about zero and the
        // run was refused.
        var rows = Decaying(60);
        var request = Request(rows, s => s.IoDeferredInterestAtClosing = 99_999.50);
        request.Deal.Tranches[0].OriginalBalance = 900_000;
        request.Deal.Tranches[1].OriginalBalance = 1_000_000;
        request.Deal.Tranches.Add(new TrancheDto
        {
            TrancheName = "R", OriginalBalance = 0, CouponType = "Residual", SubordinationOrder = 2,
            FirstPayDate = FirstPayDate, FirstSettleDate = FirstPayDate.AddMonths(-1),
            PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360",
        });

        var r = Ok(request);
        var a = r.TrancheCashflows["A"];
        var io = r.TrancheCashflows["IO"];
        var residual = r.TrancheCashflows["R"];

        a[^1].Balance.Should().Be(0);
        io[^1].AccumInterestShortfall.Should().Be(0, "the Deferred Interest Amount is paid");
        io[^1].Balance.Should().Be(0, "a retired IO's notional is zero");
        var retiredFrom = a.FindIndex(c => c.Balance == 0 && io[a.IndexOf(c)].AccumInterestShortfall == 0);
        retiredFrom.Should().BeGreaterThan(0).And.BeLessThan(59);
        io.Skip(retiredFrom + 1).Should().OnlyContain(c => c.Interest == 0, "a retired IO accrues nothing");

        // Every dollar the collateral paid went to A, the IO or the Residual, and the Residual only after the
        // classes were paid.
        var collateralCash = rows.Sum(c => c.UnscheduledPrincipal);
        var paid = a.Sum(c => c.Interest + c.ScheduledPrincipal + c.UnscheduledPrincipal) + io.Sum(c => c.Interest)
                   + residual.Sum(c => c.Interest + c.ScheduledPrincipal + c.UnscheduledPrincipal);
        paid.Should().BeApproximately(collateralCash, 1e-9);
        residual.Where(c => c.CashflowDate < a[retiredFrom].CashflowDate).Sum(c => c.UnscheduledPrincipal)
            .Should().Be(0, "the Residual is paid only once the classes are");
        residual.Sum(c => c.UnscheduledPrincipal).Should().BeGreaterThan(0);
    }

    [Fact]
    public void Classes_left_a_sliver_of_balance_retire_rather_than_accrue_the_ios_interest_over_it()
    {
        // The collateral pays all but its last $0.50 in the first month: A + DIA close at a fraction of a cent.
        // Over that sliver the IO's next Interest Accrual Amount was the collateral's interest times $0.50 / a
        // fraction of a cent, its DIA grew past the collateral, and the run was refused.
        var cash = new double[12];
        cash[0] = 1_000_000 * (1 + Wacr / 1200) - 0.5;
        var balance = 0.5;
        for (var m = 1; m < cash.Length; m++)
        {
            var due = balance * (1 + Wacr / 1200);
            cash[m] = 0.4 * due;
            balance = due - cash[m];
        }

        var request = Request(CollateralFrom(1_000_000, cash), s => s.IoDeferredInterestAtClosing = 99_999.50);
        request.Deal.Tranches[0].OriginalBalance = 900_000;
        request.Deal.Tranches[1].OriginalBalance = 1_000_000;

        var r = Ok(request);
        var io = r.TrancheCashflows["IO"];
        r.TrancheCashflows["A"][^1].Balance.Should().Be(0);
        io[^1].AccumInterestShortfall.Should().Be(0);
        io.Skip(2).Should().OnlyContain(c => c.Interest == 0 && c.Balance == 0, "the group retired in its second month");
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
    public void A_principal_order_other_than_pro_rata_is_refused_naming_the_pay_order()
    {
        Refusal(Request(Collateral(2.0), s => s.PrincipalOrder = "SEQUENTIAL"))
            .Should().Contain("SEQUENTIAL").And.Contain("Only PRO_RATA").And.Contain("payOrder");
    }

    [Fact]
    public void A_pay_order_principal_order_with_no_pay_order_is_refused()
    {
        Refusal(Request(Collateral(2.0), s => s.PrincipalOrder = "PAY_ORDER"))
            .Should().Contain("principalOrder PAY_ORDER but no payOrder");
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

    /// <summary>
    ///     A $500 at 6% and an IO over it with $100 of Deferred Interest at closing, then Z $400 at the collateral's
    ///     7.2%, paid once they are retired (a HECM REMIC's "3. To JS, until the Class JS Deferred Interest Amount is
    ///     reduced to zero 4. To JZ, up to the Class JZ Interest Accrual Amount … 5. To JZ, … until retired").
    /// </summary>
    private static WaterfallRequest WithSubordinate(List<PeriodCashflowDto> rows, string? interest = null)
    {
        var request = Request(rows, s =>
        {
            s.SubordinateClasses = new() { "Z" };
            s.SubordinateInterest = interest;
        });
        var z = Class("Z", 400, "Fixed", 2);
        z.FixedCoupon = Wacr;
        request.Deal.Tranches[0].OriginalBalance = 500;
        request.Deal.Tranches[1].OriginalBalance = 600;
        request.Deal.Tranches.Add(z);
        return request;
    }

    [Fact]
    public void A_class_paid_after_the_ios_deferred_interest_accretes_until_it_is_retired()
    {
        var r = Ok(WithSubordinate(Collateral(1.8, 50.0, 1e9)));
        var a = r.TrancheCashflows["A"];
        var io = r.TrancheCashflows["IO"];
        var z = r.TrancheCashflows["Z"];

        // Month 1 accrues 6.00: A 2.50, Z 2.40, the IO the other 1.10. Its 1.80 is A's and the IO's, half of each.
        a[0].Interest.Should().BeApproximately(1.25, 1e-9);
        a[0].Balance.Should().BeApproximately(501.25, 1e-9);
        io[0].Interest.Should().BeApproximately(0.55, 1e-9);
        io[0].AccumInterestShortfall.Should().BeApproximately(100.55, 1e-9);
        io[0].Balance.Should().BeApproximately(601.8, 1e-9, "its notional is A and its own Deferred Interest Amount");
        z[0].Interest.Should().BeApproximately(0, 1e-9);
        z[0].Balance.Should().BeApproximately(402.4, 1e-9, "its 2.40 accretes");
        // Month 2: A 2.50625, Z 2.4144 (accretes), the IO the rest of 1,004.20's 6.0252; what is left pays A its
        // share over A and the IO's Deferred Interest Amount, then that amount.
        var ioIaa = 6.0252 - 2.50625 - 2.4144;
        var left = 50 - 2.50625 - ioIaa;
        var principal = left * 501.25 / 601.8;
        a[1].Balance.Should().BeApproximately(501.25 - principal, 1e-9);
        io[1].Interest.Should().BeApproximately(ioIaa + left - principal, 1e-9);
        z[1].Balance.Should().BeApproximately(404.8144, 1e-9);
        (a[1].Balance + io[1].AccumInterestShortfall + z[1].Balance).Should().BeApproximately(1004.2 + 6.0252 - 50, 1e-9);
        // The collateral pays off: A and the IO retire, then Z is paid its interest and its balance.
        a[2].Balance.Should().BeApproximately(0, 1e-9);
        io[2].AccumInterestShortfall.Should().BeApproximately(0, 1e-9);
        z[2].Interest.Should().BeApproximately(404.8144 * 0.006, 1e-9);
        z[2].Balance.Should().BeApproximately(0, 1e-9);
    }

    [Fact]
    public void A_later_class_is_paid_alone_once_the_others_are_retired()
    {
        // 700.00 retires A (500), the IO's Deferred Interest Amount (100) and the 6.00 accrued; Z's principal takes
        // the other 94.00. Then Z is the collateral.
        var r = Ok(WithSubordinate(Collateral(700.0, 50.0, 1e9)));
        var z = r.TrancheCashflows["Z"];

        r.TrancheCashflows["A"][0].Balance.Should().BeApproximately(0, 1e-9);
        r.TrancheCashflows["IO"][0].Balance.Should().BeApproximately(0, 1e-9);
        z[0].Interest.Should().BeApproximately(2.4, 1e-9);
        z[0].Balance.Should().BeApproximately(306.0, 1e-9);
        z[1].Interest.Should().BeApproximately(306 * 0.006, 1e-9);
        z[1].Balance.Should().BeApproximately(306 * 1.006 - 50, 1e-9);
        r.TrancheCashflows["IO"].Skip(1).Should().OnlyContain(c => c.Interest == 0 && c.Balance == 0);
        z[2].Balance.Should().BeApproximately(0, 1e-9);
    }

    [Fact]
    public void Its_interest_can_be_paid_with_theirs_and_only_its_principal_after()
    {
        // "1. Concurrently, to FA, FZ and AI, pro rata based on their respective Interest Accrual Amounts …".
        var r = Ok(WithSubordinate(Collateral(3.0, 50.0), "WITH_SENIOR"));

        // Half of the 6.00 accrued is paid: half of each class's.
        r.TrancheCashflows["A"][0].Interest.Should().BeApproximately(1.25, 1e-9);
        r.TrancheCashflows["IO"][0].Interest.Should().BeApproximately(0.55, 1e-9);
        r.TrancheCashflows["Z"][0].Interest.Should().BeApproximately(1.2, 1e-9);
        r.TrancheCashflows["Z"][0].Balance.Should().BeApproximately(401.2, 1e-9);
        r.TrancheCashflows["Z"][1].Interest.Should().BeApproximately(401.2 * 0.006, 1e-9);
        r.TrancheCashflows["Z"][1].Balance.Should().BeApproximately(401.2, 1e-9, "no principal while A is outstanding");
    }

    [Theory]
    [InlineData("no io", "but no IO")]
    [InlineData("twice", "names A more than once")]
    [InlineData("unknown", "names Y, which the deal has no class for")]
    [InlineData("interest", "AFTER or WITH_SENIOR")]
    [InlineData("alone", "states subordinateInterest but no subordinateClasses")]
    public void A_later_class_the_engine_cannot_pay_as_stated_is_refused(string shape, string why)
    {
        var request = WithSubordinate(Collateral(2.0));
        var step = request.Deal.UnifiedWaterfall!.Steps[0];
        if (shape == "no io")
            (step.IoClass, step.IoDeferredInterestAtClosing) = (null, null);
        if (shape == "twice")
            step.SubordinateClasses = new() { "A" };
        if (shape == "unknown")
            step.SubordinateClasses = new() { "Y" };
        if (shape == "interest")
            step.SubordinateInterest = "FIRST";
        if (shape == "alone")
            (step.SubordinateClasses, step.SubordinateInterest) = (null, "WITH_SENIOR");
        Refusal(request).Should().Contain(why);
    }

    /// <summary>
    ///     A group with no IO and two classes at the collateral's 7.2% (a HECM REMIC's HWAC "Other Principal
    ///     Bearing Classes"), A $600 and B $400, paid in the order <paramref name="order" /> states.
    /// </summary>
    private static WaterfallRequest InOrder(List<PeriodCashflowDto> rows, params (string pays, string[] classes)[] order)
    {
        var request = Request(rows, s =>
        {
            s.PrincipalClasses = new() { "A", "B" };
            s.IoClass = null;
            s.IoDeferredInterestAtClosing = null;
            s.PrincipalOrder = "PAY_ORDER";
            s.PayOrder = order.Select(o => new AccretingPayDto { Pays = o.pays, Classes = o.classes.ToList() }).ToList();
        });
        TrancheDto AtWacr(string name, double balance, int rank)
        {
            var t = Class(name, balance, "Fixed", rank);
            t.FixedCoupon = Wacr;
            return t;
        }

        request.Deal.Tranches = new() { AtWacr("A", 600, 0), AtWacr("B", 400, 1) };
        return request;
    }

    [Fact]
    public void Interest_pro_rata_then_principal_to_each_class_in_turn()
    {
        // "1. Concurrently, to BA and BC, pro rata … 2. To BA, … until retired 3. To BC, … until retired".
        var r = Ok(InOrder(Collateral(2.0, 50.0),
            ("INTEREST", new[] { "A", "B" }), ("PRINCIPAL", new[] { "A" }), ("PRINCIPAL", new[] { "B" })));
        var a = r.TrancheCashflows["A"];
        var b = r.TrancheCashflows["B"];

        // Month 1 accrues 6.00 (A 3.60, B 2.40); its 2.00 pays a third of each, the rest accretes.
        a[0].Interest.Should().BeApproximately(1.2, 1e-9);
        b[0].Interest.Should().BeApproximately(0.8, 1e-9);
        a[0].Balance.Should().BeApproximately(602.4, 1e-9);
        b[0].Balance.Should().BeApproximately(401.6, 1e-9);
        // Month 2: 1,004 accrues 6.024, paid in full; the other 43.976 is A's principal alone.
        a[1].Interest.Should().BeApproximately(3.6144, 1e-9);
        b[1].Interest.Should().BeApproximately(2.4096, 1e-9);
        a[1].Balance.Should().BeApproximately(602.4 - 43.976, 1e-9);
        b[1].Balance.Should().BeApproximately(401.6, 1e-9, "B is paid no principal while A is outstanding");
    }

    [Fact]
    public void A_class_paid_after_another_accretes_its_whole_interest_while_that_one_is_outstanding()
    {
        // "1. To BA, up to the Class BA Interest Accrual Amount 2. To BA, in reduction of its Class Principal
        // Balance, until retired 3. To BZ, up to the Class BZ Interest Accrual Amount 4. To BZ, …".
        var r = Ok(InOrder(Collateral(2.0, 50.0, 1e9),
            ("INTEREST", new[] { "A" }), ("PRINCIPAL", new[] { "A" }), ("INTEREST", new[] { "B" }),
            ("PRINCIPAL", new[] { "B" })));
        var a = r.TrancheCashflows["A"];
        var b = r.TrancheCashflows["B"];

        a[0].Interest.Should().BeApproximately(2.0, 1e-9);
        a[0].Balance.Should().BeApproximately(601.6, 1e-9);
        b[0].Interest.Should().BeApproximately(0, 1e-9);
        b[0].Balance.Should().BeApproximately(402.4, 1e-9, "its 2.40 accretes");
        a[1].Interest.Should().BeApproximately(3.6096, 1e-9);
        a[1].Balance.Should().BeApproximately(601.6 - (50 - 3.6096), 1e-9);
        b[1].Interest.Should().BeApproximately(0, 1e-9);
        b[1].Balance.Should().BeApproximately(402.4 * 1.006, 1e-9);
        (a[1].Balance + b[1].Balance).Should().BeApproximately(1004 + 6.024 - 50, 1e-9, "the classes are the collateral");
        // The collateral pays off: A retires, then B is paid its interest and its balance.
        a[2].Balance.Should().BeApproximately(0, 1e-9);
        b[2].Balance.Should().BeApproximately(0, 1e-9);
        b[2].Interest.Should().BeApproximately(402.4 * 1.006 * 0.006, 1e-9);
    }

    [Theory]
    [InlineData("io", "beside the IO IO")]
    [InlineData("pro rata", "PRO_RATA\\u0027: state principalOrder PAY_ORDER beside it")]
    [InlineData("no order", "(none)\\u0027: state principalOrder PAY_ORDER beside it")]
    [InlineData("principal first", "must pay B its interest and then its principal")]
    [InlineData("unnamed", "pays C, which its principalClasses do not name")]
    [InlineData("twice", "pays A its interest twice")]
    [InlineData("neither", "payOrder entry 3 pays")]
    public void A_pay_order_the_engine_cannot_run_as_stated_is_refused(string shape, string why)
    {
        var order = shape switch
        {
            "principal first" => new[] { ("INTEREST", new[] { "A" }), ("PRINCIPAL", new[] { "A", "B" }), ("INTEREST", new[] { "B" }) },
            "unnamed" => new[] { ("INTEREST", new[] { "A", "B", "C" }), ("PRINCIPAL", new[] { "A", "B" }) },
            "twice" => new[] { ("INTEREST", new[] { "A", "B" }), ("INTEREST", new[] { "A" }), ("PRINCIPAL", new[] { "A", "B" }) },
            "neither" => new[] { ("INTEREST", new[] { "A", "B" }), ("PRINCIPAL", new[] { "A", "B" }), ("FEES", new[] { "A" }) },
            _ => new[] { ("INTEREST", new[] { "A", "B" }), ("PRINCIPAL", new[] { "A" }), ("PRINCIPAL", new[] { "B" }) },
        };
        var request = InOrder(Collateral(2.0), order);
        var step = request.Deal.UnifiedWaterfall!.Steps[0];
        if (shape == "io")
        {
            step.IoClass = "IO";
            step.IoDeferredInterestAtClosing = 0;
        }

        if (shape == "pro rata")
            step.PrincipalOrder = "PRO_RATA";
        if (shape == "no order")
            step.PrincipalOrder = null;
        Refusal(request).Should().Contain(why);
    }
}

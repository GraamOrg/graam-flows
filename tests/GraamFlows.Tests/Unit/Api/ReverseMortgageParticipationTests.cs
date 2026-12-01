using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A reverse mortgage (FHA HECM, 24 CFR part 206) participation in <c>calc-collateral</c>: it accretes,
///     pays only when its loan is repaid or bought out, and its loan, not the participation, decides the
///     buyout. Synthetic lines throughout.
/// </summary>
public class ReverseMortgageParticipationTests
{
    private static readonly DateTime CutOff = new(2030, 1, 1);

    private static ReverseMortgageDto Line(Action<ReverseMortgageDto>? edit = null)
    {
        var line = new ReverseMortgageDto
        {
            ParticipationBalance = 100_000,
            LoanBalance = 150_000,
            ShareInTrust = 1.0,
            Age = 24,
            RateType = "FIXED",
            GrossRate = 6.0,
            MipRate = 0.5,
            ServicingFeeMargin = 0.5,
            MonthlyServicingFee = 0,
            InitialScheduledDraw = 0,
            SubsequentScheduledDraw = 0,
            RemainingDrawTerm = 0,
            InitialAvailableLineOfCredit = null,
            AvailableLineOfCredit = 0,
            MaximumClaimAmount = 1_000_000,
        };
        edit?.Invoke(line);
        return line;
    }

    private static ReverseMortgageAssumptionsDto Assumptions(double cpr = 0, double draw = 0, double speed = 100) => new()
    {
        TerminationCprByAge = new[] { cpr },
        TerminationSpeedPct = speed,
        DrawRateByAge = new[] { draw },
        BuyoutThresholdPct = 98,
        MaximumTermMonths = 600,
    };

    private static CalcCollateralRequest Request(ReverseMortgageAssumptionsDto? assumptions, params ReverseMortgageDto[] lines) => new()
    {
        ProjectionDate = CutOff,
        Assets = lines.Select((l, i) => new AssetDto
        {
            AssetName = $"line{i}",
            AssetId = $"line{i}",
            AssetType = "ReverseMortgageParticipation",
            GroupNum = "1",
            ReverseMortgage = l,
        }).ToList(),
        Assumptions = new AssumptionsDto { Cpr = 0, Cdr = 0, Severity = 0 },
        ReverseMortgageAssumptions = assumptions,
    };

    private static List<PeriodCashflowDto> Rows(CalcCollateralRequest request)
    {
        var result = new CalcCollateralController(NullLogger<CalcCollateralController>.Instance).Calculate(request);
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeOfType<CalcCollateralResponse>().Subject.Cashflows;
    }

    private static string Refusal(CalcCollateralRequest request)
    {
        var result = new CalcCollateralController(NullLogger<CalcCollateralController>.Instance).Calculate(request);
        var bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        return bad.Value!.GetType().GetProperty("error")!.GetValue(bad.Value)!.ToString()!;
    }

    [Fact]
    public void With_no_terminations_and_no_draws_the_participation_compounds_at_its_rate_less_the_margin_and_pays_nothing()
    {
        var rows = Rows(Request(Assumptions(), Line()));

        var monthly = (0.06 - 0.005) / 12;
        rows[0].AccruedInterest.Should().BeApproximately(100_000 * monthly, 1e-9);
        rows[11].Balance.Should().BeApproximately(100_000 * Math.Pow(1 + monthly, 12), 1e-6);
        rows.Take(12).Should().OnlyContain(r => r.UnscheduledPrincipal == 0 && r.Interest == 0);
        // The loan accrues the note rate plus the MIP.
        rows[0].ReverseMortgage!.LoanBalance.Should().BeApproximately(150_000 * (1 + 0.065 / 12), 1e-9);
    }

    [Fact]
    public void Cash_is_the_balance_before_plus_the_interest_accrued_less_the_balance_after_in_every_period()
    {
        var rows = Rows(Request(Assumptions(cpr: 8, draw: 5),
            Line(l => { l.AvailableLineOfCredit = 200_000; l.MonthlyServicingFee = 35; l.LoanBalance = 600_000; })));

        rows.Should().NotBeEmpty();
        foreach (var r in rows)
            (r.BeginBalance + r.AccruedInterest!.Value - r.UnscheduledPrincipal - r.Balance)
                .Should().BeApproximately(0, 1e-6);
        rows.Last().Balance.Should().Be(0);
    }

    [Fact]
    public void A_termination_pays_the_same_fraction_of_the_participation_as_of_the_loan()
    {
        var rows = Rows(Request(Assumptions(cpr: 12), Line()));

        var smm = 1 - Math.Pow(1 - 0.12, 1.0 / 12);
        var participation = 100_000 * (1 + 0.055 / 12);
        var loan = 150_000 * (1 + 0.065 / 12);
        rows[0].UnscheduledPrincipal.Should().BeApproximately(smm * participation, 1e-9);
        rows[0].Balance.Should().BeApproximately((1 - smm) * participation, 1e-9);
        rows[0].ReverseMortgage!.LoanBalance.Should().BeApproximately((1 - smm) * loan, 1e-9);
    }

    [Fact]
    public void Unscheduled_draws_stop_at_the_available_line_and_the_first_years_cap_binds_through_age_12()
    {
        // The draw rate would draw far more than the line holds.
        var capped = Rows(Request(Assumptions(draw: 50), Line(l => l.AvailableLineOfCredit = 1_000)));
        capped[0].ReverseMortgage!.UnscheduledDraws.Should().BeApproximately(1_000, 1e-9);
        capped.Skip(1).Take(24).Sum(r => r.ReverseMortgage!.UnscheduledDraws).Should().BeLessThan(1e-6);

        // A line 3 months old with a first-year cap of 500: the cap binds until its age passes 12.
        var young = Line(l => { l.Age = 3; l.AvailableLineOfCredit = 100_000; l.InitialAvailableLineOfCredit = 500; });
        var rows = Rows(Request(Assumptions(draw: 20), young));
        rows.Take(9).Sum(r => r.ReverseMortgage!.UnscheduledDraws).Should().BeLessThan(520);
        rows[9].ReverseMortgage!.UnscheduledDraws.Should().BeGreaterThan(10_000, "age 13 is past the first year");

        // Without a first-year restriction the first month draws in full.
        var free = Rows(Request(Assumptions(draw: 20),
            Line(l => { l.Age = 3; l.AvailableLineOfCredit = 100_000; l.InitialAvailableLineOfCredit = null; })));
        free[0].ReverseMortgage!.UnscheduledDraws.Should().BeApproximately(1_000_000 * (1 - Math.Pow(0.8, 1.0 / 12)), 1e-6);
    }

    [Fact]
    public void The_first_years_cap_is_a_fixed_dollar_amount_and_does_not_grow_with_the_loan()
    {
        // Exhibit A's Initial Available Line of Credit is "the aggregate of the lines of credit available to
        // borrowers ... during the first twelve month disbursement period": a dollar cap. A line aged 3 drawing
        // about $100 a month against a $500 cap draws exactly $500 over its first year, never the cap grown at
        // the loan's rate (the available line grows; this does not).
        var annual = 1 - Math.Pow(1 - 100.0 / 1_000_000, 12);
        var line = Line(l => { l.Age = 3; l.AvailableLineOfCredit = 100_000; l.InitialAvailableLineOfCredit = 500; });
        var rows = Rows(Request(Assumptions(draw: annual * 100), line));

        // Ages 4 through 12 are the first nine months; the cap is reached in the fifth and holds.
        var firstYear = rows.Take(9).Select(r => r.ReverseMortgage!.UnscheduledDraws).ToList();
        firstYear.Sum().Should().BeApproximately(500, 1e-9);
        firstYear.Take(4).Should().OnlyContain(d => Math.Abs(d - 100) < 1e-6);
        firstYear.Skip(5).Should().OnlyContain(d => d < 1e-9, "the cap is spent and does not grow back");
        rows[9].ReverseMortgage!.UnscheduledDraws.Should().BeApproximately(100, 1e-6, "age 13 is past the first year");
    }

    [Fact]
    public void The_buyout_pays_the_whole_participation_in_the_month_the_loan_first_reaches_the_threshold()
    {
        // 97.0% of the claim amount, growing at 6.5% a year: 97.5% after one month, 98.05% after two.
        var rows = Rows(Request(Assumptions(), Line(l => l.LoanBalance = 970_000)));

        rows.Should().HaveCount(2);
        rows[0].ReverseMortgage!.LinesBoughtOut.Should().Be(0);
        rows[0].UnscheduledPrincipal.Should().Be(0);
        rows[1].ReverseMortgage!.LinesBoughtOut.Should().Be(1);
        rows[1].UnscheduledPrincipal.Should().BeApproximately(100_000 * Math.Pow(1 + 0.055 / 12, 2), 1e-6);
        rows[1].ReverseMortgage!.BuyoutCash.Should().Be(rows[1].UnscheduledPrincipal);
        rows[1].Balance.Should().Be(0);
    }

    [Fact]
    public void A_line_still_outstanding_at_the_maximum_term_is_bought_out()
    {
        var rows = Rows(Request(Assumptions(), Line(l => l.Age = 597)));

        rows.Should().HaveCount(3, "age 600 is reached in the third month");
        rows[2].ReverseMortgage!.LinesBoughtOut.Should().Be(1);
    }

    [Fact]
    public void An_adjustable_rate_resets_within_its_floor_its_lifetime_cap_and_its_annual_cap()
    {
        ReverseMortgageDto Adjustable(double grossRate) => Line(l =>
        {
            l.RateType = "ADJUSTABLE";
            l.GrossRate = grossRate;
            l.Index = "Libor12M";
            l.GrossMargin = 2.0;
            l.LifetimeFloor = 3.0;
            l.LifetimeCap = 10.0;
            l.ResetFrequency = "ANNUAL";
            l.MonthsToNextReset = 2;
            l.AnnualAdjustmentCap = 2.0;
            l.LoanBalance = 100_000;
        });

        // Index 10%: the target 12% is reached 2% a year, then held at the 10% lifetime cap.
        var high = Request(Assumptions(), Adjustable(4.0));
        high.MarketRates = new Dictionary<string, List<double[]>> { ["Libor12M"] = new() { new[] { 0.0, 10.0 } } };
        var rows = Rows(high);
        rows[1].Wac.Should().BeApproximately(4.0, 1e-9);
        rows[2].Wac.Should().BeApproximately(6.0, 1e-9);
        rows[13].Wac.Should().BeApproximately(6.0, 1e-9);
        rows[14].Wac.Should().BeApproximately(8.0, 1e-9);
        rows[26].Wac.Should().BeApproximately(10.0, 1e-9);
        rows[38].Wac.Should().BeApproximately(10.0, 1e-9);

        // Index 0%: the 2% target is held at the 3% floor.
        var low = Request(Assumptions(), Adjustable(3.5));
        low.MarketRates = new Dictionary<string, List<double[]>> { ["Libor12M"] = new() { new[] { 0.0, 0.0 } } };
        Rows(low)[2].Wac.Should().BeApproximately(3.0, 1e-9);
    }

    [Fact]
    public void The_share_in_the_trust_scales_every_amount()
    {
        var whole = Rows(Request(Assumptions(cpr: 10), Line()));
        var half = Rows(Request(Assumptions(cpr: 10), Line(l => l.ShareInTrust = 0.5)));

        half[5].UnscheduledPrincipal.Should().BeApproximately(whole[5].UnscheduledPrincipal / 2, 1e-9);
        half[5].Balance.Should().BeApproximately(whole[5].Balance / 2, 1e-9);
        half[5].AccruedInterest!.Value.Should().BeApproximately(whole[5].AccruedInterest!.Value / 2, 1e-9);
    }

    [Fact]
    public void Each_assumption_the_document_states_is_required_and_never_defaulted()
    {
        var assumptions = Assumptions();
        assumptions.BuyoutThresholdPct = null;
        Refusal(Request(assumptions, Line())).Should().Contain("buyoutThresholdPct");

        Refusal(Request(null, Line())).Should().Contain("reverseMortgageAssumptions");
    }

    [Fact]
    public void A_request_mixing_participations_and_forward_loans_is_refused_naming_the_loans()
    {
        var request = Request(Assumptions(), Line());
        request.Assets.Add(new AssetDto { AssetName = "fwd", AssetId = "fwd", InterestRateType = "FRM", CurrentBalance = 1 });

        Refusal(request).Should().Contain("fwd is a forward loan");
    }

    [Fact]
    public void An_adjustable_line_on_an_index_the_curves_leave_out_is_refused_naming_it()
    {
        var request = Request(Assumptions(), Line(l =>
        {
            l.RateType = "ADJUSTABLE";
            l.Index = "Libor12M";
            l.GrossMargin = 2;
            l.LifetimeFloor = 2;
            l.LifetimeCap = 10;
            l.ResetFrequency = "MONTHLY";
            l.MonthsToNextReset = 0;
        }));
        request.MarketRates = new Dictionary<string, List<double[]>> { ["Sofr30Avg"] = new() { new[] { 0.0, 4.0 } } };

        Refusal(request).Should().Contain("Libor12M");
    }

    [Fact]
    public void A_monthly_reset_with_an_annual_cap_is_refused()
    {
        var request = Request(Assumptions(), Line(l =>
        {
            l.RateType = "ADJUSTABLE";
            l.Index = "Libor12M";
            l.GrossMargin = 2;
            l.LifetimeFloor = 2;
            l.LifetimeCap = 10;
            l.ResetFrequency = "MONTHLY";
            l.MonthsToNextReset = 0;
            l.AnnualAdjustmentCap = 2;
        }));

        Refusal(request).Should().Contain("annual adjustment cap");
    }

    [Fact]
    public void Reverse_mortgage_assumptions_without_a_participation_are_refused()
    {
        var request = new CalcCollateralRequest
        {
            ProjectionDate = CutOff,
            Assets = new() { new AssetDto { AssetName = "fwd", InterestRateType = "FRM", CurrentBalance = 1, OriginalBalance = 1, OriginalAmortizationTerm = 360 } },
            ReverseMortgageAssumptions = Assumptions(),
        };

        Refusal(request).Should().Contain("no reverse mortgage participation");
    }
}

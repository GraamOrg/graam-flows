using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     The yield solver searches -100% to 10,000,000%, and below -100% as far as a yield that
///     compounds more than once a year goes (-200% semiannual, -1,200% monthly). When no yield in that range hits the price,
///     it used to return -100 as if it were the answer: a residual on a 1% OC sliver, paying
///     about 37x its face, priced at 100 came back "yielding -100%". A yield the solver did not
///     find is now a refusal that says which side of the range it lies on.
///
///     The top was 1,000% until #216: an interest-only class on a large notional, priced at a
///     fraction of a point, prints yields in the thousands of percent, and those were refused.
///     A yield up to 1,000% is still solved on exactly the path it was, so it is unchanged.
/// </summary>
public class UnsolvedYieldIsRefusedTests
{
    private static readonly DateTime Settle = new(2026, 10, 29);

    private static ActionResult<PricingResponse> PriceAt(double price, double balance,
        IEnumerable<(int Month, double Interest, double Principal)> flows)
        => new PricingController(NullLogger<PricingController>.Instance).Stats(
            PriceRequest(price, balance, flows));

    private static PricingRequest PriceRequest(double price, double balance,
        IEnumerable<(int Month, double Interest, double Principal)> flows)
    {
        var remaining = balance;
        var cashflows = flows.Select(f =>
        {
            remaining -= f.Principal;
            return new CashflowEntryDto
            {
                Date = Settle.AddMonths(f.Month),
                Interest = f.Interest,
                Principal = f.Principal,
                Balance = remaining
            };
        }).ToList();
        var request = new PricingRequest
        {
            Cashflows = cashflows,
            Params = new PricingParamsDto
            {
                InputType = "price",
                InputValue = price,
                SettleDate = Settle,
                Balance = balance,
                DayCount = "30/360",
                Compounding = "SemiAnnual"
            }
        };
        return request;
    }

    private static string RefusalOf(ActionResult<PricingResponse> result)
        => result.Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value!.ToString()!;

    private static PricingResponse Solved(ActionResult<PricingResponse> result)
        => result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should()
            .BeOfType<PricingResponse>().Subject;

    private static ActionResult<PricingResponse> PriceAtYield(double yield, double balance,
        IEnumerable<(int Month, double Interest, double Principal)> flows)
    {
        var request = PriceRequest(0, balance, flows);
        request.Params.InputType = "yield";
        request.Params.InputValue = yield;
        return new PricingController(NullLogger<PricingController>.Instance).Stats(request);
    }

    [Fact]
    public void AResidualWorthFarMoreThanItsFaceIsRefusedAsAboveTheRange()
    {
        // 4,000 of face collecting 2,000,000 a month for ten years: 500x its face every month.
        var flows = Enumerable.Range(1, 120)
            .Select(m => (m, 2_000_000.0, m == 120 ? 4_000.0 : 0.0));

        var refusal = RefusalOf(PriceAt(100, 4_000, flows));

        refusal.Should().Contain("yields more than 10,000,000%");
        refusal.Should().Contain("per 100 of the 4,000 balance");
    }

    [Fact]
    public void AYieldAboveTheOldTopOfTheRangeIsNowSolved()
    {
        // 4,000,000 of face collecting 2,000,000 a month for ten years, face back at the end, at
        // 100: half its face a month. Refused until #216 ("yields more than 1,000%"); it is a
        // yield in the thousands of percent, and pricing the stream back at it gives 100.
        var flows = Enumerable.Range(1, 120)
            .Select(m => (m, 2_000_000.0, m == 120 ? 4_000_000.0 : 0.0)).ToList();

        var solved = Solved(PriceAt(100, 4_000_000, flows)).Yield!.Value;

        solved.Should().BeInRange(1_000, 100_000);
        Solved(PriceAtYield(solved, 4_000_000, flows)).Price!.Value.Should().BeApproximately(100, 1e-6);
    }

    [Theory]
    // The answers the solver gave before #216 widened the range, to the last digit printed.
    [InlineData(100.0, 6.075570092361531)]
    [InlineData(98.5, 6.435633472122131)]
    public void AnOrdinaryYieldIsUnchanged(double price, double before)
    {
        // A 6% monthly-pay bullet: the solve inside the old range is the one it always was.
        var flows = Enumerable.Range(1, 60)
            .Select(m => (m, 1_000_000 * 0.06 / 12, m == 60 ? 1_000_000.0 : 0.0));

        Solved(PriceAt(price, 1_000_000, flows)).Yield!.Value.Should().BeApproximately(before, 1e-6);
    }

    [Fact]
    public void AnInterestOnlyStreamsYieldIsUnchanged()
    {
        // An interest-only strip of 1.5% on a notional paying down 1.5% a month, at 4.40625.
        var flows = Enumerable.Range(1, 360)
            .Select(m => (m, 100_000_000 * Math.Pow(0.985, m) * 0.015 / 12, 0.0));

        Solved(PriceAt(4.40625, 100_000_000, flows)).Yield!.Value
            .Should().BeApproximately(16.042731608014027, 1e-6);
    }

    [Fact]
    public void AStreamWorthAlmostNothingIsRefusedAsBelowTheRange()
    {
        // 1,000,000 of face that returns 1 dollar in one month: a loss no semiannual rate reaches
        // before a half year keeps less than a billionth of its value.
        var refusal = RefusalOf(PriceAt(100, 1_000_000, new[] { (1, 0.0, 1.0) }));

        refusal.Should().Contain("yields less than -200%");
    }

    [Theory]
    // Two Ginnie Mae interest-only classes print yields of -123.2% and -108.2%, bond-equivalent.
    [InlineData("SemiAnnual", -123.2)]
    [InlineData("SemiAnnual", -108.2)]
    [InlineData("SemiAnnual", -180.0)]
    [InlineData("Monthly", -111.0)]
    [InlineData("Monthly", -124.0)]
    [InlineData("Quarterly", -350.0)]
    public void AYieldBelowMinusHundredIsSolved(string compounding, double yield)
    {
        // An interest-only strip of 0.5% on a notional that pays down 12% a month.
        var flows = Enumerable.Range(1, 360)
            .Select(m => (m, 66_000_000 * Math.Pow(0.88, m) * 0.005 / 12, 0.0)).ToList();
        var priced = PriceRequest(0, 66_000_000, flows);
        priced.Params.InputType = "yield";
        priced.Params.InputValue = yield;
        priced.Params.Compounding = compounding;
        var controller = new PricingController(NullLogger<PricingController>.Instance);
        var price = Solved(controller.Stats(priced)).Price!.Value;

        var back = PriceRequest(price, 66_000_000, flows);
        back.Params.Compounding = compounding;

        Solved(controller.Stats(back)).Yield!.Value.Should().BeApproximately(yield, 1e-4);
    }

    [Fact]
    public void AYieldInsideTheRangeIsStillSolved()
    {
        // A 6% monthly-pay bullet at par: 6.0755% quoted semiannual.
        var flows = Enumerable.Range(1, 60)
            .Select(m => (m, 1_000_000 * 0.06 / 12, m == 60 ? 1_000_000.0 : 0.0));

        var ok = PriceAt(100, 1_000_000, flows).Result.Should().BeOfType<OkObjectResult>().Subject;

        ok.Value.Should().BeOfType<PricingResponse>().Subject.Yield.Should().BeApproximately(6.0755, 0.001);
    }
}

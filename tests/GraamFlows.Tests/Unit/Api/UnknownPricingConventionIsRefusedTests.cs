using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using GraamFlows.Objects.TypeEnum;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A day count or compounding the pricing API does not know is refused with 400, naming what it
///     accepts. Before, a typo fell to Actual/360, Compounded or Semiannual and came back 200, priced
///     on a convention nobody asked for.
/// </summary>
public class UnknownPricingConventionIsRefusedTests
{
    private static PricingRequest Request(string dayCount, string compounding)
    {
        const double face = 1_000_000;
        var firstPay = new DateTime(2027, 4, 20);
        var cashflows = Enumerable.Range(0, 12).Select(month => new CashflowEntryDto
        {
            Date = firstPay.AddMonths(month),
            Interest = face * 0.06 / 12,
            Principal = month == 11 ? face : 0,
            Balance = month == 11 ? 0 : face
        }).ToList();

        return new PricingRequest
        {
            Cashflows = cashflows,
            Params = new PricingParamsDto
            {
                InputType = "price",
                InputValue = 99.5,
                SettleDate = new DateTime(2027, 3, 31),
                Balance = face,
                DayCount = dayCount,
                Compounding = compounding
            }
        };
    }

    private static ActionResult<PricingResponse> Price(string dayCount, string compounding)
        => new PricingController(NullLogger<PricingController>.Instance).Stats(Request(dayCount, compounding));

    private static string Refusal(ActionResult<PricingResponse> result)
    {
        var bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        return bad.Value!.GetType().GetProperty("error")!.GetValue(bad.Value)!.ToString()!;
    }

    [Theory]
    [InlineData("ACT/306")]
    [InlineData("30/36O")]
    [InlineData("")]
    public void AnUnknownDayCountIsRefusedNamingTheAcceptedOnes(string dayCount)
    {
        var error = Refusal(Price(dayCount, "SemiAnnual"));
        error.Should().Contain("Actual/360").And.Contain("30/360 SIA");
    }

    [Theory]
    [InlineData("SemiAnual")]
    [InlineData("weekly")]
    public void AnUnknownCompoundingIsRefusedNamingTheAcceptedOnes(string compounding)
    {
        var error = Refusal(Price("30/360", compounding));
        error.Should().Contain($"'{compounding}'").And.Contain("SemiAnnual");
    }

    [Theory]
    [InlineData("Simple")]
    [InlineData("Continuous")]
    [InlineData("Compounded")]
    [InlineData("Annual")]
    [InlineData("Annually")]
    [InlineData("SemiAnnual")]
    [InlineData("Semiannually")]
    [InlineData("Quarterly")]
    [InlineData("Monthly")]
    public void EachKnownCompoundingIsPriced(string compounding)
        => Price("30/360", compounding).Result.Should().BeOfType<OkObjectResult>();

    [Fact]
    public void AnnuallyIsReadAsAnnualCompounding()
    {
        // "Annually" read Annual frequency but fell to the compounding default; both now name it.
        PricingController.GetCompounding("Annually").Should().Be(CompoundingTypeEnum.Compounded);
        PricingController.GetFrequency("Annually").Should().Be(FrequencyTypeEnum.Annual);
    }
}

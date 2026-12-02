using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using GraamFlows.Util.Calender;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A price reads a class's day count as the waterfall does. "30/360 SIA" (US securities: the last
///     day of February is the 30th) was missing from the pricing API's day counters and fell to its
///     Actual/360 default, so a class accruing 30/360 SIA was discounted Actual/360 and its yield came
///     out about 365/360 off. It is now <c>Thirty360Sia</c>: the same as 30/360 except where a period
///     starts on the last day of February.
/// </summary>
public class PricingReadsThirty360SiaTests
{
    // 1,000,000 of face at 6%, paid monthly on the 20th for ten years and repaid at the end.
    private static PricingRequest Request(string dayCount, DateTime settle, DateTime firstPay)
    {
        const double face = 1_000_000;
        var cashflows = new List<CashflowEntryDto>();
        for (var month = 0; month < 120; month++)
        {
            var last = month == 119;
            cashflows.Add(new CashflowEntryDto
            {
                Date = firstPay.AddMonths(month),
                Interest = face * 0.06 / 12,
                Principal = last ? face : 0,
                Balance = last ? 0 : face
            });
        }

        return new PricingRequest
        {
            Cashflows = cashflows,
            Params = new PricingParamsDto
            {
                InputType = "price",
                InputValue = 99.5,
                SettleDate = settle,
                Balance = face,
                DayCount = dayCount,
                Compounding = "SemiAnnual"
            }
        };
    }

    private static PricingResponse Priced(PricingRequest request)
        => new PricingController(NullLogger<PricingController>.Instance).Stats(request)
            .Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should()
            .BeOfType<PricingResponse>().Subject;

    [Fact]
    public void A30360SiaClassIsPricedAs30360WhereNoPeriodStartsOnFebruarysLastDay()
    {
        var settle = new DateTime(2027, 3, 31);
        var firstPay = new DateTime(2027, 4, 20);

        var sia = Priced(Request("30/360 SIA", settle, firstPay));
        var bond = Priced(Request("30/360", settle, firstPay));
        var act360 = Priced(Request("ACT/360", settle, firstPay));

        sia.Yield.Should().Be(bond.Yield);
        sia.Yield!.Value.Should().NotBeApproximately(act360.Yield!.Value, 1e-3);
    }

    [Fact]
    public void ASettlementOnFebruarysLastDayIsCountedAsTheThirtieth()
    {
        // Settling on February 29 with the first payment on March 20: 20 days on US securities'
        // count, 21 on 30/360. The cash arrives a day sooner, so the same price is a higher yield.
        var leapEnd = new DateTime(2028, 2, 29);
        var firstPay = new DateTime(2028, 3, 20);
        Priced(Request("30/360 SIA", leapEnd, firstPay)).Yield!.Value.Should()
            .BeGreaterThan(Priced(Request("30/360", leapEnd, firstPay)).Yield!.Value);

        // February 28 of a leap year is not February's last day: no difference.
        var notEnd = new DateTime(2028, 2, 28);
        Priced(Request("30/360 SIA", notEnd, firstPay)).Yield.Should()
            .Be(Priced(Request("30/360", notEnd, firstPay)).Yield);
    }

    [Theory]
    [InlineData("30/360 SIA")]
    [InlineData("30/360SIA")]
    [InlineData("thirty360sia")]
    public void EachSpellingOfTheSiaCountIsRead(string spelling)
    {
        var settle = new DateTime(2028, 2, 29);
        var firstPay = new DateTime(2028, 3, 20);
        Priced(Request(spelling, settle, firstPay)).Yield.Should()
            .Be(Priced(Request("30/360 SIA", settle, firstPay)).Yield);
    }

    [Fact]
    public void EveryNameTheWaterfallReadsIsPricedOnTheSameCounter()
    {
        // The waterfall reads a class's day count through CalendarFactory; a name it knows that the
        // pricing API did not fell to Actual/360 without a word. Any name added there is covered here.
        CalendarFactory.DayCounterNames.Should().HaveCountGreaterThan(30);
        foreach (var name in CalendarFactory.DayCounterNames)
        foreach (var spelling in new[] { name, name.ToUpperInvariant() })
            PricingController.GetDayCounter(spelling).GetType().Should()
                .Be(CalendarFactory.GetDayCounter(spelling).GetType(), $"\"{spelling}\" is read by the waterfall");
    }

    [Fact]
    public void ANameTheWaterfallDoesNotKnowIsStillRefusedThere()
    {
        var read = () => CalendarFactory.GetDayCounter("no such count");
        read.Should().Throw<ArgumentException>();
        CalendarFactory.TryGetDayCounter("no such count").Should().BeNull();
    }
}

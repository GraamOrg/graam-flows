using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     The accrued interest a buyer pays at settlement is the coupon's: the first payment's interest,
///     scaled by the days accrued. An interest-only class paid its trust's prepayment penalties
///     carries them in its interest (<c>TrancheCashflow.PrepaymentPenalty</c> is "already in
///     Interest"), so the accrued was scaled off coupon plus penalties and the class was bought too
///     dear: a yield struck at "price plus accrued interest" came out low, by more the faster the
///     prepayments. A cash flow may now say which part of its interest is penalties
///     (<see cref="CashflowEntryDto.PrepaymentPenalty" />); it is counted in the cash and left out of
///     the accrued.
/// </summary>
public class AccruedExcludesPrepaymentPenaltyTests
{
    // An IO on a 100,000,000 notional at 1.2%: 100,000 of coupon a month. It accrues over the calendar
    // month before a payment on the 16th (15 days' delay) and settles on the 30th: 29 of 30 days.
    private const double Notional = 100_000_000;
    private const double Coupon = 100_000;
    private static readonly DateTime Settle = new(2026, 10, 30);
    private static readonly DateTime FirstPay = new(2026, 11, 16);

    private static PricingRequest Request(double price, double firstPenalty, bool sendPenalty)
    {
        var balance = Notional;
        var cashflows = new List<CashflowEntryDto>();
        for (var month = 0; month < 120; month++)
        {
            var penalty = month == 0 ? firstPenalty : 0;
            var nextBalance = balance * 0.98;
            cashflows.Add(new CashflowEntryDto
            {
                Date = FirstPay.AddMonths(month),
                Interest = Coupon * balance / Notional + penalty,
                Principal = 0,
                Balance = nextBalance,
                PrepaymentPenalty = sendPenalty ? penalty : 0
            });
            balance = nextBalance;
        }

        return new PricingRequest
        {
            Cashflows = cashflows,
            Params = new PricingParamsDto
            {
                InputType = "price",
                InputValue = price,
                SettleDate = Settle,
                Balance = Notional,
                DayCount = "30/360",
                Compounding = "SemiAnnual",
                StartAccrualPeriod = new DateTime(2026, 10, 16),
                PayDelay = 15,
                IsIo = true
            }
        };
    }

    private static PricingResponse Priced(PricingRequest request)
        => new PricingController(NullLogger<PricingController>.Instance).Stats(request)
            .Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should()
            .BeOfType<PricingResponse>().Subject;

    [Fact]
    public void TheAccruedIsTheCouponsAloneWhenTheFirstPaymentCarriesAPenalty()
    {
        // 40,000 of penalties paid with the first payment.
        var priced = Priced(Request(7.0, 40_000, sendPenalty: true));

        // 29/30 of the coupon's 100,000 on 100,000,000 of notional: 0.0966667 points.
        priced.AccruedInterest.Should().BeApproximately(100.0 * 29 / 30 * Coupon / Notional, 1e-9);
        priced.DirtyPrice.Should().BeApproximately(7.0 + 100.0 * 29 / 30 * Coupon / Notional, 1e-9);
    }

    [Fact]
    public void AFirstPaymentWithNoPenaltyAccruesAsBefore()
    {
        var withField = Priced(Request(7.0, 0, sendPenalty: true));
        var without = Priced(Request(7.0, 0, sendPenalty: false));

        withField.AccruedInterest.Should().Be(without.AccruedInterest);
        withField.AccruedInterest.Should().BeApproximately(100.0 * 29 / 30 * Coupon / Notional, 1e-9);
    }

    [Fact]
    public void APenaltyNotSaidToBeOneIsTakenAsInterestAsBefore()
    {
        // A caller that does not send the field: the whole first interest is accrued, as it was.
        var priced = Priced(Request(7.0, 40_000, sendPenalty: false));

        priced.AccruedInterest.Should().BeApproximately(100.0 * 29 / 30 * (Coupon + 40_000) / Notional, 1e-9);
    }

    [Fact]
    public void ThePenaltyIsStillCashToTheHolder()
    {
        // The yield at a price is the cash's: saying which part is a penalty does not move it.
        var said = Priced(Request(7.0, 40_000, sendPenalty: true));
        var unsaid = Priced(Request(7.0, 40_000, sendPenalty: false));
        var none = Priced(Request(7.0, 0, sendPenalty: true));

        said.Yield.Should().Be(unsaid.Yield);
        said.Yield.Should().BeGreaterThan(none.Yield!.Value);
    }
}

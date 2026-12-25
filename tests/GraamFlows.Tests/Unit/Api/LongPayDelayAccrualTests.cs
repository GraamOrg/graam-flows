using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     Accrued interest of a class paid for the second preceding month: a pay delay of 30 days or more is
///     whole months and the rest in days on 30/360, so the period is a full calendar month (the owner's
///     answer to #256). A shorter delay, and any other day count, is calendar days as before.
/// </summary>
public class LongPayDelayAccrualTests
{
    private const double Coupon = 500_000, Balance = 100_000_000;

    private static double Accrued(DateTime pay, DateTime settle, int delay, string dayCount) =>
        new PricingController(NullLogger<PricingController>.Instance).Stats(new PricingRequest
            {
                Cashflows = Enumerable.Range(0, 60).Select(i => new CashflowEntryDto
                {
                    Date = pay.AddMonths(i), Interest = Coupon, Principal = i == 59 ? Balance : 0,
                    Balance = i == 59 ? 0 : Balance
                }).ToList(),
                Params = new PricingParamsDto
                {
                    InputType = "yield", InputValue = 6, SettleDate = settle, Balance = Balance, DayCount = dayCount,
                    Compounding = "SemiAnnual", StartAccrualPeriod = pay.AddMonths(-1), PayDelay = delay
                }
            }).Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PricingResponse>()
            .Subject.AccruedInterest!.Value;

    [Fact]
    public void A_second_preceding_month_is_30_days_in_every_month_of_the_year()
    {
        for (var m = 0; m < 24; m++)
            foreach (var (payDay, delay) in new[] { (15, 44), (25, 54) })
            {
                var pay = new DateTime(2025, 1, payDay).AddMonths(m);
                var start = new DateTime(pay.Year, pay.Month, 1).AddMonths(-2);

                // Settling on the 11th: 10 of 30 days, whatever the length of the months between.
                Accrued(pay, start.AddDays(10), delay, "30/360").Should()
                    .BeApproximately(100 * Coupon / Balance * 10 / 30, 1e-9, "paid {0:d}, delay {1}", pay, delay);
            }
    }

    [Theory]
    [InlineData(14, "30/360")]
    [InlineData(29, "30/360")]
    [InlineData(44, "Actual/360")]
    public void Any_other_delay_is_calendar_days(int delay, string dayCount)
    {
        var pay = new DateTime(2026, 6, 15);
        var (start, end) = (pay.AddMonths(-1).AddDays(-delay), pay.AddDays(-delay));
        var settle = start.AddDays(10);
        double Days(DateTime a, DateTime b) => dayCount == "30/360"
            ? (b.Year - a.Year) * 360 + (b.Month - a.Month) * 30 + b.Day - a.Day
            : (b - a).TotalDays;

        Accrued(pay, settle, delay, dayCount).Should()
            .BeApproximately(100 * Coupon / Balance * Days(start, settle) / Days(start, end), 1e-9);
    }
}

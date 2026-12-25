using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     Classes of one deal first paid on different days of a month (graam-flows#254, #250). When the
///     engine moves a stub month onto the pay schedule it caps the first accrual at one period, counted
///     back from each class's own first Payment Date and not from the first class's. An invented deal.
/// </summary>
public class FirstAccrualOwnPayDayTests
{
    private const double Balance = 50_000_000, Coupon = 6.0;
    private static readonly DateTime On16 = new(2026, 2, 16), On20 = new(2026, 2, 20), On25 = new(2026, 2, 25);

    private static TrancheDto Class(string name, DateTime firstPay, DateTime? dated = null) => new()
    {
        TrancheName = name, OriginalBalance = Balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = Coupon, FirstPayDate = firstPay, PayDay = firstPay.Day,
        PayFrequency = 12, DayCount = "30/360", FirstSettleDate = dated
    };

    /// <summary>First-period interest of each class, on a pool projected from the month before the first payment.</summary>
    private static Dictionary<string, double> FirstInterest(DateTime closing, params TrancheDto[] classes)
    {
        PayableStructureDto All() => new() { Type = "SEQ", Tranches = classes.Select(c => c.TrancheName).ToList() };
        for (var i = 0; i < classes.Length; i++)
            classes[i].SubordinationOrder = i;
        var balance = Balance * classes.Length;
        var collateral = new List<PeriodCashflowDto>();
        for (var i = 0; i < 100; i++)
        {
            var sched = Balance * classes.Length / 100;
            collateral.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = new DateTime(2026, 1, 1).AddMonths(i), GroupNum = "1",
                BeginBalance = balance, Balance = balance - sched, ScheduledPrincipal = sched,
                Interest = balance * 7.0 / 1200, NetInterest = balance * 7.0 / 1200, Wac = 7.0
            });
            balance -= sched;
        }

        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(new WaterfallRequest
        {
            ProjectionDate = new DateTime(2026, 1, 1),
            CollateralCashflows = collateral,
            Deal = new DealDto
            {
                DealName = "OWN_PAY_DAY_TEST", WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed", ClosingDate = closing, Tranches = classes.ToList(),
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    ExecutionOrder = new List<string>
                    {
                        "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN"
                    },
                    Steps = new List<WaterfallStepDto>
                    {
                        new() { Type = "INTEREST", Structure = All() },
                        new() { Type = "PRINCIPAL", Source = "scheduled", Default = All() },
                        new() { Type = "PRINCIPAL", Source = "unscheduled", Default = All() },
                        new() { Type = "PRINCIPAL", Source = "recovery", Default = All() },
                        new() { Type = "WRITEDOWN", Structure = All() }
                    }
                }
            }
        });
        var response = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<WaterfallResponse>().Subject;
        return classes.ToDictionary(c => c.TrancheName, c => response.TrancheCashflows[c.TrancheName][0].Interest);
    }

    private static double Days(int days) => Balance * Coupon / 100 * days / 360;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Each_class_accrues_one_month_to_its_own_first_payment_date(bool reversed)
    {
        // Closing two months before: every class's stub is longer than a period and is capped.
        var classes = new[] { Class("D20", On20), Class("D16", On16), Class("D25", On25) };
        if (reversed)
            Array.Reverse(classes);

        var interest = FirstInterest(new DateTime(2025, 12, 10), classes);

        interest.Values.Should().AllSatisfy(i => i.Should().BeApproximately(Days(30), 0.01),
            "30/360 counts 30 days from a day of one month to the same day of the next");
    }

    [Fact]
    public void A_class_dated_from_its_own_day_keeps_it()
    {
        // "From the 16th day of the month preceding the month of the related Distribution Date", in a deal
        // closing on the 30th: the class is dated January 16 and the others from the 20th.
        var interest = FirstInterest(new DateTime(2026, 1, 30),
            Class("D20", On20, On20.AddMonths(-1)), Class("D16", On16, On16.AddMonths(-1)));

        interest["D16"].Should().BeApproximately(Days(30), 0.01);
        interest["D20"].Should().BeApproximately(Days(30), 0.01);
    }

    [Fact]
    public void A_short_first_period_is_still_short()
    {
        var interest = FirstInterest(new DateTime(2026, 1, 30), Class("D20", On20), Class("D16", On16));

        interest["D20"].Should().BeApproximately(Days(20), 0.01);
        interest["D16"].Should().BeApproximately(Days(16), 0.01);
    }
}

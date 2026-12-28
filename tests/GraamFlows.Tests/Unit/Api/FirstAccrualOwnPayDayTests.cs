using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     The first accrual period of classes of one deal first paid on different days of a month
///     (graam-flows#254, #250): from the date each class states, or closing, to its own accrual end,
///     <c>payDelay</c> days before its first Payment Date. Nothing shortens it. An invented deal.
/// </summary>
public class FirstAccrualOwnPayDayTests
{
    private const double Balance = 50_000_000, Coupon = 6.0;
    private static readonly DateTime On16 = new(2026, 2, 16), On20 = new(2026, 2, 20), On25 = new(2026, 2, 25);

    private static TrancheDto Class(string name, DateTime firstPay, DateTime? dated = null, int payDelay = 0) => new()
    {
        TrancheName = name, OriginalBalance = Balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = Coupon, FirstPayDate = firstPay, PayDay = firstPay.Day,
        PayFrequency = 12, DayCount = "30/360", FirstSettleDate = dated, PayDelay = payDelay
    };

    /// <summary>First-period interest of each class, on a pool projected from the month before the first payment.</summary>
    private static Dictionary<string, double> FirstInterest(DateTime closing, params TrancheDto[] classes) =>
        Rows(closing, classes).ToDictionary(kv => kv.Key, kv => kv.Value[0].Interest);

    private static Dictionary<string, List<TrancheCashflowDto>> Rows(DateTime closing, params TrancheDto[] classes)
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
        return classes.ToDictionary(c => c.TrancheName, c => response.TrancheCashflows[c.TrancheName]);
    }

    private static double Days(int days) => Balance * Coupon / 100 * days / 360;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_class_paid_after_its_period_ends_accrues_the_period_it_states(bool reversed)
    {
        // The calendar month of January, paid on the 16th, 20th or 25th of February.
        var january = new DateTime(2026, 1, 1);
        var classes = new[]
        {
            Class("D20", On20, january, 19), Class("D16", On16, january, 15), Class("D25", On25, january, 24)
        };
        if (reversed)
            Array.Reverse(classes);

        var interest = FirstInterest(new DateTime(2026, 1, 30), classes);

        interest.Values.Should().AllSatisfy(i => i.Should().BeApproximately(Days(30), 0.01));
    }

    [Fact]
    public void A_delay_of_a_month_or_more_is_a_calendar_month_back()
    {
        // December, paid on February 15: the second preceding calendar month.
        var interest = FirstInterest(new DateTime(2025, 12, 30),
            Class("A", new DateTime(2026, 2, 15), new DateTime(2025, 12, 1), 44));

        interest["A"].Should().BeApproximately(Days(30), 0.01);
    }

    [Fact]
    public void Only_the_first_period_ends_before_its_payment()
    {
        // From the second on, the days from one Payment Date to the next are the period's.
        var rows = Rows(new DateTime(2026, 1, 30), Class("D25", On25, new DateTime(2026, 1, 1), 24))["D25"];

        rows.Take(6).Select(r => r.AccrualDays).Should().AllBeEquivalentTo(30);
    }

    [Fact]
    public void A_long_first_period_is_not_shortened()
    {
        // Closing December 10, first paid February 20: 70 days from closing, though the collateral that
        // funds it is re-dated a month at a time.
        var interest = FirstInterest(new DateTime(2025, 12, 10), Class("D20", On20), Class("D16", On16));

        interest["D20"].Should().BeApproximately(Days(70), 0.01);
        interest["D16"].Should().BeApproximately(Days(66), 0.01);
    }

    [Fact]
    public void A_delay_with_no_stated_start_leaves_the_period_from_closing_to_payment()
    {
        var interest = FirstInterest(new DateTime(2026, 1, 30), Class("D20", On20, payDelay: 19));

        interest["D20"].Should().BeApproximately(Days(20), 0.01);
    }

    [Fact]
    public void A_start_after_the_period_it_is_paid_for_is_refused()
    {
        // One month before the payment, with the delay of the second preceding month.
        var act = () => FirstInterest(new DateTime(2025, 12, 30),
            Class("A", new DateTime(2026, 2, 15), new DateTime(2026, 1, 15), 44));

        act.Should().Throw<Exception>();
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

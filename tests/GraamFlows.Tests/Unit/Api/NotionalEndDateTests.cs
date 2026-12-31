using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A notional that ends (<c>notionalEndDate</c>): a REMIC's "62.5% of KC for the first six Accrual
///     Periods and 0% thereafter" (GNMA 2010-029's IK). The notional follows its class until the first
///     cash-flow date on or after its end, is paid off whole on that date, and accrues no interest
///     after it. Without an end date, a notional is paid exactly as before.
/// </summary>
public class NotionalEndDateTests
{
    private static readonly DateTime FirstPayDate = new(2010, 4, 20);
    private const double ABalance = 80_000_000;
    private const double Share = 0.625;
    private const int Periods = 6;

    // Between period 5's and period 6's Distribution Dates: period 6 is the notional's last.
    private static readonly DateTime EndDate = FirstPayDate.AddMonths(Periods - 1).AddDays(-15);

    private static WaterfallRequest Request(DateTime? end) => new()
    {
        ProjectionDate = FirstPayDate.AddMonths(-1),
        CollateralCashflows = Collateral(),
        Deal = new DealDto
        {
            DealName = "NOTIONAL_END_DATE_TEST",
            WaterfallType = "ComposableStructure",
            ClosingDate = FirstPayDate.AddMonths(-1),
            Tranches = new List<TrancheDto>
            {
                new()
                {
                    TrancheName = "A",
                    OriginalBalance = ABalance,
                    TrancheType = "Offered",
                    CashflowType = "PI",
                    CouponType = "Fixed",
                    FixedCoupon = 4.0,
                    SubordinationOrder = 0,
                    FirstPayDate = FirstPayDate,
                    PayFrequency = 12,
                    PayDay = FirstPayDate.Day
                },
                new()
                {
                    TrancheName = "X",
                    OriginalBalance = Share * ABalance,
                    TrancheType = "Offered",
                    CashflowType = "IO",
                    CouponType = "Fixed",
                    FixedCoupon = 4.0,
                    ClassReference = "X",
                    NotionalReference = "A",
                    NotionalEndDate = end,
                    SubordinationOrder = 50,
                    FirstPayDate = FirstPayDate,
                    PayFrequency = 12,
                    PayDay = FirstPayDate.Day
                }
            },
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = new List<string>
                {
                    "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN"
                },
                Steps = new List<WaterfallStepDto>
                {
                    new() { Type = "INTEREST", Structure = Seq("A", "X") },
                    new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq("A") },
                    new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq("A") },
                    new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq("A") },
                    new() { Type = "WRITEDOWN", Structure = Seq("A") }
                }
            }
        }
    };

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static List<PeriodCashflowDto> Collateral()
    {
        var periods = new List<PeriodCashflowDto>();
        var balance = ABalance;
        // Enough interest for A and X both, so no shortfall carries into later periods.
        const double wac = 7.0;
        for (var i = 0; i < 36 && balance > 1.0; i++)
        {
            var interest = balance * wac / 100 / 12;
            var scheduled = i == 35 ? balance : balance * 0.01;
            var unscheduled = i == 35 ? 0.0 : balance * 0.02;
            var end = balance - scheduled - unscheduled;
            periods.Add(new PeriodCashflowDto
            {
                Period = i + 1,
                CashflowDate = FirstPayDate.AddMonths(i),
                GroupNum = "1",
                BeginBalance = balance,
                Balance = end,
                ScheduledPrincipal = scheduled,
                UnscheduledPrincipal = unscheduled,
                Interest = interest,
                NetInterest = interest,
                Wac = wac
            });
            balance = end;
        }

        return periods;
    }

    private static WaterfallResponse Ok(WaterfallRequest request)
    {
        var ok = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request).Result
            .Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeOfType<WaterfallResponse>().Subject;
    }

    [Fact]
    public void An_ending_notional_follows_its_class_then_ends_after_its_last_period()
    {
        var cf = Ok(Request(EndDate)).TrancheCashflows;
        for (var i = 0; i < Periods - 1; i++)
            cf["X"][i].Balance.Should().BeApproximately(Share * cf["A"][i].Balance, 0.01, $"period {i + 1}");
        cf["X"][Periods - 1].Balance.Should().BeApproximately(0, 0.01, "the notional ends with its last period");
        cf["X"][Periods - 1].Interest.Should().BeApproximately(
            Share * cf["A"][Periods - 1].BeginBalance * 4.0 / 100 / 12, 1.0,
            "its last period accrues on the notional it began that period at");
        cf["X"].Skip(Periods).Sum(r => r.Interest).Should().BeApproximately(0, 0.01,
            "it accrues no interest after its last period");
        cf["X"].Sum(r => r.ScheduledPrincipal + r.UnscheduledPrincipal).Should().BeApproximately(0, 0.01,
            "a notional class is paid no principal");
    }

    [Fact]
    public void Without_an_end_date_a_notional_runs_as_before()
    {
        var cf = Ok(Request(null)).TrancheCashflows;
        for (var i = 0; i < cf["X"].Count; i++)
            cf["X"][i].Balance.Should().BeApproximately(Share * cf["A"][i].Balance, 0.01, $"period {i + 1}");
        cf["X"].Skip(Periods).Sum(r => r.Interest).Should().BeGreaterThan(0);
    }

    [Fact]
    public void An_end_date_before_the_first_period_ends_the_notional_at_once()
    {
        var cf = Ok(Request(FirstPayDate.AddMonths(-2))).TrancheCashflows;
        cf["X"][0].Balance.Should().BeApproximately(0, 0.01);
        cf["X"].Skip(1).Sum(r => r.Interest).Should().BeApproximately(0, 0.01);
    }

    [Fact]
    public void An_end_date_on_a_class_with_principal_is_refused()
    {
        var request = Request(EndDate);
        request.Deal.Tranches.Single(t => t.TrancheName == "A").NotionalEndDate = EndDate;
        var bad = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request).Result
            .Should().BeOfType<BadRequestObjectResult>().Subject;
        System.Text.Json.JsonSerializer.Serialize(bad.Value).Should().Contain("only a class paid on a notional has one that ends");
    }

    /// <summary>
    ///     An interest-only class received for notionals that end (a REMIC's MX class of two "for the first
    ///     36 Accrual Periods" strips) ends with them, its own notional stated on the classes they follow.
    /// </summary>
    [Fact]
    public void An_exchange_class_of_an_ending_notional_ends_with_it()
    {
        var cf = Ok(ExchangeRequest("A")).TrancheCashflows;
        for (var i = 0; i < Periods; i++)
        {
            cf["MX"][i].Balance.Should().BeApproximately(cf["X"][i].Balance, 0.01, $"period {i + 1}");
            cf["MX"][i].Interest.Should().BeApproximately(cf["X"][i].Interest, 0.01, $"period {i + 1}");
        }

        cf["MX"][Periods - 1].Balance.Should().BeApproximately(0, 0.01, "it ends when they do");
        cf["MX"].Skip(Periods).Sum(r => r.Interest).Should().BeApproximately(0, 0.01);
    }

    [Fact]
    public void An_end_date_on_an_exchange_class_that_states_no_notional_is_refused()
    {
        var bad = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(ExchangeRequest(null)).Result
            .Should().BeOfType<BadRequestObjectResult>().Subject;
        System.Text.Json.JsonSerializer.Serialize(bad.Value).Should().Contain("only a class paid on a notional has one that ends");
    }

    private static WaterfallRequest ExchangeRequest(string? follows)
    {
        var request = Request(EndDate);
        request.Deal.Tranches.Add(new TrancheDto
        {
            TrancheName = "MX",
            OriginalBalance = Share * ABalance,
            TrancheType = "Exchanged",
            CashflowType = "IO",
            CouponType = "Fixed",
            FixedCoupon = 4.0,
            ClassReference = "MX",
            NotionalReference = follows,
            NotionalEndDate = EndDate,
            SubordinationOrder = 60,
            FirstPayDate = FirstPayDate,
            PayFrequency = 12,
            PayDay = FirstPayDate.Day
        });
        request.Deal.ExchangeShares = new List<ExchangeShareDto>
        {
            new() { ExchangeTranche = "MX", Shares = new List<ExShareDto> { new() { TrancheName = "X", ShareAmount = 1.0 } } }
        };
        return request;
    }
}

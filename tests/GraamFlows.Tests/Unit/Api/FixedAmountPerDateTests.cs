using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A FIXED amount is one amount per payment date, whatever the principal it is paid from
///     (graam-flows#246): "1. Up to $1,000 in each month to BC until retired. 2. To BE until retired.
///     3. To BC until retired." These tests drive the DTO -> controller -> engine path, where each
///     principal source is a step with a structure of its own.
/// </summary>
public class FixedAmountPerDateTests
{
    private static readonly DateTime FirstPayDate = new(2026, 10, 16);

    private static TrancheDto Class(string name, double balance, int order) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = 4.0, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360"
    };

    private static PayableStructureDto Single(string t) => new() { Type = "SINGLE", Tranche = t };

    private static PayableStructureDto Seq(params string[] t) => new() { Type = "SEQ", Tranches = t.ToList() };

    private static PayableStructureDto Fixed(double amount, PayableStructureDto primary, PayableStructureDto overflow) =>
        new() { Type = "FIXED", FixedAmount = amount, Primary = primary, Overflow = overflow };

    private static PayableStructureDto Fixed(string variable, PayableStructureDto primary, PayableStructureDto overflow) =>
        new() { Type = "FIXED", FixedVariable = variable, Primary = primary, Overflow = overflow };

    private static ScheduledVariableDto Cap(DateTime begin, DateTime end, double value) => new()
        { VariableName = "CAP", BeginDate = begin, EndDate = end, Value = value, GroupNum = 1 };

    /// <summary>Each month's principal to each class, for the months' (scheduled, prepaid) principal.</summary>
    private static Dictionary<string, double[]> Run(PayableStructureDto principal, (string Name, double Balance)[] classes,
        (double Sched, double Unsched)[] months, params ScheduledVariableDto[] variables)
    {
        var names = classes.Select(c => c.Name).ToArray();
        var balance = classes.Sum(c => c.Balance);
        var collateral = new List<PeriodCashflowDto>();
        foreach (var (sched, unsched) in months)
        {
            collateral.Add(new PeriodCashflowDto
            {
                Period = collateral.Count + 1, CashflowDate = FirstPayDate.AddMonths(collateral.Count), GroupNum = "1",
                BeginBalance = balance, Balance = balance - sched - unsched, ScheduledPrincipal = sched,
                UnscheduledPrincipal = unsched, Interest = balance * 5.0 / 1200, NetInterest = balance * 5.0 / 1200, Wac = 5.0
            });
            balance -= sched + unsched;
        }

        var request = new WaterfallRequest
        {
            ProjectionDate = FirstPayDate.AddMonths(-1),
            CollateralCashflows = collateral,
            Deal = new DealDto
            {
                DealName = "FIXED_TEST",
                WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed",
                Tranches = classes.Select((c, i) => Class(c.Name, c.Balance, i)).ToList(),
                ScheduledVariables = variables.ToList(),
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    ExecutionOrder = new List<string>
                        { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" },
                    Steps = new List<WaterfallStepDto>
                    {
                        new() { Type = "INTEREST", Structure = Seq(names) },
                        new() { Type = "PRINCIPAL", Source = "scheduled", Default = principal },
                        new() { Type = "PRINCIPAL", Source = "unscheduled", Default = principal },
                        new() { Type = "PRINCIPAL", Source = "recovery", Default = principal },
                        new() { Type = "WRITEDOWN", Structure = Seq(names.Reverse().ToArray()) }
                    }
                }
            }
        };
        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);
        var response = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<WaterfallResponse>().Subject;
        return names.ToDictionary(n => n, n => response.TrancheCashflows[n].Take(months.Length)
            .Select(r => Math.Round(r.ScheduledPrincipal + r.UnscheduledPrincipal, 2)).ToArray());
    }

    private static readonly (string, double)[] TwoClasses = { ("BC", 50_000), ("BE", 50_000) };

    public static TheoryData<bool> ConstantAndVariable => new() { false, true };

    [Theory]
    [MemberData(nameof(ConstantAndVariable))]
    public void Scheduled_and_prepaid_principal_share_one_amount_and_a_short_month_is_not_made_up(bool variable)
    {
        var principal = variable ? Fixed("CAP", Single("BC"), Single("BE")) : Fixed(1_000, Single("BC"), Single("BE"));
        var paid = Run(principal, TwoClasses,
            new[] { (1_500.0, 1_500.0), (3_000.0, 0.0), (300.0, 200.0), (1_200.0, 1_200.0), (500.0, 700.0) },
            Cap(new DateTime(2026, 1, 1), new DateTime(2060, 12, 31), 1_000));

        paid["BC"].Should().Equal(1_000, 1_000, 500, 1_000, 1_000);
        paid["BE"].Should().Equal(2_000, 2_000, 0, 1_400, 200);
    }

    [Fact]
    public void Nested_amounts_pay_the_same_however_the_month_divides_between_sources()
    {
        // Up to 500 to BE and BD, then up to 1,000 to BC, then BE and BD, then BC.
        var principal = Fixed(500, Seq("BE", "BD"), Fixed(1_000, Single("BC"), Seq("BE", "BD")));
        var classes = new[] { ("BE", 5_000.0), ("BD", 5_000.0), ("BC", 50_000.0) };
        var totals = new[] { 2_000.0, 1_200, 9_000, 3_000 };

        var one = Run(principal, classes, totals.Select(t => (t, 0.0)).ToArray());
        var two = Run(principal, classes, totals.Select(t => (t * 0.4, t * 0.6)).ToArray());

        // Month 4 retires BE and BD with its first 500, so everything else is BC's.
        one["BC"].Should().Equal(1_000, 700, 1_000, 2_500);
        foreach (var name in one.Keys)
            two[name].Should().Equal(one[name], $"{name} is paid by the month's total");
    }

    [Fact]
    public void Principal_past_a_retired_support_returns_to_the_fixed_class()
    {
        var paid = Run(Fixed(1_000, Single("BC"), Single("BE")), new[] { ("BC", 50_000.0), ("BE", 1_500.0) },
            new[] { (1_500.0, 1_500.0), (1_500.0, 1_500.0) });

        paid["BC"].Should().Equal(1_500, 3_000);
        paid["BE"].Should().Equal(1_500, 0);
    }

    [Fact]
    public void An_amount_with_a_start_date_pays_nothing_before_its_row_of_zero_ends()
    {
        var paid = Run(Fixed("CAP", Single("BC"), Single("BE")), TwoClasses,
            Enumerable.Repeat((1_000.0, 1_000.0), 4).ToArray(),
            Cap(new DateTime(2026, 1, 1), new DateTime(2026, 11, 30), 0),
            Cap(new DateTime(2026, 12, 1), new DateTime(2060, 12, 31), 1_000));

        paid["BC"].Should().Equal(0, 0, 1_000, 1_000);
    }
}

using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A Modification Loss Priority in each collateral group: STACR 2019-FTR3 and 2019-FTR4 state
///     "with respect to each Reference Pool a separate hypothetical structure of Classes of Reference
///     Tranches", each with its own priorities. Two synthetic groups, each a senior (AH), a mezzanine
///     (M) and a first loss (B) class: the first priority is B's notional, the second M's interest.
/// </summary>
public class GroupModificationLossTests
{
    private static readonly DateTime First = new(2026, 6, 25), Closing = new(2026, 5, 25);
    private const double Senior = 90_000_000, Mezz = 9_000_000, Junior = 1_000_000;
    private const double MezzAccrual = Mezz * 0.06 / 12; // 45,000 a month

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static List<TrancheDto> Classes(string g) => new[]
        { ("AH", Senior, 0.0), ("M", Mezz, 6.0), ("B", Junior, 8.0) }.Select((c, i) => new TrancheDto
    {
        TrancheName = c.Item1 + g, OriginalBalance = c.Item2, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = c.Item3, SubordinationOrder = i, FirstPayDate = First,
        FirstSettleDate = Closing, PayFrequency = 12, PayDay = 25, DayCount = "30/360"
    }).ToList();

    private static List<WaterfallStepDto> Steps(string g)
    {
        var order = new[] { "AH" + g, "M" + g, "B" + g };
        return new List<WaterfallStepDto>
        {
            new()
            {
                Type = "MODIFICATION_LOSS", WriteUpTranche = "AH" + g,
                Rungs = new List<ModificationLossRungDto>
                {
                    new() { Effect = "NOTIONAL", Tranche = "B" + g },
                    new() { Effect = "INTEREST", Tranche = "M" + g }
                }
            },
            new() { Type = "INTEREST", Structure = Seq(order) },
            new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq(order) },
            new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq(order) },
            new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq(order) },
            new() { Type = "WRITEDOWN", Structure = Seq(order.Reverse().ToArray()) }
        };
    }

    private static PeriodCashflowDto Row(string g, double modificationLoss) => new()
    {
        Period = 1, CashflowDate = First, GroupNum = g, BeginBalance = Senior + Mezz + Junior,
        Balance = Senior + Mezz + Junior, Interest = 500_000, NetInterest = 500_000, Wac = 6,
        ModificationLoss = modificationLoss
    };

    private static ActionResult<WaterfallResponse> Run(double one, double two, Action<UnifiedWaterfallDto>? edit = null)
    {
        var waterfall = new UnifiedWaterfallDto
        {
            ExecutionOrder = new List<string>
            {
                "MODIFICATION_LOSS", "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED",
                "PRINCIPAL_RECOVERY", "WRITEDOWN"
            },
            Steps = Steps("1"),
            Groups = new List<GroupWaterfallDto> { new() { GroupNum = "2", Steps = Steps("2") } }
        };
        edit?.Invoke(waterfall);
        return new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(new WaterfallRequest
        {
            ProjectionDate = Closing, SettleDate = Closing,
            CollateralCashflows = new List<PeriodCashflowDto> { Row("1", one), Row("2", two) },
            Deal = new DealDto
            {
                DealName = "GROUP_MODIFICATION_TEST", WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed", ClosingDate = Closing,
                Tranches = Classes("1").Concat(Classes("2")).ToList(), UnifiedWaterfall = waterfall
            }
        });
    }

    private static TrancheCashflowDto Paid(ActionResult<WaterfallResponse> result, string name)
    {
        if (result.Result is BadRequestObjectResult bad)
            throw new Xunit.Sdk.XunitException(bad.Value?.ToString());
        var response = (WaterfallResponse)((OkObjectResult)result.Result!).Value!;
        return response.TrancheCashflows[name].First();
    }

    [Fact]
    public void Each_group_allocates_its_own_loss_down_its_own_priorities()
    {
        // Group 1's 400,000 stops at its first priority; group 2's 1,020,000 exhausts its own and
        // reaches its second. Neither touches the other's classes.
        var run = Run(400_000, 1_020_000);

        Paid(run, "B1").Balance.Should().BeApproximately(Junior - 400_000, 1);
        Paid(run, "AH1").Balance.Should().BeApproximately(Senior + 400_000, 1);
        Paid(run, "M1").ModificationLoss.Should().Be(0);
        Paid(run, "M1").Interest.Should().BeApproximately(MezzAccrual, 1);

        Paid(run, "B2").Balance.Should().BeApproximately(0, 1);
        Paid(run, "AH2").Balance.Should().BeApproximately(Senior + Junior, 1);
        Paid(run, "M2").ModificationLoss.Should().BeApproximately(20_000, 1);
        Paid(run, "M2").Interest.Should().BeApproximately(MezzAccrual - 20_000, 1);
    }

    [Fact]
    public void A_group_with_no_loss_is_untouched_by_the_others()
    {
        var run = Run(0, 1_020_000);

        Paid(run, "B1").Balance.Should().BeApproximately(Junior, 1);
        Paid(run, "AH1").Balance.Should().BeApproximately(Senior, 1);
        Paid(run, "M1").Interest.Should().BeApproximately(MezzAccrual, 1);
    }

    [Fact]
    public void A_priority_naming_another_groups_class_is_refused()
    {
        var run = Run(0, 0, w => w.Groups![0].Steps[0].Rungs![0].Tranche = "B1");

        run.Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value!.ToString().Should()
            .Contain("'B1' is named by the steps of groups 1 and 2");
    }

    [Fact]
    public void A_group_that_states_no_priorities_beside_one_that_does_is_refused()
    {
        var run = Run(0, 0, w => w.Groups![0].Steps.RemoveAt(0));

        run.Result.Should().NotBeOfType<OkObjectResult>();
    }
}

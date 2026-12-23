using System.Reflection;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using GraamFlows.Objects.DataObjects;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     HTTP wiring for a reserve account's target. `TrancheDto.ReserveConfig` binds on the
///     controller path and only the CLI copied it, so /api/Waterfall ran every reserve on the
///     no-config default: target = the funded balance, always capped at the notes. The request
///     looked obeyed, because a reserve funded at its target and capped at the notes comes out
///     the same either way. These post through `WaterfallController.Execute` and read the
///     reserve's own balance, on the three shapes where the default and the config disagree.
/// </summary>
public class ReserveConfigHttpWiringTests
{
    private static readonly DateTime Proj = new(2026, 6, 1);
    private const double Pool = 1_000_000;

    private static WaterfallRequest Request(double funded, ReserveAccountConfigDto? config,
        double? balanceAtIssuance = Pool, bool sendExecutionOrder = true, bool declareDeposit = true,
        double? ysoc = null)
    {
        var deal = new DealDto
        {
            DealName = "HTTP_RESERVE_TEST",
            WaterfallType = "Sequential",
            BalanceAtIssuance = balanceAtIssuance,
            Tranches = new List<TrancheDto>
            {
                new()
                {
                    TrancheName = "A", OriginalBalance = Pool, TrancheType = "Offered",
                    CashflowType = "PI", CouponType = "Fixed", FixedCoupon = 4.0,
                    SubordinationOrder = 1, FirstPayDate = Proj.AddMonths(1)
                },
                new()
                {
                    TrancheName = "RESERVE", OriginalBalance = funded, TrancheType = "CapFundsReserve",
                    CashflowType = "Reserve", CouponType = "None", SubordinationOrder = 2,
                    FirstPayDate = Proj.AddMonths(1), ReserveConfig = config
                },
                new()
                {
                    TrancheName = "CERT", OriginalBalance = 0, TrancheType = "Certificate",
                    CashflowType = "PI", CouponType = "None", SubordinationOrder = 3,
                    FirstPayDate = Proj.AddMonths(1)
                }
            },
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = sendExecutionOrder
                    ? new List<string>
                    {
                        "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED",
                        "PRINCIPAL_RECOVERY", "WRITEDOWN", "RESERVE_DEPOSIT", "EXCESS_RELEASE"
                    }
                    : null,
                Steps = new List<WaterfallStepDto>
                {
                    new() { Type = "INTEREST", Structure = Seq("A") },
                    new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq("A") },
                    new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq("A") },
                    new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq("A") },
                    new() { Type = "WRITEDOWN", Structure = Seq("A") },
                    new() { Type = "EXCESS_RELEASE", Structure = Seq("CERT") }
                }
            }
        };
        if (declareDeposit)
            deal.UnifiedWaterfall.Steps.Insert(5, new WaterfallStepDto { Type = "RESERVE_DEPOSIT" });
        if (ysoc is { } y)
        {
            // A flat YSOC of `y` on an OC target of zero: the reserve's step-down then reads the
            // Adjusted Pool Balance, the pool less `y`.
            deal.UnifiedWaterfall.Steps.Insert(deal.UnifiedWaterfall.Steps.Count - 1, new WaterfallStepDto
            {
                Type = "EXCESS_TURBO", Structure = Seq("A"),
                OcTarget = new OcTargetDto
                {
                    TargetPct = 0,
                    Ysoc = new YsocDto
                    {
                        Schedule = Enumerable.Range(0, 102).Select(i => new YsocAmountDto
                        {
                            Month = Proj.AddMonths(i).ToString("yyyy-MM"), Amount = y
                        }).ToList()
                    }
                }
            });
            deal.UnifiedWaterfall.ExecutionOrder?.Insert(deal.UnifiedWaterfall.ExecutionOrder.Count - 1, "EXCESS_TURBO");
        }

        // Straight-line amortization over 100 months at a 5% pool rate over a 4% note: about
        // 830 of excess in the first month, so a deposit is visible well before the pool is gone.
        var pool = new List<PeriodCashflowDto>();
        for (var p = 0; p < 100; p++)
        {
            var begin = Pool - 10_000.0 * p;
            pool.Add(new PeriodCashflowDto
            {
                CashflowDate = Proj.AddMonths(p),
                GroupNum = "1",
                BeginBalance = begin,
                Balance = begin - 10_000.0,
                ScheduledPrincipal = 10_000.0,
                UnscheduledPrincipal = 0,
                Interest = begin * 0.05 / 12.0,
                NetInterest = begin * 0.05 / 12.0
            });
        }

        return new WaterfallRequest { Deal = deal, CollateralCashflows = pool, ProjectionDate = Proj };
    }

    private static PayableStructureDto Seq(params string[] tranches) => new()
    {
        Type = "SEQ",
        Tranches = tranches.ToList()
    };

    private static List<double> ReserveBalances(WaterfallRequest request)
    {
        var controller = new WaterfallController(NullLogger<WaterfallController>.Instance);
        var action = controller.Execute(request);
        if (action.Result is BadRequestObjectResult bad)
            throw new Xunit.Sdk.XunitException($"Waterfall 400: {bad.Value}");
        var ok = action.Result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<WaterfallResponse>().Subject;
        return response.TrancheCashflows["RESERVE"].Select(c => c.Balance).ToList();
    }

    [Fact]
    public void A_reserve_funded_below_its_target_builds_to_the_target()
    {
        var balances = ReserveBalances(Request(5_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.01, TargetBase = "CutoffPoolBalance", CutoffPoolBalance = Pool,
            CapAtNoteBalance = true
        }));

        balances.Max().Should().BeApproximately(10_000, 0.01,
            "1% of the cutoff pool is the target, not the 0.5% funded at closing");
    }

    [Fact]
    public void An_uncapped_reserve_holds_its_target_until_the_notes_retire()
    {
        var balances = ReserveBalances(Request(20_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.02, TargetBase = "CutoffPoolBalance", CutoffPoolBalance = Pool,
            CapAtNoteBalance = false
        }));

        // 10,000 of notes are left after the 99th period; a cap would have the reserve there.
        balances[98].Should().BeApproximately(20_000, 0.01,
            "CapAtNoteBalance false is a stated term, not the default");
        balances[^1].Should().BeApproximately(0, 0.01,
            "with no notes left the cash is the residual's, not the account's");
    }

    [Fact]
    public void A_target_on_the_current_pool_steps_down_with_the_pool()
    {
        var balances = ReserveBalances(Request(10_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.01, TargetBase = "CurrentPoolBalance", CapAtNoteBalance = true
        }));

        balances[49].Should().BeApproximately(0.01 * (Pool - 10_000.0 * 50), 0.01,
            "1% of the pool at the end of the 50th period");
    }

    [Fact]
    public void A_target_on_the_current_pool_does_not_fall_below_its_floor()
    {
        // The greater of 1% of the pool and 5,000 (0.5% of the cutoff pool).
        var balances = ReserveBalances(Request(10_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.01, TargetBase = "CurrentPoolBalance", CapAtNoteBalance = true, FloorAmt = 5_000
        }));

        balances[29].Should().BeApproximately(0.01 * (Pool - 10_000.0 * 30), 0.01,
            "1% of a 700,000 pool is above the floor");
        balances[79].Should().BeApproximately(5_000, 0.01,
            "1% of a 200,000 pool is 2,000, below the 5,000 floor");
        balances[^1].Should().BeApproximately(0, 0.01,
            "with the notes retired the floor holds nothing back");
    }

    [Fact]
    public void A_target_steps_down_once_the_pool_is_at_or_below_a_share_of_the_cutoff_pool()
    {
        // 1% of the cutoff pool while the pool is above 50% of it, 0.5% once it is at or below.
        var balances = ReserveBalances(Request(10_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.01, TargetBase = "CutoffPoolBalance", CutoffPoolBalance = Pool, CapAtNoteBalance = true,
            StepDown = new ReserveStepDownDto { PoolPctAtOrBelow = 0.5, TargetPct = 0.005 }
        }));

        balances[48].Should().BeApproximately(10_000, 0.01, "the pool closes period 49 at 510,000");
        balances[49].Should().BeApproximately(5_000, 0.01, "the pool closes period 50 at 500,000");
    }

    [Fact]
    public void On_a_YSOC_deal_the_step_down_reads_the_adjusted_pool()
    {
        // A 200,000 YSOC: the Adjusted Pool Balance opens at 800,000 (the cutoff base) and is at
        // half of it once the pool is at 600,000, twenty periods before the pool itself is.
        var balances = ReserveBalances(Request(8_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.01, TargetBase = "CutoffPoolBalance", CutoffPoolBalance = 800_000, CapAtNoteBalance = true,
            StepDown = new ReserveStepDownDto { PoolPctAtOrBelow = 0.5, TargetPct = 0.005 }
        }, ysoc: 200_000));

        balances[38].Should().BeApproximately(8_000, 0.01, "an adjusted pool of 410,000");
        balances[39].Should().BeApproximately(4_000, 0.01, "an adjusted pool of 400,000");
    }

    public static IEnumerable<object[]> ConfigsThatCannotBeRead => new List<object[]>
    {
        new object[] { new ReserveAccountConfigDto { TargetPct = 0.01, CutoffPoolBalance = Pool, FloorAmt = -1 }, "*floorAmt*" },
        new object[] { new ReserveAccountConfigDto { TargetPct = 0.01, CutoffPoolBalance = Pool,
            StepDown = new ReserveStepDownDto { PoolPctAtOrBelow = 50, TargetPct = 0.005 } }, "*poolPctAtOrBelow*" },
        new object[] { new ReserveAccountConfigDto { TargetPct = 0.01, CutoffPoolBalance = Pool,
            StepDown = new ReserveStepDownDto { PoolPctAtOrBelow = 0.5 } }, "*stepDown.targetPct*" },
        new object[] { new ReserveAccountConfigDto { TargetPct = 0.01, TargetBase = "CurrentPoolBalance",
            StepDown = new ReserveStepDownDto { PoolPctAtOrBelow = 0.5, TargetPct = 0.005 } }, "*needs a cutoffPoolBalance*" },
    };

    [Theory]
    [MemberData(nameof(ConfigsThatCannotBeRead))]
    public void A_floor_or_step_down_that_cannot_be_read_is_refused(ReserveAccountConfigDto config, string message) =>
        config.Invoking(c => c.ToConfig(null)).Should().Throw<InvalidOperationException>().WithMessage(message);

    [Fact]
    public void A_cutoff_balance_left_out_falls_back_to_the_balance_at_issuance()
    {
        var balances = ReserveBalances(Request(5_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.01, TargetBase = "CutoffPoolBalance"
        }));

        balances.Max().Should().BeApproximately(10_000, 0.01);
    }

    [Fact]
    public void PoolBalance_is_the_current_pool()
    {
        var balances = ReserveBalances(Request(10_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.01, TargetBase = "PoolBalance", CutoffPoolBalance = Pool
        }));

        balances[49].Should().BeApproximately(0.01 * (Pool - 10_000.0 * 50), 0.01);
    }

    [Fact]
    public void A_reserve_with_no_config_keeps_the_funded_balance_as_its_target()
    {
        var balances = ReserveBalances(Request(5_000, null));

        balances.Max().Should().BeApproximately(5_000, 0.01,
            "no stated target means the closing deposit is the target, as it always was");
    }

    [Fact]
    public void With_no_execution_order_a_reserve_still_builds_to_its_target()
    {
        var balances = ReserveBalances(Request(5_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.01, TargetBase = "CutoffPoolBalance", CutoffPoolBalance = Pool,
            CapAtNoteBalance = true
        }, sendExecutionOrder: false));

        balances.Max().Should().BeApproximately(10_000, 0.01,
            "a request that sends no order runs the default one, and a deposit step is in it");
    }

    [Fact]
    public void With_no_execution_order_a_reserve_with_no_config_releases_as_the_notes_retire()
    {
        var balances = ReserveBalances(Request(5_000, null, sendExecutionOrder: false));

        balances[^1].Should().BeApproximately(0, 0.01,
            "held to the end, the closing deposit is cash that reaches nobody");
    }

    [Fact]
    public void The_default_order_runs_the_reserve_as_the_stated_order_does()
    {
        var config = new ReserveAccountConfigDto
        {
            TargetPct = 0.01, TargetBase = "CurrentPoolBalance", CapAtNoteBalance = true
        };

        ReserveBalances(Request(5_000, config, sendExecutionOrder: false))
            .Should().Equal(ReserveBalances(Request(5_000, config)));
    }

    [Fact]
    public void With_no_execution_order_a_deal_that_declares_no_deposit_runs_none()
    {
        var balances = ReserveBalances(Request(5_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.01, TargetBase = "CutoffPoolBalance", CutoffPoolBalance = Pool,
            CapAtNoteBalance = true
        }, sendExecutionOrder: false, declareDeposit: false));

        balances.Max().Should().BeLessThanOrEqualTo(5_000,
            "the default order does not add a step the deal's waterfall never had");
    }

    public static IEnumerable<object?[]> TargetsThatStateNothing => new List<object?[]>
    {
        new object?[] { new ReserveAccountConfigDto { TargetBase = "CutoffPoolBalance", CutoffPoolBalance = Pool }, Pool },
        new object?[] { new ReserveAccountConfigDto { TargetPct = 0.01, TargetBase = "CutoffPoolBalance", CutoffPoolBalance = 0 }, null },
        new object?[] { new ReserveAccountConfigDto { TargetPct = 0.01 }, null },
    };

    [Theory]
    [MemberData(nameof(TargetsThatStateNothing))]
    public void A_target_with_no_percentage_or_no_base_does_not_empty_the_account(
        ReserveAccountConfigDto config, double? balanceAtIssuance)
    {
        var balances = ReserveBalances(Request(10_000, config, balanceAtIssuance));

        balances[50].Should().BeApproximately(10_000, 0.01,
            "an unstated target is the funded balance, never zero");
    }

    public static IEnumerable<object[]> Readers => new List<object[]>
    {
        new object[] { typeof(WaterfallController) },
        new object[] { typeof(GraamFlows.Cli.Services.WaterfallRunner) },
    };

    [Theory]
    [MemberData(nameof(Readers))]
    public void EveryReaderCarriesTheStatedConfig(Type reader)
    {
        var m = reader.GetMethod("BuildDeal", BindingFlags.NonPublic | BindingFlags.Static);
        m.Should().NotBeNull($"{reader.Name}.BuildDeal must exist for this seam to be testable");

        var request = Request(5_000, new ReserveAccountConfigDto
        {
            TargetPct = 0.02, TargetBase = "CurrentPoolBalance", CutoffPoolBalance = 123_000,
            CapAtNoteBalance = false, FloorAmt = 615,
            StepDown = new ReserveStepDownDto { PoolPctAtOrBelow = 0.5, TargetPct = 0.01 }
        });
        var deal = (IDeal)m!.Invoke(null, new object?[] { request.Deal, Proj, null })!;

        deal.Tranches.Single(t => t.TrancheName == "RESERVE").ReserveConfig.Should().Be(
            new ReserveAccountConfig
            {
                TargetPct = 0.02, TargetBase = "CurrentPoolBalance", CutoffPoolBalance = 123_000,
                CapAtNoteBalance = false, FloorAmt = 615,
                StepDown = new ReserveStepDown { PoolPctAtOrBelow = 0.5, TargetPct = 0.01 }
            });
    }
}

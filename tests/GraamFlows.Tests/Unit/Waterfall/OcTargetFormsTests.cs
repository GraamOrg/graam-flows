using FluentAssertions;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Tests.Fixtures;
using GraamFlows.Tests.Helpers;
using GraamFlows.Util;
using Xunit;

namespace GraamFlows.Tests.Unit.Waterfall;

/// <summary>
/// The OC target's optional forms: a share that steps down once named classes are paid in full, an
/// amount taken off the target (a reserve account's required amount), and a least target. Absent,
/// the target is the one it always was.
/// </summary>
public class OcTargetFormsTests
{
    private static readonly DateTime FirstPay = TestConstants.DefaultFirstPayDate;

    [Fact]
    public void Without_a_form_the_target_is_unchanged()
    {
        var c = new OcTargetConfig { TargetPct = 0.14, FloorAmt = 1_500_000 };
        c.CalculateTargetOc(100_000_000, 100_000_000, steppedDown: true).Should().BeApproximately(14_000_000, 1e-6);
        c.CalculateTargetOc(5_000_000, 5_000_000).Should().Be(1_500_000);
    }

    [Fact]
    public void A_step_down_share_applies_only_once_stepped_down()
    {
        var c = new OcTargetConfig
        {
            TargetPct = 0.14, FloorAmt = 1_500_000,
            StepDown = new OcTargetStepDown { Classes = new[] { "A2" }, TargetPct = 0.13 }
        };
        c.CalculateTargetOc(100_000_000, 100_000_000, steppedDown: false).Should().BeApproximately(14_000_000, 1e-6);
        c.CalculateTargetOc(100_000_000, 100_000_000, steppedDown: true).Should().BeApproximately(13_000_000, 1e-6);
        // "sum_of": the share plus the floor, at the stepped-down share.
        (c with { FormulaType = "sum_of" }).CalculateTargetOc(100_000_000, 100_000_000, steppedDown: true)
            .Should().BeApproximately(14_500_000, 1e-6);
        // A target on the cutoff pool steps the same way.
        (c with { InitialPoolBalance = 200_000_000, FloorAmt = 0 })
            .CalculateTargetOc(50_000_000, 50_000_000, steppedDown: true).Should().BeApproximately(26_000_000, 1e-6);
    }

    [Fact]
    public void An_amount_is_taken_off_the_target_and_a_minimum_holds_after_it()
    {
        // 14.75% of the pool, less a 2M reserve requirement, never below 0.5% of a 100M cutoff pool.
        var c = new OcTargetConfig { TargetPct = 0.1475, SubtractAmt = 2_000_000, MinimumAmt = 500_000 };
        c.CalculateTargetOc(80_000_000, 80_000_000).Should().BeApproximately(9_800_000, 1e-6);
        c.CalculateTargetOc(15_000_000, 15_000_000).Should().BeApproximately(500_000, 1e-6,
            "14.75% of 15M less 2M is 212,500, below the 500,000 minimum");
    }

    [Fact]
    public void A_target_less_an_amount_is_never_below_zero() =>
        new OcTargetConfig { TargetPct = 0.10, SubtractAmt = 2_000_000 }
            .CalculateTargetOc(10_000_000, 10_000_000).Should().Be(0);

    [Fact]
    public void The_greater_of_a_sum_and_a_floor()
    {
        // The greater of 16% of the pool plus 1% of a 100M cutoff pool, and 1.5% of it.
        var c = new OcTargetConfig { TargetPct = 0.16, FloorAmt = 1_000_000, FormulaType = "sum_of", MinimumAmt = 1_500_000 };
        c.CalculateTargetOc(50_000_000, 50_000_000).Should().BeApproximately(9_000_000, 1e-6);
        c.CalculateTargetOc(2_000_000, 2_000_000).Should().BeApproximately(1_500_000, 1e-6);
    }

    [Fact]
    public void The_greatest_of_a_capped_share_and_a_floor()
    {
        // The greatest of the lesser of 8% of the pool and 4.5% of a 100M cutoff pool, and 2% of it.
        var c = new OcTargetConfig { TargetPct = 0.08, CapAmt = 4_500_000, MinimumAmt = 2_000_000 };
        c.CalculateTargetOc(90_000_000, 90_000_000).Should().BeApproximately(4_500_000, 1e-6);
        c.CalculateTargetOc(40_000_000, 40_000_000).Should().BeApproximately(3_200_000, 1e-6);
        c.CalculateTargetOc(10_000_000, 10_000_000).Should().BeApproximately(2_000_000, 1e-6);
    }

    [Fact]
    public void A_share_of_the_pool_reads_the_pool_not_the_adjusted_pool()
    {
        // A YSOC deal: 100M of pool, 90M of Adjusted Pool Balance.
        var c = new OcTargetConfig { TargetPct = 0.015 };
        c.CalculateTargetOc(100_000_000, 90_000_000).Should().BeApproximately(1_350_000, 1e-6);
        (c with { TargetPctOfPool = true }).CalculateTargetOc(100_000_000, 90_000_000)
            .Should().BeApproximately(1_500_000, 1e-6);
        // Without a YSOC the two balances are one, so the flag changes nothing.
        (c with { TargetPctOfPool = true }).CalculateTargetOc(90_000_000, 90_000_000)
            .Should().Be(c.CalculateTargetOc(90_000_000, 90_000_000));
        // A share of the initial balance is not a share of the current pool, flag or not.
        (c with { TargetPctOfPool = true, InitialPoolBalance = 200_000_000 })
            .CalculateTargetOc(100_000_000, 90_000_000).Should().BeApproximately(3_000_000, 1e-6);
    }

    [Fact]
    public void The_greater_of_a_fixed_share_and_a_share_of_the_pool_over_a_constant()
    {
        // On top of the YSOC: 2.00% of a 100M initial adjusted pool, plus the excess of 1.50% of the
        // current pool over 0.25% of the initial adjusted pool = the greater of 2.00% of it and
        // 1.50% of the pool plus 1.75% of it.
        var c = new OcTargetConfig
        {
            TargetPct = 0.015, TargetPctOfPool = true, FormulaType = "sum_of", FloorAmt = 1_750_000,
            MinimumAmt = 2_000_000
        };
        c.CalculateTargetOc(80_000_000, 70_000_000).Should().BeApproximately(2_950_000, 1e-6);
        c.CalculateTargetOc(10_000_000, 9_000_000).Should().BeApproximately(2_000_000, 1e-6,
            "1.50% of 10M is below 0.25% of 100M, so the excess is zero");
        // With no fixed share: the excess of 1.50% of the pool over 0.50% of a 100M initial pool.
        var excessOnly = new OcTargetConfig { TargetPct = 0.015, TargetPctOfPool = true, SubtractAmt = 500_000 };
        excessOnly.CalculateTargetOc(80_000_000, 70_000_000).Should().BeApproximately(700_000, 1e-6);
        excessOnly.CalculateTargetOc(30_000_000, 27_000_000).Should().Be(0);
    }

    /// <summary>100M pool repaying 2M a month, 750k of interest.</summary>
    private static CollateralCashflows Pool()
    {
        var b = new TestCollateralBuilder().WithGroupNum("1");
        var bal = 100_000_000.0;
        for (var i = 0; i < 6; i++)
        {
            b.WithPeriod(date: FirstPay.AddMonths(i), beginBalance: bal, scheduledPrincipal: 2_000_000,
                unscheduledPrincipal: 0, interest: 750_000);
            bal -= 2_000_000;
        }

        return b.Build();
    }

    /// <summary>A1 2M, A2 78M on the 100M pool: 20M of OC under a 25% target, so excess turbo-pays.</summary>
    private static List<TrancheCashflow> A2(OcTargetConfig oc)
    {
        var cf = new TestDealBuilder()
            .WithTranche("A1", 2_000_000, 5.0, subOrder: 0)
            .WithTranche("A2", 78_000_000, 5.0, subOrder: 1)
            .WithCertificateTranche()
            .WithSequentialWaterfall("A1", "A2")
            .WithOcTarget(oc)
            .BuildAndRun(Pool()).Cashflows;
        return cf.TrancheCashflows.First(c => c.Key.TrancheName == "A2").Value.Cashflows
            .OrderBy(c => c.Key).Select(c => c.Value).ToList();
    }

    [Fact]
    public void The_target_steps_down_from_the_Payment_Date_after_the_class_is_paid_in_full()
    {
        var high = A2(new OcTargetConfig { TargetPct = 0.25 });
        var stepped = A2(new OcTargetConfig
        {
            TargetPct = 0.25, StepDown = new OcTargetStepDown { Classes = new[] { "A1" }, TargetPct = 0.10 }
        });
        var low = A2(new OcTargetConfig { TargetPct = 0.10 });

        // Month 1 pays A1 in full and is on the 25% target: the same as never stepping down.
        stepped[0].Balance.Should().BeApproximately(high[0].Balance, 0.01);
        // From month 2 the 10% target applies: 20M+ of OC stands above it, so nothing is turbo-paid,
        // as on a deal whose target was always 10%.
        stepped[1].Balance.Should().BeGreaterThan(high[1].Balance + 100_000);
        (stepped[0].Balance - stepped[1].Balance).Should().BeApproximately(low[0].Balance - low[1].Balance, 0.01);
    }

    [Fact]
    public void The_target_steps_up_for_periods_dated_after_a_date()
    {
        // 10% "during the revolving period", 25% after it: periods dated after month 2 are on 25%.
        var low = A2(new OcTargetConfig { TargetPct = 0.10 });
        var high = A2(new OcTargetConfig { TargetPct = 0.25 });
        var stepped = A2(new OcTargetConfig
        {
            TargetPct = 0.10, StepDown = new OcTargetStepDown { AfterDate = FirstPay.AddMonths(2), TargetPct = 0.25 }
        });

        // Months 0..2 (dated on or before the date) are on 10%: the same as never stepping.
        for (var i = 0; i <= 2; i++)
            stepped[i].Balance.Should().BeApproximately(low[i].Balance, 0.01);
        // From month 3 the target is 25%: the OC stands below it, so the excess turbo-pays A2 (the 10%
        // deal pays it nothing), by what the 25% deal pays in its first month from the same A2.
        (stepped[2].Balance - stepped[3].Balance).Should().BeApproximately(78_000_000 - high[0].Balance, 0.01);
        (low[2].Balance - low[3].Balance).Should().Be(0);
        stepped[5].Balance.Should().BeLessThan(stepped[3].Balance - 1_000_000);
    }

    [Fact]
    public void A_step_down_on_a_class_the_deal_does_not_have_is_refused()
    {
        var act = () => A2(new OcTargetConfig
        {
            TargetPct = 0.25, StepDown = new OcTargetStepDown { Classes = new[] { "A9" }, TargetPct = 0.10 }
        });
        act.Should().Throw<Exception>().Where(e => (e.InnerException ?? e).Message.Contains("no class A9"));
    }
}

using FluentAssertions;
using GraamFlows;
using GraamFlows.Api.Models;
using GraamFlows.Api.Transformers;
using GraamFlows.Assumptions;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.Functions;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Objects.Util;
using Xunit;

namespace GraamFlows.Tests.Unit.Reinvestment;

/// <summary>
/// Collateral bought seasoned (<see cref="ReinvestTemplate.AgeMonths" />) and bought collateral
/// prepaying at ABS.
///
/// An auto revolving trust's tables assume each pool it buys is "an annual percentage rate of
/// 8.60%, original term to maturity of 69 months and an age of one month", prepaying at the
/// table's ABS from its own age. A template had no age, so a bought pool amortized over its whole
/// original term, and ABS was de-annualized as a CPR, a level hazard where ABS rises with age
/// (SMM in month n of a receivable's life = ABS / (1 - ABS x (n - 1))). Age 0 is unchanged.
/// </summary>
public class ReinvestSeasonedAbsTests
{
    private static readonly DateTime Proj = new(2026, 6, 30);
    private const double Bought = 120_000.0;

    /// <summary>A pool that pays its principal in the first month only, so one cohort is bought.</summary>
    private static List<PeriodCashflows> BasePool()
    {
        var pool = new List<PeriodCashflows>();
        for (var p = 0; p < 24; p++)
        {
            var begin = p == 0 ? 1_000_000.0 : 1_000_000.0 - Bought;
            pool.Add(new PeriodCashflows
            {
                CashflowDate = Proj.AddMonths(p).AddDays(DateTime.DaysInMonth(Proj.AddMonths(p).Year,
                    Proj.AddMonths(p).Month) - Proj.AddMonths(p).Day),
                GroupNum = "1", BeginBalance = begin, Balance = p == 0 ? begin - Bought : begin,
                ScheduledPrincipal = p == 0 ? Bought : 0.0
            });
        }

        return pool;
    }

    private static IAssetAssumptions Assumps(PrepaymentTypeEnum type, double rate)
    {
        var anchor = DateUtil.CalcAbsT(Proj);
        return new AssetAssumptions(type, new ConstVector(anchor, rate),
            DefaultTypeEnum.CDR, new ConstVector(anchor, 0.0), new ConstVector(anchor, 0.0));
    }

    /// <summary>The cohort's rows: every row after the purchase month.</summary>
    private static List<PeriodCashflows> Cohort(ReinvestTemplate template, IAssetAssumptions assumps)
    {
        var cfg = new ReinvestmentConfig
        {
            ReinvestStartDate = Proj,
            ReinvestEndDate = Proj,
            ReinvestAllEligibleProceeds = true,
            Templates = new[] { template }
        };
        var r = CfCore.BuildReinvestment(BasePool(), cfg, Proj, assumps, null!);
        r.Purchases.Should().ContainSingle().Which.FaceBought.Should().BeApproximately(Bought, 1e-6);
        return r.Cashflows.Where(c => c.CashflowDate > BasePool()[0].CashflowDate)
            .OrderBy(c => c.CashflowDate).ToList();
    }

    private static ReinvestTemplate Level(int term, int age) => new()
    {
        AllocationPct = 100, Price = 100.0, AmortizationType = AmortizationType.Amortizing,
        CouponRate = 0.0, TermMonths = term, AgeMonths = age
    };

    [Theory]
    [InlineData(0, 12)]
    [InlineData(1, 11)]
    [InlineData(5, 7)]
    public void A_seasoned_purchase_amortizes_over_its_remaining_term(int age, int remaining)
    {
        // At 0% the level payment is principal only: the bought face over the payments left, to the
        // cent (the engine rounds a level payment to cents; the last payment takes the remainder).
        var rows = Cohort(Level(12, age), Assumps(PrepaymentTypeEnum.CPR, 0.0));
        rows[0].ScheduledPrincipal.Should().BeApproximately(Bought / remaining, 0.005);
        rows.Sum(c => c.ScheduledPrincipal).Should().BeApproximately(Bought, 1e-4);
        rows.Count(c => c.ScheduledPrincipal > 1e-6).Should().Be(remaining);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(12)]
    public void A_bought_pool_prepays_at_the_ABS_of_its_own_age(int age)
    {
        // A bullet has no scheduled principal, so a row's prepayment over its opening balance is
        // the row's SMM: in row k (1-based) the receivables are in month age + k of their life.
        var rows = Cohort(new ReinvestTemplate
        {
            AllocationPct = 100, Price = 100.0, AmortizationType = AmortizationType.Bullet,
            CouponRate = 0.0, TermMonths = 360, AgeMonths = age
        }, Assumps(PrepaymentTypeEnum.ABS, 2.0));
        for (var k = 1; k <= 3; k++)
        {
            var n = age + k;
            var smm = 0.02 / (1 - 0.02 * (n - 1));
            (rows[k - 1].UnscheduledPrincipal / rows[k - 1].BeginBalance).Should().BeApproximately(smm, 1e-12);
        }
    }

    [Fact]
    public void Age_zero_under_CPR_is_unchanged()
    {
        // The default template (no age) under a CPR: the level hazard 1 - (1 - CPR)^(1/12).
        var rows = Cohort(new ReinvestTemplate
        {
            AllocationPct = 100, Price = 100.0, AmortizationType = AmortizationType.Bullet,
            CouponRate = 0.0, TermMonths = 360
        }, Assumps(PrepaymentTypeEnum.CPR, 12.0));
        var smm = 1 - Math.Pow(0.88, 1.0 / 12);
        foreach (var row in rows.Take(3))
            (row.UnscheduledPrincipal / row.BeginBalance).Should().BeApproximately(smm, 1e-12);
    }

    [Theory]
    [InlineData(-1, 12)]
    [InlineData(12, 12)]
    public void An_age_outside_the_term_is_refused(int age, int term)
    {
        var cfg = new ReinvestmentConfig
        {
            ReinvestEndDate = Proj, ReinvestAllEligibleProceeds = true,
            Templates = new[] { Level(term, age) }
        };
        var act = () => cfg.Validate("D");
        act.Should().Throw<InvalidOperationException>().WithMessage("*ageMonths*");
    }

    [Fact]
    public void The_wire_carries_the_age()
    {
        var dto = new ReinvestmentDto
        {
            ReinvestEndDate = Proj.AddMonths(12),
            ReinvestAllEligibleProceeds = true,
            Templates = new List<ReinvestTemplateDto>
            {
                new() { AllocationPct = 100, TermMonths = 69, AgeMonths = 1 },
                new() { AllocationPct = 0, TermMonths = 60 }
            }
        };
        var t = ReinvestmentConfigMapper.Map(dto, "D")!.Templates;
        t[0].AgeMonths.Should().Be(1);
        t[1].AgeMonths.Should().Be(0);
    }
}

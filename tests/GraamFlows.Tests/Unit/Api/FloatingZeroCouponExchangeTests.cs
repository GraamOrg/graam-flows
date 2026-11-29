using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     Exchange classes that each state a Floating coupon split their components' interest by those
///     coupons. Class A (6%) may be exchanged for a floater F (index + 0.50%, capped at 6%) and an
///     inverse interest-only class T (5.50% − index, floored at 0%) on A's notional: F + T is A's 6%
///     at every index level. Above 5.50% T's coupon is 0%. Before, a 0% coupon read as no stated
///     coupon at all, so T fell back to the full pass-through and was paid all of A's interest on top
///     of F's share: the pair was paid twice A's interest. A FLOATING 0% is a rate the formula
///     computed, and is paid nothing; a FIXED 0% stays ambiguous (a missing FixedCoupon is sent as 0)
///     and keeps the pass-through.
/// </summary>
public class FloatingZeroCouponExchangeTests
{
    private static readonly DateTime FirstPayDate = new(2026, 4, 20);
    private const double ABalance = 60_000_000, BBalance = 40_000_000, Pool = ABalance + BBalance;

    private static TrancheDto Note(string name, double balance, double coupon, int order) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = coupon, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day
    };

    private static TrancheDto Mx(string name, string cashflowType, double coupon, int order,
        string? notional = null, string? classReference = null) => new()
    {
        TrancheName = name, ClassReference = classReference ?? name, OriginalBalance = ABalance,
        TrancheType = "Exchanged", CashflowType = cashflowType, CouponType = "Fixed", FixedCoupon = coupon,
        NotionalReference = notional, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day
    };

    /// <summary>An exchange class on a Floating coupon: spread (basis points) + slope × index, held
    ///     within floor and cap (percent).</summary>
    private static TrancheDto Floater(string name, string cashflowType, double balance, double spreadBps,
        double slope, double floor, double cap, int order, string? notional = null) => new()
    {
        TrancheName = name, ClassReference = name, OriginalBalance = balance, TrancheType = "Exchanged",
        CashflowType = cashflowType, CouponType = "Floating", FloaterIndex = "Sofr30Avg",
        FloaterSpread = spreadBps, ResetSlope = slope, Floor = floor, Cap = cap, NotionalReference = notional,
        SubordinationOrder = order, FirstPayDate = FirstPayDate, PayFrequency = 12, PayDay = FirstPayDate.Day
    };

    private static ExchangeShareDto OfA(string exchangeTranche, double amount) => new()
    {
        ExchangeTranche = exchangeTranche,
        Shares = new List<ExShareDto> { new() { TrancheName = "A", ShareAmount = amount } }
    };

    private static ExchangeShareDto OfA(string exchangeTranche) => new()
    {
        ExchangeTranche = exchangeTranche,
        Shares = new List<ExShareDto> { new() { TrancheName = "A", ShareAmount = ABalance } }
    };

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static WaterfallRequest At(double index, params (TrancheDto Mx, ExchangeShareDto Shares)[] family)
    {
        var r = Request(family);
        r.MarketRates = new Dictionary<string, List<double[]>> { ["Sofr30Avg"] = new() { new[] { 0.0, index } } };
        return r;
    }

    private static WaterfallRequest Request(params (TrancheDto Mx, ExchangeShareDto Shares)[] family) => new()
    {
        ProjectionDate = FirstPayDate.AddMonths(-1),
        CollateralCashflows = Collateral(),
        Deal = new DealDto
        {
            DealName = "FLOATING_ZERO_EXCHANGE", WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
            Tranches = new List<TrancheDto> { Note("A", ABalance, 6.0, 0), Note("B", BBalance, 4.0, 1) }
                .Concat(family.Select(f => f.Mx)).ToList(),
            ExchangeShares = family.Select(f => f.Shares).GroupBy(s => s.ExchangeTranche).Select(g => g.First()).ToList(),
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = new List<string>
                    { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" },
                Steps = new List<WaterfallStepDto>
                {
                    new() { Type = "INTEREST", Structure = Seq("A", "B") },
                    new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq("A", "B") },
                    new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq("A", "B") },
                    new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq("A", "B") },
                    new() { Type = "WRITEDOWN", Structure = Seq("B", "A") }
                }
            }
        }
    };

    /// <summary>2%/month scheduled + 3%/month prepaid on a 7% pool.</summary>
    private static List<PeriodCashflowDto> Collateral()
    {
        var periods = new List<PeriodCashflowDto>();
        var balance = Pool;
        for (var i = 0; i < 120 && balance > 1.0; i++)
        {
            var sched = i == 119 ? balance : balance * 0.02;
            var unsched = i == 119 ? 0.0 : balance * 0.03;
            periods.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = FirstPayDate.AddMonths(i), GroupNum = "1", BeginBalance = balance,
                Balance = balance - sched - unsched, ScheduledPrincipal = sched, UnscheduledPrincipal = unsched,
                Interest = balance * 7.0 / 1200, NetInterest = balance * 7.0 / 1200, Wac = 7.0
            });
            balance -= sched + unsched;
        }

        return periods;
    }

    private static Dictionary<string, List<TrancheCashflowDto>> Ok(WaterfallRequest r)
    {
        var ok = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(r).Result
            .Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeOfType<WaterfallResponse>().Subject.TrancheCashflows;
    }

    private static double Principal(TrancheCashflowDto c) => c.ScheduledPrincipal + c.UnscheduledPrincipal;

    /// <summary>F (index + 0.50%, 0.50% to 6%) and T (5.50% − index on A's notional, 0% to 5.50%).</summary>
    private static (TrancheDto, ExchangeShareDto)[] FloaterAndInverseIo() => new[]
    {
        (Floater("F", "PI", ABalance, 50, 1.0, 0.5, 6.0, 10), OfA("F")),
        (Floater("T", "IO", ABalance, 550, -1.0, 0.0, 5.5, 11, notional: "A"), OfA("T"))
    };

    [Theory]
    [InlineData(3.0)]
    [InlineData(5.5)]
    [InlineData(7.0)]
    public void An_inverse_io_at_its_zero_floor_beside_a_capped_floater_is_paid_what_its_component_pays(
        double index)
    {
        // Below the kink (3%), at it (5.5%) and above it (7%): F + T is A's interest, every period.
        var cf = Ok(At(index, FloaterAndInverseIo()));
        var a = cf["A"];
        a.Sum(c => c.Interest).Should().BeGreaterThan(1_000_000, "A is paid its 6% coupon");
        for (var i = 0; i < a.Count; i++)
            (cf["F"][i].Interest + cf["T"][i].Interest).Should().BeApproximately(a[i].Interest, 0.01,
                $"index {index}%, period {i + 1}: F + T is A's interest");
        if (index >= 5.5)
            cf["T"].Sum(c => c.Interest).Should().Be(0, "T's coupon is 0% at and above the kink");
    }

    [Fact]
    public void An_inverse_principal_class_at_its_zero_floor_is_paid_no_interest()
    {
        // A split by principal: FA (index + 1%, to 12%) and SA (11% − index, floored at 0%), $30M each
        // of A's $60M at 6%: 30 x (index + 1) + 30 x (11 − index) = 360 = 60 x 6. At 12% SA is 0%.
        var family = new[]
        {
            (Floater("FA", "PI", ABalance / 2, 100, 1.0, 1.0, 12.0, 10), OfA("FA", ABalance / 2)),
            (Floater("SA", "PI", ABalance / 2, 1100, -1.0, 0.0, 11.0, 11), OfA("SA", ABalance / 2))
        };
        var cf = Ok(At(12.0, family));
        var a = cf["A"];
        cf["SA"].Sum(c => c.Interest).Should().Be(0, "SA's coupon is 0%");
        for (var i = 0; i < a.Count; i++)
        {
            (cf["FA"][i].Interest + cf["SA"][i].Interest).Should().BeApproximately(a[i].Interest, 0.01,
                $"period {i + 1}: FA + SA is A's interest");
            Principal(cf["SA"][i]).Should().BeApproximately(Principal(a[i]) / 2, 0.01,
                $"period {i + 1}: SA is still paid its half of A's principal");
        }
    }

    [Fact]
    public void A_fixed_zero_coupon_class_still_falls_back_to_its_components_interest()
    {
        // A stated Fixed 0% is indistinguishable from a coupon never sent, so it keeps the
        // pass-through it always had, whatever the index.
        var cf = Ok(At(7.0, (Mx("AZ", "PI", 0.0, 10), OfA("AZ"))));
        var a = cf["A"];
        for (var i = 0; i < a.Count; i++)
            cf["AZ"][i].Interest.Should().BeApproximately(a[i].Interest, 0.01, $"period {i + 1}");
    }
}

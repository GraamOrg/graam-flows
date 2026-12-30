using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     Exchange classes whose coupon is a Formula they state as their own (<see cref="TrancheDto.StatedCoupon" />):
///     an exchangeable floater's printed Initial Interest Rate for the first period, wrapped around its
///     formula as <c>IF(VAR('XFirstPeriod') &gt; 0, initial, formula)</c>. Class A ($100M at 6%) may be
///     exchanged for a capped floater F and an inverse floater S. F + S is A's 6% every period, the first
///     included: the printed initial rates are chosen so (5.3% and 6.7% on $50M each). Before, a Formula
///     coupon always read as derived, so each class fell back to the full pass-through and the printed
///     rates were never used. An unmarked Formula still does.
/// </summary>
public class StatedFormulaCouponExchangeTests
{
    private static readonly DateTime FirstPayDate = new(2026, 4, 20);
    private const double ABalance = 100_000_000, BBalance = 50_000_000, Pool = ABalance + BBalance;
    private const string FirstPeriod = "XFirstPeriod";

    private static TrancheDto Note(string name, double balance, double coupon, int order) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = coupon, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day
    };

    /// <summary>An exchange class on a Formula coupon: <paramref name="initial" />% in the first period, then <paramref name="formula" />.</summary>
    private static TrancheDto Wrapped(string name, string cashflowType, double balance, double initial, string formula,
        int order, bool? stated, string? notional = null) => new()
    {
        TrancheName = name, ClassReference = name, OriginalBalance = balance, TrancheType = "Exchanged",
        CashflowType = cashflowType, CouponType = "Formula",
        CouponFormula = $"IF(VAR('{FirstPeriod}') > 0, {initial}, {formula})", StatedCoupon = stated,
        NotionalReference = notional, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day
    };

    private static ExchangeShareDto OfA(string exchangeTranche, double amount) => new()
    {
        ExchangeTranche = exchangeTranche,
        Shares = new List<ExShareDto> { new() { TrancheName = "A", ShareAmount = amount } }
    };

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static WaterfallRequest At(double index, params (TrancheDto Mx, ExchangeShareDto Shares)[] family) => new()
    {
        ProjectionDate = FirstPayDate.AddMonths(-1),
        CollateralCashflows = Collateral(),
        MarketRates = new Dictionary<string, List<double[]>> { ["Sofr30Avg"] = new() { new[] { 0.0, index } } },
        Deal = new DealDto
        {
            DealName = "STATED_FORMULA_EXCHANGE", WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
            Tranches = new List<TrancheDto> { Note("A", ABalance, 6.0, 0), Note("B", BBalance, 4.0, 1) }
                .Concat(family.Select(f => f.Mx)).ToList(),
            ExchangeShares = family.Select(f => f.Shares).ToList(),
            // The first period's flag: 1 through the first payment date, 0 after.
            ScheduledVariables = new List<ScheduledVariableDto>
            {
                new() { VariableName = FirstPeriod, BeginDate = FirstPayDate.AddMonths(-2), EndDate = FirstPayDate.AddDays(14), Value = 1 },
                new() { VariableName = FirstPeriod, BeginDate = FirstPayDate.AddDays(15), EndDate = FirstPayDate.AddYears(40), Value = 0 }
            },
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
        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(r).Result;
        if (result is BadRequestObjectResult bad)
            throw new Xunit.Sdk.XunitException(System.Text.Json.JsonSerializer.Serialize(bad.Value));
        return result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WaterfallResponse>().Subject.TrancheCashflows;
    }

    /// <summary>F: 5.3% first, then SOFR + 1% within 1% to 12%. S: 6.7% first, then 11% − SOFR within 0% to 11%. $50M of A each.</summary>
    private static (TrancheDto, ExchangeShareDto)[] FloaterAndInverse(bool? stated = true) => new[]
    {
        (Wrapped("F", "PI", ABalance / 2, 5.3, "MIN(MAX(sofr_30avg + 1.0, 1.0), 12.0)", 10, stated), OfA("F", ABalance / 2)),
        (Wrapped("S", "PI", ABalance / 2, 6.7, "MIN(MAX(11.0 - sofr_30avg, 0.0), 11.0)", 11, stated), OfA("S", ABalance / 2))
    };

    /// <summary>F2: 5.3% first, then SOFR + 0.50% within 0.50% to 6%, on all of A. T: 0.70% first, then 5.50% − SOFR within 0% to 5.50%, on A's notional.</summary>
    private static (TrancheDto, ExchangeShareDto)[] FloaterAndInverseIo(bool? stated = true) => new[]
    {
        (Wrapped("F2", "PI", ABalance, 5.3, "MIN(MAX(sofr_30avg + 0.5, 0.5), 6.0)", 10, stated), OfA("F2", ABalance)),
        (Wrapped("T", "IO", ABalance, 0.7, "MIN(MAX(5.5 - sofr_30avg, 0.0), 5.5)", 11, stated, notional: "A"), OfA("T", ABalance))
    };

    private static double Expected(double index, double initial, Func<double, double> formula, int period) =>
        period == 0 ? initial : formula(index);

    [Theory]
    [InlineData(3.0)] // below the kinks
    [InlineData(11.0)] // at them: F at its 12% cap, S at its 0% floor
    [InlineData(13.0)] // above them
    public void A_floater_and_inverse_floater_split_their_components_interest_by_their_stated_rates_from_the_first_period(double index)
    {
        var cf = Ok(At(index, FloaterAndInverse()));
        var a = cf["A"];
        a.Sum(c => c.Interest).Should().BeGreaterThan(1_000_000, "A is paid its 6% coupon");
        double F(double x) => Math.Min(Math.Max(x + 1.0, 1.0), 12.0);
        double S(double x) => Math.Min(Math.Max(11.0 - x, 0.0), 11.0);
        for (var i = 0; i < a.Count; i++)
        {
            var label = $"index {index}%, period {i + 1}";
            var (f, s) = (Expected(index, 5.3, F, i), Expected(index, 6.7, S, i));
            (cf["F"][i].Interest + cf["S"][i].Interest).Should().BeApproximately(a[i].Interest, 0.01, $"{label}: F + S is A's interest");
            cf["F"][i].Interest.Should().BeApproximately(a[i].Interest * f / (f + s), 0.01, $"{label}: F's share is its rate's");
            if (a[i].Interest <= 0)
                continue; // A is retired: nothing is split, and no coupon is reported
            cf["F"][i].Coupon.Should().BeApproximately(f, 1e-9, label);
            cf["S"][i].Coupon.Should().BeApproximately(s, 1e-9, label);
        }

        // Period 1 at the printed initial rates: 5.3 / 12 of A's interest to F.
        cf["F"][0].Interest.Should().BeApproximately(a[0].Interest * 5.3 / 12.0, 0.01);
        if (index >= 11.0)
            cf["S"].Skip(1).Sum(c => c.Interest).Should().Be(0, "S's stated rate is 0% after the first period");
    }

    [Theory]
    [InlineData(3.0)]
    [InlineData(5.5)]
    [InlineData(7.0)]
    public void A_floater_and_inverse_interest_only_class_on_its_notional_are_paid_their_components_interest_once(double index)
    {
        var cf = Ok(At(index, FloaterAndInverseIo()));
        var a = cf["A"];
        double F(double x) => Math.Min(Math.Max(x + 0.5, 0.5), 6.0);
        double T(double x) => Math.Min(Math.Max(5.5 - x, 0.0), 5.5);
        for (var i = 0; i < a.Count; i++)
        {
            var label = $"index {index}%, period {i + 1}";
            var (f, t) = (Expected(index, 5.3, F, i), Expected(index, 0.7, T, i));
            (cf["F2"][i].Interest + cf["T"][i].Interest).Should().BeApproximately(a[i].Interest, 0.01, $"{label}: F2 + T is A's interest");
            cf["T"][i].Interest.Should().BeApproximately(a[i].Interest * t / 6.0, 0.01, $"{label}: T's share is its rate's");
        }

        if (index >= 5.5)
            cf["T"].Skip(1).Sum(c => c.Interest).Should().Be(0, "T's stated rate is 0% after the first period");
    }

    [Fact]
    public void A_class_of_a_stated_coupon_is_split_off_a_component_whose_rate_is_computed_on_another_class()
    {
        // IO is a strip on A at A's own rate less 4.5%, and C, stated at 7%, is A and half of
        // IO. Before, IO's rate was computed among C's own tranches, where
        // there is no A, and the request failed.
        var request = At(3.0,
            (new TrancheDto
            {
                TrancheName = "C", ClassReference = "C", OriginalBalance = ABalance, TrancheType = "Exchanged",
                CashflowType = "PI", CouponType = "Fixed", FixedCoupon = 7.0, SubordinationOrder = 10,
                FirstPayDate = FirstPayDate, PayFrequency = 12, PayDay = FirstPayDate.Day
            },
            new ExchangeShareDto
            {
                ExchangeTranche = "C",
                Shares = new List<ExShareDto>
                {
                    new() { TrancheName = "A", ShareAmount = ABalance },
                    new() { TrancheName = "IO", ShareAmount = ABalance / 2 }
                }
            }));
        request.Deal.Tranches.Add(new TrancheDto
        {
            TrancheName = "IO", OriginalBalance = ABalance, TrancheType = "Offered", CashflowType = "IO",
            CouponType = "Formula", CouponFormula = "MAX(0, WAC('A') - 4.5)",
            NotionalReference = "A", SubordinationOrder = 2, FirstPayDate = FirstPayDate, PayFrequency = 12,
            PayDay = FirstPayDate.Day
        });
        request.Deal.UnifiedWaterfall.Steps[0].Structure = Seq("A", "B", "IO");
        const double rate = 1.5;

        var cf = Ok(request);
        cf["IO"][0].Interest.Should().BeApproximately(ABalance * rate / 1200, 0.01);
        for (var i = 0; i < cf["A"].Count; i++)
        {
            // What A and half of IO were paid, at C's 7% over the 6% and half of IO's rate they carry.
            var received = cf["A"][i].Interest + cf["IO"][i].Interest / 2;
            cf["C"][i].Interest.Should().BeApproximately(received * 7.0 / (6.0 + rate / 2), 0.01, $"period {i + 1}");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public void A_formula_coupon_not_marked_as_stated_keeps_its_components_interest_passed_through(bool? stated)
    {
        // Derived, as before: each of F and S is passed its $50M share of A's interest whatever its formula,
        // and the inverse IO on A's notional is passed all of A's interest beside F2's.
        var cf = Ok(At(3.0, FloaterAndInverse(stated).Concat(FloaterAndInverseIo(stated)).ToArray()));
        var a = cf["A"];
        for (var i = 0; i < a.Count; i++)
        {
            var label = $"period {i + 1}";
            cf["F"][i].Interest.Should().BeApproximately(a[i].Interest / 2, 0.01, label);
            cf["S"][i].Interest.Should().BeApproximately(a[i].Interest / 2, 0.01, label);
            cf["T"][i].Interest.Should().BeApproximately(a[i].Interest, 0.01, label);
        }
    }
}

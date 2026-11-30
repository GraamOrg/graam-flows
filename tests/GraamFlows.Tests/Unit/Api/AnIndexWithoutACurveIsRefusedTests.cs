using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using GraamFlows.Api.Validation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A request that sends curves is priced on those curves only: a run that reads an index the
///     request sent no curve for is refused, naming it.
///
///     Before, such an index priced at 0 under a 200. A request sending only <c>Sofr30Avg</c> at 4%
///     paid a <c>Libor1M</c> + 1.80% class 1.80%, its margin alone, while its
///     <c>marketRateResolution</c> read <c>Supplied</c> with no warning. A request that sends no
///     curves is unchanged: every index is priced on the assumed flat rate, and the response says so.
/// </summary>
public class AnIndexWithoutACurveIsRefusedTests
{
    private const int Periods = 24;

    private static List<double[]> Flat(double rate) => new() { new[] { 0.0, rate } };

    private static List<PeriodCashflowDto> Tape()
    {
        var rows = new List<PeriodCashflowDto>();
        double bal = 120_000_000;
        var d = new DateTime(2025, 1, 25);
        for (var p = 0; p < Periods; p++)
        {
            const double sched = 2_000_000d;
            rows.Add(new PeriodCashflowDto
            {
                Period = p,
                CashflowDate = d.AddMonths(p),
                GroupNum = "1",
                BeginBalance = bal,
                Balance = bal - sched,
                ScheduledPrincipal = sched,
                Interest = bal * 0.05 / 12,
                NetInterest = bal * 0.05 / 12,
                Wac = 5.0,
                Wam = 360 - p,
            });
            bal -= sched;
        }

        return rows;
    }

    private static DealDto SampleDeal()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "GraamFlows.sln")))
            dir = dir.Parent;
        dir.Should().NotBeNull();
        var json = File.ReadAllText(Path.Combine(
            dir!.FullName, "src/GraamFlows.Api/Samples/stacr25dna1_unified.json"));
        return JsonSerializer.Deserialize<DealDto>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() },
        })!;
    }

    /// <summary>
    ///     The sample deal with every floating class on <paramref name="index" />, and its first one
    ///     restated by <paramref name="restate" />.
    /// </summary>
    private static (DealDto deal, string name) DealWith(string index, Action<TrancheDto>? restate = null)
    {
        var deal = SampleDeal();
        var floating = deal.Tranches.Where(t =>
            string.Equals(t.CouponType, "Floating", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var t in floating)
            t.FloaterIndex = index;
        var first = floating.First();
        first.FloaterSpread = 180; // basis points: 1.80%
        first.ResetSlope = null;
        first.Cap = 50.0;
        first.Floor = 0.0;
        restate?.Invoke(first);
        return (deal, first.TrancheName);
    }

    private static ActionResult<WaterfallResponse> Waterfall(DealDto deal, Dictionary<string, List<double[]>>? rates)
    {
        var controller = new WaterfallController(NullLogger<WaterfallController>.Instance);
        return controller.Execute(new WaterfallRequest
        {
            ProjectionDate = new DateTime(2025, 1, 25),
            CollateralCashflows = Tape(),
            Deal = deal,
            MarketRates = rates,
        });
    }

    private static string Refusal(ActionResult<WaterfallResponse> result)
    {
        var bad = result.Result.Should().BeOfType<BadRequestObjectResult>(
            "a run reading an index the request sent no curve for must not be priced at 0").Subject;
        return JsonSerializer.Serialize(bad.Value);
    }

    private static WaterfallResponse Ok(ActionResult<WaterfallResponse> result)
    {
        var ok = result.Result as OkObjectResult;
        ok.Should().NotBeNull("the waterfall must run: {0}", (result.Result as ObjectResult)?.Value);
        return (WaterfallResponse)ok!.Value!;
    }

    [Fact]
    public void A_floating_class_on_an_index_the_curves_leave_out_is_refused_naming_it()
    {
        var (deal, _) = DealWith("Libor1M");

        var error = Refusal(Waterfall(deal, new() { ["Sofr30Avg"] = Flat(4.0) }));

        error.Should().Contain("Libor1M").And.Contain("Sofr30Avg");
    }

    [Fact]
    public void A_coupon_formula_reading_an_index_the_curves_leave_out_is_refused_naming_it()
    {
        // The formula is evaluated by reflection: the refusal reaches the caller unwrapped.
        var (deal, _) = DealWith("Sofr30Avg", t =>
        {
            t.CouponType = "Formula";
            t.CouponFormula = "sofr_90avg <= 4.40 ? MIN(MAX(sofr_90avg + 6.40, 6.40), 10.80) : 0.0";
        });

        var error = Refusal(Waterfall(deal, new() { ["Sofr30Avg"] = Flat(4.0) }));

        error.Should().Contain("Sofr90Avg");
    }

    [Fact]
    public void Curves_that_cover_every_index_the_run_reads_price_as_before()
    {
        var (deal, name) = DealWith("Libor1M");

        var response = Ok(Waterfall(deal, new()
        {
            ["Sofr30Avg"] = Flat(4.0),
            ["Libor1M"] = Flat(3.0),
        }));

        response.TrancheCashflows[name][0].Coupon.Should().BeApproximately(4.80, 1e-9);
        response.MarketRateResolution!.IndexSource.Should().Be(MarketRateSource.Supplied);
    }

    [Fact]
    public void A_request_that_sends_no_curve_is_still_priced_on_the_disclosed_assumed_rate()
    {
        var (deal, name) = DealWith("Libor1M");

        var response = Ok(Waterfall(deal, rates: null));

        response.TrancheCashflows[name][0].Coupon.Should().BeApproximately(
            MarketRateResolver.AssumedFlatRate + 1.80, 1e-9);
        response.MarketRateResolution!.IndexSource.Should().Be(MarketRateSource.Assumed);
    }

    [Fact]
    public void An_index_a_class_names_but_never_prices_on_is_not_refused()
    {
        // A fixed-rate class that still carries a floaterIndex reads no index rate.
        var (deal, name) = DealWith("Sofr30Avg", t =>
        {
            t.CouponType = "Fixed";
            t.FixedCoupon = 3.25;
            t.FloaterIndex = "Libor1M";
        });

        var response = Ok(Waterfall(deal, new() { ["Sofr30Avg"] = Flat(4.0) }));

        response.TrancheCashflows[name][0].Coupon.Should().BeApproximately(3.25, 1e-9);
    }

    private static AssetDto Arm(string index) => new()
    {
        AssetName = "ARM " + index,
        AssetId = "ARM " + index,
        InterestRateType = "ARM",
        OriginalDate = new DateTime(2024, 12, 1),
        OriginalBalance = 100_000,
        CurrentBalance = 100_000,
        OriginalInterestRate = 5.0,
        CurrentInterestRate = 5.0,
        InitialRate = 5.0,
        OriginalAmortizationTerm = 360,
        InitialAdjustmentPeriod = 3,
        AdjustmentPeriod = 120,
        IndexName = index,
        IndexMargin = 2.0,
        AdjustmentCap = 10.0,
        LifeAdjustmentCap = 20.0,
        LifeAdjustmentFloor = 0.0,
        ServiceFee = 0.0,
        GroupNum = "1",
    };

    private static ActionResult<CalcCollateralResponse> Collateral(
        List<AssetDto> assets, Dictionary<string, List<double[]>>? rates)
    {
        var controller = new CalcCollateralController(NullLogger<CalcCollateralController>.Instance);
        return controller.Calculate(new CalcCollateralRequest
        {
            Assets = assets,
            ProjectionDate = new DateTime(2025, 1, 1),
            Assumptions = new AssumptionsDto { Cpr = 0.0, Cdr = 0.0, Severity = 0.0 },
            MarketRates = rates,
        });
    }

    [Fact]
    public void An_asset_resetting_on_an_index_the_curves_leave_out_is_refused_naming_it()
    {
        var result = Collateral(
            new List<AssetDto> { Arm("Sofr30Avg"), Arm("Libor1M") },
            new() { ["Sofr30Avg"] = Flat(4.0) });

        var bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonSerializer.Serialize(bad.Value).Should().Contain("Libor1M");
    }

    [Fact]
    public void Assets_whose_indices_the_curves_cover_reset_as_before()
    {
        var result = Collateral(
            new List<AssetDto> { Arm("Sofr30Avg"), Arm("Libor1M") },
            new() { ["Sofr30Avg"] = Flat(4.0), ["Libor1M"] = Flat(3.0) });

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var rows = ok.Value.Should().BeOfType<CalcCollateralResponse>().Subject.Cashflows
            .OrderBy(cf => cf.Period).ToList();
        // Two equal assets, one at 2 + 4, one at 2 + 3.
        rows[15].Wac.Should().BeApproximately(5.5, 0.05);
    }
}

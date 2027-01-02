using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A hybrid ARM's reset terms: an initial cap for the first reset and a subsequent cap for every
///     later one, each limiting a fall as well as a rise (InitialAdjustmentCap / SubsequentAdjustmentCap /
///     InitialAdjustmentFloor / SubsequentAdjustmentFloor), plus an optional index lookback and rate
///     rounding. The engine used to apply one cap to every reset, upward only. AdjustmentCap and
///     AdjustmentFloor keep covering every reset the newer terms do not, so AdjustmentCap never changes
///     meaning and a payload stays safe on an engine that predates the newer terms.
///
///     The loan: a 7-year hybrid (first reset after 84 months, then every 6), 6.50% initial coupon,
///     margin 2.75%, life floor 2.75% (= margin), life cap 11.50%, caps 2 initial / 1 subsequent,
///     no prepayments, on a flat index.
/// </summary>
public class ArmResetCapsTests
{
    private static readonly DateTime ProjDate = new(2026, 7, 1);

    private static AssetDto Hybrid(Action<AssetDto>? terms = null)
    {
        var a = new AssetDto
        {
            AssetName = "L1",
            AssetId = "L1",
            InterestRateType = "ARM",
            OriginalDate = ProjDate,
            OriginalBalance = 1_000_000,
            CurrentBalance = 1_000_000,
            OriginalInterestRate = 6.5,
            CurrentInterestRate = 6.5,
            OriginalAmortizationTerm = 360,
            ServiceFee = 0.0,
            GroupNum = "1",
            InitialAdjustmentPeriod = 84,
            AdjustmentPeriod = 6,
            IndexName = "Sofr30Avg",
            IndexMargin = 2.75,
            LifeAdjustmentCap = 11.5,
            LifeAdjustmentFloor = 2.75,
        };
        terms?.Invoke(a);
        return a;
    }

    internal static CalcCollateralResponse Run(AssetDto asset, List<double[]> curve, string prepaymentType = "CPR",
        double cpr = 0, DateTime? projectionDate = null)
    {
        var request = new CalcCollateralRequest
        {
            Assets = new List<AssetDto> { asset },
            ProjectionDate = projectionDate ?? ProjDate,
            Assumptions = new AssumptionsDto
            {
                Cpr = cpr, Cdr = 0, Severity = 0, Delinquency = 0, Advancing = 100,
                PrepaymentType = prepaymentType, DefaultType = "CDR",
            },
            MarketRates = new Dictionary<string, List<double[]>> { ["Sofr30Avg"] = curve },
        };
        var result = new CalcCollateralController(NullLogger<CalcCollateralController>.Instance).Calculate(request);
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeOfType<CalcCollateralResponse>().Subject;
    }

    /// <summary>The coupon each period (interest x 12 / begin balance), and the periods it changes in.</summary>
    private static List<(int Period, double Coupon)> CouponChanges(CalcCollateralResponse r)
    {
        var rows = r.Cashflows.OrderBy(c => c.Period)
            .Where(c => c.BeginBalance > 0)
            .Select(c => (c.Period, Coupon: Math.Round(c.Interest * 1200 / c.BeginBalance, 4)))
            .ToList();
        return rows.Where((row, i) => i == 0 || row.Coupon != rows[i - 1].Coupon).Take(8).ToList();
    }

    private static List<double[]> Flat(double rate) => new() { new[] { 0.0, rate } };

    [Fact]
    public void RatesUp_InitialCapThenSubsequentCap()
    {
        // Index 9.00 + 2.75 = 11.75: the first reset rises 2 (initial cap), each later one 1, to the
        // life cap 11.50.
        var r = Run(Hybrid(a =>
        {
            a.InitialAdjustmentCap = 2;
            a.SubsequentAdjustmentCap = 1;
            a.InitialAdjustmentFloor = 2;
            a.SubsequentAdjustmentFloor = 1;
        }), Flat(9.0));

        CouponChanges(r).Should().Equal((1, 6.5), (85, 8.5), (91, 9.5), (97, 10.5), (103, 11.5));
        r.ArmResetTermsAssetIds.Should().Equal("L1");
    }

    [Fact]
    public void RatesDown_InitialAndSubsequentLimitsOnAFall()
    {
        // Index 0 + 2.75 = 2.75: the first reset falls 2 (initial), the next 1, then the life floor.
        var r = Run(Hybrid(a =>
        {
            a.InitialAdjustmentCap = 2;
            a.SubsequentAdjustmentCap = 1;
            a.InitialAdjustmentFloor = 2;
            a.SubsequentAdjustmentFloor = 1;
        }), Flat(0.0));

        CouponChanges(r).Should().Equal((1, 6.5), (85, 4.5), (91, 3.5), (97, 2.75));
    }

    [Fact]
    public void SubsequentCapAlone_FirstResetTakesThePeriodicCap()
    {
        var up = Run(Hybrid(a => { a.AdjustmentCap = 2; a.SubsequentAdjustmentCap = 1; }), Flat(9.0));
        CouponChanges(up).Should().Equal((1, 6.5), (85, 8.5), (91, 9.5), (97, 10.5), (103, 11.5));
    }

    [Fact]
    public void AdjustmentFloorAlone_LimitsEveryFall()
    {
        var down = Run(Hybrid(a => a.AdjustmentFloor = 1), Flat(0.0));
        CouponChanges(down).Should().Equal((1, 6.5), (85, 5.5), (91, 4.5), (97, 3.5), (103, 2.75));
    }

    /// <summary>
    ///     The payload a caller sends to be right on an engine of either age: adjustmentCap carries the cap
    ///     an engine without the newer terms should apply at every reset (here the initial 5), and the
    ///     initial / subsequent terms carry the 5/1 caps. This engine takes 5 at the first reset and 1
    ///     after it. Without the newer terms (what an engine that predates them reads) it is the old
    ///     one-cap path, the same as the engine before this change gave for the full payload.
    /// </summary>
    [Fact]
    public void FivePointInitialOnePointSubsequent_SafeOnAnOlderEngine()
    {
        // Index 3.50 through curve month 88, 9.00 from month 89 (row r reads curve month r - 2): the first
        // reset (row 85) falls to 6.25, and later resets climb toward 11.75 (the life cap is 11.50).
        var curve = new List<double[]> { new[] { 0.0, 3.5 }, new[] { 88.0, 3.5 }, new[] { 89.0, 9.0 } };
        void Terms(AssetDto a)
        {
            a.AdjustmentCap = 5;
            a.InitialAdjustmentCap = 5;
            a.SubsequentAdjustmentCap = 1;
            a.InitialAdjustmentFloor = 5;
            a.SubsequentAdjustmentFloor = 1;
        }

        var full = Run(Hybrid(Terms), curve);
        CouponChanges(full).Should().Equal(
            (1, 6.5), (85, 6.25), (91, 7.25), (97, 8.25), (103, 9.25), (109, 10.25), (115, 11.25), (121, 11.5));

        // What an engine that predates the newer terms reads: adjustmentCap alone. Pinned to the engine
        // before this change, run on the full payload: 6.25, then +5 to 11.25, then the life cap.
        var older = Run(Hybrid(a => a.AdjustmentCap = 5), curve);
        CouponChanges(older).Should().Equal((1, 6.5), (85, 6.25), (91, 11.25), (97, 11.5));
    }

    [Fact]
    public void InitialTermsAlone_LaterResetsTakeThePeriodicCap()
    {
        // Only the initial cap and floor sent: later resets take adjustmentCap upward and are unlimited
        // downward, as every reset was before.
        var up = Run(Hybrid(a => { a.InitialAdjustmentCap = 2; a.AdjustmentCap = 1; }), Flat(9.0));
        CouponChanges(up).Should().Equal((1, 6.5), (85, 8.5), (91, 9.5), (97, 10.5), (103, 11.5));

        var down = Run(Hybrid(a => { a.InitialAdjustmentFloor = 2; }), Flat(0.0));
        CouponChanges(down).Should().Equal((1, 6.5), (85, 4.5), (91, 2.75));
    }

    /// <summary>
    ///     An asset that sends only today's single adjustmentCap projects exactly as the engine did before
    ///     these fields. Pinned to the engine's output before the change (one cap on every reset, upward
    ///     only): rates up 8.50 -> 10.50 -> 11.50, rates down straight to the 2.75 floor, with the payment
    ///     recast at the first reset.
    /// </summary>
    [Fact]
    public void OnlyAdjustmentCap_ProjectsAsBefore()
    {
        var up = Run(Hybrid(a => a.AdjustmentCap = 2), Flat(9.0));
        CouponChanges(up).Should().Equal((1, 6.5), (85, 8.5), (91, 10.5), (97, 11.5));
        ScheduledPrincipalAround(up).Should().Equal(1415.47, 1064.68, 1072.22);
        up.ArmResetTermsAssetIds.Should().BeEmpty();

        var down = Run(Hybrid(a => a.AdjustmentCap = 2), Flat(0.0));
        CouponChanges(down).Should().Equal((1, 6.5), (85, 2.75));
        ScheduledPrincipalAround(down).Should().Equal(1415.47, 2352.05, 2357.44);

        var flat = Run(Hybrid(a => a.AdjustmentCap = 100), Flat(3.5));
        CouponChanges(flat).Should().Equal((1, 6.5), (85, 6.25));
        ScheduledPrincipalAround(flat).Should().Equal(1415.47, 1474.16, 1481.84);
    }

    /// <summary>
    ///     Sending the initial terms equal to the periodic ones changes nothing: the projection is the same,
    ///     row for row, as sending the periodic cap alone.
    /// </summary>
    [Fact]
    public void InitialTermsEqualToPeriodic_SameRows()
    {
        var plain = Run(Hybrid(a => a.AdjustmentCap = 2), Flat(9.0)).Cashflows;
        var same = Run(Hybrid(a => { a.AdjustmentCap = 2; a.InitialAdjustmentCap = 2; }), Flat(9.0)).Cashflows;
        same.Select(c => (c.Period, c.Interest, c.ScheduledPrincipal, c.Balance))
            .Should().Equal(plain.Select(c => (c.Period, c.Interest, c.ScheduledPrincipal, c.Balance)));
    }

    [Fact]
    public void RateRounding_NearestIncrementBeforeTheCaps()
    {
        // 3.43 + 2.75 = 6.18, to the nearest 0.125 = 6.125 (unrounded it would be 6.18).
        var rounded = Run(Hybrid(a => { a.AdjustmentCap = 100; a.RateRounding = 0.125; }), Flat(3.43));
        CouponChanges(rounded).Should().Equal((1, 6.5), (85, 6.125));

        var raw = Run(Hybrid(a => a.AdjustmentCap = 100), Flat(3.43));
        CouponChanges(raw).Should().Equal((1, 6.5), (85, 6.18));
    }

    [Fact]
    public void IndexLookback_ReadsTheIndexThatManyMonthsBefore()
    {
        // The index steps from 3.50 to 9.00 at curve month 83 (the curve interpolates, so it is held flat
        // to month 82). The first reset, row 85, is curve month 84: by default it reads the month before
        // (83: 9.00 -> 11.50 at the life cap); with a 45-day lookback it reads two months back (82: 3.50 ->
        // 6.25).
        var curve = new List<double[]> { new[] { 0.0, 3.5 }, new[] { 82.0, 3.5 }, new[] { 83.0, 9.0 } };
        var unstated = Run(Hybrid(a => a.AdjustmentCap = 100), curve);
        CouponChanges(unstated)[1].Should().Be((85, 11.5));

        var thirty = Run(Hybrid(a => { a.AdjustmentCap = 100; a.IndexLookbackDays = 30; }), curve);
        CouponChanges(thirty)[1].Should().Be((85, 11.5), "30 days back is the month before, as unstated");

        var fortyFive = Run(Hybrid(a => { a.AdjustmentCap = 100; a.IndexLookbackDays = 45; }), curve);
        CouponChanges(fortyFive)[1].Should().Be((85, 6.25));
    }

    [Fact]
    public void NegativeCap_IsRefusedByName()
    {
        var request = new CalcCollateralRequest
        {
            Assets = new List<AssetDto> { Hybrid(a => a.AdjustmentFloor = -1) },
            ProjectionDate = ProjDate,
            Assumptions = new AssumptionsDto(),
            MarketRates = new Dictionary<string, List<double[]>> { ["Sofr30Avg"] = Flat(3.0) },
        };
        var result = new CalcCollateralController(NullLogger<CalcCollateralController>.Instance).Calculate(request);
        var bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        bad.Value!.ToString().Should().Contain("adjustmentFloor").And.Contain("L1");
    }

    private static List<double> ScheduledPrincipalAround(CalcCollateralResponse r) =>
        r.Cashflows.Where(c => c.Period is 84 or 85 or 86).OrderBy(c => c.Period)
            .Select(c => Math.Round(c.ScheduledPrincipal, 2)).ToList();
}

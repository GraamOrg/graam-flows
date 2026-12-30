using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using GraamFlows.Api.Validation;
using GraamFlows.Objects.TypeEnum;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     graam-flows#178: Term SOFR of each tenor is its own index. #6690: so are 12-month Term SOFR and
///     One-Year CMT, each tested against the other one-year rate (12-month LIBOR) at a different level.
///     #247: and so are the other Treasury, MTA and COFI indexes of adjustable-rate mortgages.
///
///     A Term SOFR floater used to have nowhere to go but the nearest SOFR average, a different
///     rate: a forward-looking term rate against a trailing compounded average. Each test runs a
///     request that states BOTH the Term SOFR member and the SOFR average of the same tenor at
///     different levels, so a class or asset reading the wrong one shows up as the wrong number.
/// </summary>
public class TermSofrIndexTests
{
    private const int Periods = 24;
    private const double TermLevel = 3.3;
    private const double AverageLevel = 4.4;

    public static TheoryData<string, string, string> EveryTenor() => new()
    {
        // member, the SOFR average of its tenor, its coupon-formula symbol
        { "TermSofr1M", "Sofr30Avg", "term_sofr_1m" },
        { "TermSofr3M", "Sofr90Avg", "term_sofr_3m" },
        { "TermSofr6M", "Sofr180Avg", "term_sofr_6m" },
        // The one-year indices (#6690), each against another one-year rate it must not be read as.
        { "TermSofr12M", "Libor12M", "term_sofr_12m" },
        { "Cmt1Y", "Libor12M", "cmt_1y" },
        // The other mortgage indexes (#247), each against the one nearest it.
        { "Cmt6M", "TBill6M", "cmt_6m" },
        { "Cmt3Y", "Cmt1Y", "cmt_3y" },
        { "Cmt5Y", "Cmt3Y", "cmt_5y" },
        { "TBill6M", "Cmt6M", "tbill_6m" },
        { "Mta12M", "Cmt1Y", "mta_12m" },
        { "Cofi11", "Mta12M", "cofi_11" },
        // Three more (#275), each against the one nearest it.
        { "Cmt10Y", "Cmt5Y", "cmt_10y" },
        { "Pmms30Y", "Cmt10Y", "pmms_30y" },
        { "FedCofi", "Cofi11", "fed_cofi" },
    };

    private static List<double[]> Flat(double rate) => new() { new[] { 0.0, rate } };

    /// <summary>The level the sample deal's other floating classes run on (30-day Average SOFR), apart
    /// from both curves under test, so a class reading it by mistake still shows.</summary>
    private const double OtherClassesLevel = 5.5;

    /// <summary>
    ///     The member's curve and its tenor's SOFR average, at different levels. The sample deal's other
    ///     floating classes are on 30-day Average SOFR: a request that sends curves is priced on those
    ///     curves only (graam-flows #206), so that curve is sent too when the tenor's average is another.
    /// </summary>
    private static Dictionary<string, List<double[]>> BothCurves(string member, string average)
    {
        var curves = new Dictionary<string, List<double[]>>
        {
            [member] = Flat(TermLevel),
            [average] = Flat(AverageLevel),
        };
        curves.TryAdd("Sofr30Avg", Flat(OtherClassesLevel));
        return curves;
    }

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

    /// <summary>The sample deal with its first floating class restated by <paramref name="restate" />.</summary>
    private static (DealDto deal, string name) DealWith(Action<TrancheDto> restate)
    {
        var deal = SampleDeal();
        var tranche = deal.Tranches.First(t =>
            string.Equals(t.CouponType, "Floating", StringComparison.OrdinalIgnoreCase));
        restate(tranche);
        return (deal, tranche.TrancheName);
    }

    private static ActionResult<WaterfallResponse> Waterfall(
        DealDto deal, Dictionary<string, List<double[]>>? marketRates)
    {
        var controller = new WaterfallController(NullLogger<WaterfallController>.Instance);
        return controller.Execute(new WaterfallRequest
        {
            ProjectionDate = new DateTime(2025, 1, 25),
            CollateralCashflows = Tape(),
            Deal = deal,
            MarketRates = marketRates,
        });
    }

    private static WaterfallResponse Ok(ActionResult<WaterfallResponse> result)
    {
        var ok = result.Result as OkObjectResult;
        ok.Should().NotBeNull("the waterfall must run: {0}", (result.Result as ObjectResult)?.Value);
        return (WaterfallResponse)ok!.Value!;
    }

    [Theory]
    [MemberData(nameof(EveryTenor))]
    public void A_floater_on_term_sofr_prices_off_its_own_curve(string member, string average, string _)
    {
        var (deal, name) = DealWith(t =>
        {
            t.FloaterIndex = member;
            t.FloaterSpread = 180; // basis points: 1.80%
            t.ResetSlope = null;
            t.Cap = 50.0;
            t.Floor = 0.0;
        });

        var response = Ok(Waterfall(deal, BothCurves(member, average)));

        var first = response.TrancheCashflows[name][0];
        first.IndexValue.Should().BeApproximately(TermLevel, 1e-9,
            "a {0} class reads the {0} curve, not the {1} the request states beside it", member, average);
        first.Coupon.Should().BeApproximately(TermLevel + 1.80, 1e-9);
        response.MarketRateResolution!.ResolvedIndices.Should().Contain(member);
        response.MarketRateResolution.UnrecognizedIndices.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(EveryTenor))]
    public void An_inverse_floater_on_term_sofr_pays_its_spread_less_the_index(string member, string average, string _)
    {
        // "5.93552% − Term SOFR", held between 0.00% and 6.05%.
        var (deal, name) = DealWith(t =>
        {
            t.FloaterIndex = member;
            t.FloaterSpread = 593.552;
            t.ResetSlope = -1.0;
            t.Cap = 6.05;
            t.Floor = 0.0;
        });

        var response = Ok(Waterfall(deal, BothCurves(member, average)));

        response.TrancheCashflows[name][0].Coupon.Should().BeApproximately(5.93552 - TermLevel, 1e-9);
    }

    [Theory]
    [MemberData(nameof(EveryTenor))]
    public void A_coupon_formula_reads_term_sofr_by_its_symbol(string member, string average, string symbol)
    {
        // A toggle conditioned on Term SOFR: below 4.00% a floater, above it 0%. At the Term SOFR
        // level (3.3%) it pays 3.3 + 6.4; read off the average (4.4%) it would pay 0.
        var (deal, name) = DealWith(t =>
        {
            t.CouponType = "Formula";
            t.CouponFormula = $"{symbol} <= 4.0 ? MIN(MAX({symbol} + 6.40, 6.40), 10.80) : 0.0";
        });

        var response = Ok(Waterfall(deal, BothCurves(member, average)));

        response.TrancheCashflows[name][0].Coupon.Should().BeApproximately(TermLevel + 6.40, 1e-9);
    }

    [Theory]
    [MemberData(nameof(EveryTenor))]
    public void A_term_sofr_floater_in_a_curve_less_request_is_priced_on_the_disclosed_assumed_rate(
        string member, string _, string __)
    {
        var (deal, name) = DealWith(t =>
        {
            t.FloaterIndex = member;
            t.FloaterSpread = 180;
            t.ResetSlope = null;
            t.Cap = 50.0;
            t.Floor = 0.0;
        });

        var response = Ok(Waterfall(deal, marketRates: null));

        response.TrancheCashflows[name][0].IndexValue.Should().BeApproximately(
            MarketRateResolver.AssumedFlatRate, 1e-9);
        response.MarketRateResolution!.IndexSource.Should().Be(MarketRateSource.Assumed);
        response.MarketRateResolution.AssumedRate.Should().Be(MarketRateResolver.AssumedFlatRate);
    }

    [Theory]
    [MemberData(nameof(EveryTenor))]
    public void An_adjustable_rate_asset_on_term_sofr_resets_off_its_own_curve(string member, string average, string _)
    {
        const double margin = 2.0;
        var projection = new DateTime(2025, 1, 1);
        var request = new CalcCollateralRequest
        {
            Assets = new List<AssetDto>
            {
                new()
                {
                    AssetName = "ARM",
                    AssetId = "ARM",
                    InterestRateType = "ARM",
                    OriginalDate = projection.AddMonths(-1),
                    OriginalBalance = 100_000,
                    CurrentBalance = 100_000,
                    OriginalInterestRate = 5.0,
                    CurrentInterestRate = 5.0,
                    InitialRate = 5.0,
                    OriginalAmortizationTerm = 360,
                    InitialAdjustmentPeriod = 3,
                    AdjustmentPeriod = 120,
                    IndexName = member,
                    IndexMargin = margin,
                    AdjustmentCap = 10.0,
                    LifeAdjustmentCap = 20.0,
                    LifeAdjustmentFloor = 0.0,
                    ServiceFee = 0.0,
                    GroupNum = "1",
                },
            },
            ProjectionDate = projection,
            Assumptions = new AssumptionsDto { Cpr = 0.0, Cdr = 0.0, Severity = 0.0 },
            MarketRates = BothCurves(member, average),
        };

        var controller = new CalcCollateralController(NullLogger<CalcCollateralController>.Instance);
        var ok = controller.Calculate(request).Result.Should().BeOfType<OkObjectResult>().Subject;
        var cashflows = ok.Value.Should().BeOfType<CalcCollateralResponse>().Subject.Cashflows
            .OrderBy(cf => cf.Period).ToList();

        cashflows[2].Wac.Should().BeApproximately(5.0, 0.05, "before its reset the asset pays its initial rate");
        cashflows[15].Wac.Should().BeApproximately(margin + TermLevel, 0.05,
            "the asset resets to its margin over {0}, not over {1}", member, average);
    }

    [Theory]
    [MemberData(nameof(EveryTenor))]
    public void Each_member_is_a_legal_index_name(string member, string _, string __)
    {
        MarketRateResolver.TryParseIndex(member, out var inst).Should().BeTrue();
        inst.ToString().Should().Be(member);
        MarketRateResolver.LegalIndexNames.Should().Contain(member);
    }

    [Fact]
    public void The_new_members_leave_every_existing_ordinal_where_it_was()
    {
        // Appended, never inserted: an ordinal is how CfCore sizes and indexes its rate rows.
        ((int)MarketDataInstEnum.SofrIndex).Should().Be(22);
        ((int)MarketDataInstEnum.TermSofr1M).Should().Be(23);
        ((int)MarketDataInstEnum.TermSofr3M).Should().Be(24);
        ((int)MarketDataInstEnum.TermSofr6M).Should().Be(25);
        ((int)MarketDataInstEnum.Cmt1Y).Should().Be(26);
        ((int)MarketDataInstEnum.TermSofr12M).Should().Be(27);
        ((int)MarketDataInstEnum.Cmt6M).Should().Be(28);
        ((int)MarketDataInstEnum.Cmt3Y).Should().Be(29);
        ((int)MarketDataInstEnum.Cmt5Y).Should().Be(30);
        ((int)MarketDataInstEnum.TBill6M).Should().Be(31);
        ((int)MarketDataInstEnum.Mta12M).Should().Be(32);
        ((int)MarketDataInstEnum.Cofi11).Should().Be(33);
        ((int)MarketDataInstEnum.Cmt10Y).Should().Be(34);
        ((int)MarketDataInstEnum.Pmms30Y).Should().Be(35);
        ((int)MarketDataInstEnum.FedCofi).Should().Be(36);
    }

    [Fact]
    public void A_term_sofr_tenor_the_engine_does_not_carry_still_fails_loudly()
    {
        // No 24-month member: a request whose only curve names one is refused, naming it.
        var (deal, _) = DealWith(t => t.FloaterIndex = "TermSofr1M");

        var result = Waterfall(deal, new Dictionary<string, List<double[]>> { ["TermSofr24M"] = Flat(TermLevel) });

        var bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonSerializer.Serialize(bad.Value).Should().Contain("TermSofr24M");
        MarketRateResolver.TryParseIndex("TermSofr24M", out _).Should().BeFalse();
    }
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     An accreting pass-through group (graam-flows#208) end to end against fixtures that reproduce two
///     offering documents' published tables: each scenario's reverse mortgage lines projected by
///     <c>calc-collateral</c>, their cash and accrued interest paid by the group's ACCRETING_PASS_THROUGH
///     step, and every class's balance in every period matched to the fixture's to 1e-6 relative.
/// </summary>
public class AccretingPassThroughFixtureTests
{
    private const double Tolerance = 1e-6;
    private const string LoanIndex = "Libor12M";
    private static readonly DateTime CutOff = new(2030, 1, 1);
    private static readonly DateTime FirstPayDate = new(2030, 2, 20);

    public static TheoryData<string, int> Scenarios() => ReverseMortgageFixtureTests.Scenarios();

    private static JsonNode Load(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ReverseMortgage", file)))!;

    private static string F(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Every_class_balance_matches_the_fixture(string file, int index)
    {
        var fixture = Load(file);
        var scenario = fixture["scenarios"]![index]!;
        var group = scenario["group"]!.GetValue<string>();

        var rows = Collateral(fixture, scenario, group);
        var terms = fixture["classTerms"]![group]!.AsArray();
        var tranches = terms.Select((t, i) => new TrancheDto
        {
            TrancheName = t!["name"]!.GetValue<string>(),
            OriginalBalance = t["originalBalance"]!.GetValue<double>(),
            CouponType = "Formula",
            // The first period's printed rate, then 30-day Average SOFR + margin; at most the group's WACR,
            // at least the lesser of the margin and the WACR.
            CouponFormula = $"MAX(MIN(IF(VAR('FIRST_PERIOD') > 0, {F(t["firstPeriodRatePct"]!.GetValue<double>())}, " +
                            $"sofr_30avg + {F(t["marginPct"]!.GetValue<double>())}), collat_net_wac), " +
                            $"MIN({F(t["marginPct"]!.GetValue<double>())}, collat_net_wac))",
            SubordinationOrder = i,
            FirstPayDate = FirstPayDate, FirstSettleDate = FirstPayDate.AddMonths(-1),
            PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360",
        }).ToList();
        tranches.Add(new TrancheDto
        {
            TrancheName = "IO", OriginalBalance = scenario["participationBalanceAtCutOff"]!.GetValue<double>(),
            CouponType = "None", SubordinationOrder = tranches.Count,
            FirstPayDate = FirstPayDate, FirstSettleDate = FirstPayDate.AddMonths(-1),
            PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360",
        });

        var request = new WaterfallRequest
        {
            ProjectionDate = FirstPayDate,
            CollateralCashflows = rows,
            MarketRates = new Dictionary<string, List<double[]>>
            {
                ["Sofr30Avg"] = new() { new[] { 0.0, scenario["classIndexPct"]!.GetValue<double>() } },
            },
            Deal = new DealDto
            {
                DealName = "ACCRETING_PASS_THROUGH_FIXTURE",
                WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed",
                Tranches = tranches,
                ScheduledVariables = new List<ScheduledVariableDto>
                {
                    new() { VariableName = "FIRST_PERIOD", BeginDate = FirstPayDate, EndDate = FirstPayDate, Value = 1 },
                    // A scheduled variable holds its last value: it is 0 from the second Distribution Date on.
                    new() { VariableName = "FIRST_PERIOD", BeginDate = FirstPayDate.AddMonths(1), EndDate = new DateTime(2100, 1, 20), Value = 0 },
                },
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    Steps = new List<WaterfallStepDto>
                    {
                        new()
                        {
                            Type = "ACCRETING_PASS_THROUGH",
                            PrincipalClasses = tranches.Take(terms.Count).Select(t => t.TrancheName).ToList(),
                            IoClass = "IO",
                            IoDeferredInterestAtClosing = 0,
                        },
                    },
                },
            },
        };

        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);
        var ok = result.Result.Should().BeOfType<OkObjectResult>(
            JsonSerializer.Serialize((result.Result as ObjectResult)?.Value)).Subject;
        var response = ok.Value.Should().BeOfType<WaterfallResponse>().Subject;

        foreach (var (name, expectedNode) in scenario["classBalances"]!.AsObject())
        {
            var expected = expectedNode!.AsArray().Select(v => v!.GetValue<double>()).ToList();
            var got = response.TrancheCashflows[name].Select(c => c.Balance).ToList();
            for (var p = 1; p < expected.Count && p <= got.Count; p++)
            {
                var diff = Math.Abs(got[p - 1] - expected[p]) / Math.Max(1.0, Math.Abs(expected[p]));
                diff.Should().BeLessThan(Tolerance, $"{file} scenario {index}, class {name}, period {p}");
            }
        }
    }

    /// <summary>The scenario's collateral, one row per Distribution Date, from calc-collateral.</summary>
    private static List<PeriodCashflowDto> Collateral(JsonNode fixture, JsonNode scenario, string group)
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var lines = fixture["groups"]![group]!.AsArray()
            .Select(n => n.Deserialize<ReverseMortgageDto>(options)!).ToList();
        foreach (var line in lines.Where(l => l.RateType == "ADJUSTABLE"))
            line.Index = LoanIndex;
        var request = new CalcCollateralRequest
        {
            ProjectionDate = CutOff,
            Assets = lines.Select((l, i) => new AssetDto
            {
                AssetName = $"line{i}", AssetId = $"line{i}", AssetType = "ReverseMortgageParticipation",
                GroupNum = "1", ReverseMortgage = l,
            }).ToList(),
            Assumptions = new AssumptionsDto { Cpr = 0, Cdr = 0, Severity = 0 },
            ReverseMortgageAssumptions = new ReverseMortgageAssumptionsDto
            {
                TerminationCprByAge = fixture["terminationCprByAge"]!.Deserialize<double[]>(),
                TerminationSpeedPct = scenario["terminationSpeedPct"]!.GetValue<double>(),
                DrawRateByAge = fixture["drawRateByAge"]!.Deserialize<double[]>(),
                BuyoutThresholdPct = fixture["buyoutThresholdPct"]!.GetValue<double>(),
                MaximumTermMonths = fixture["maximumTermMonths"]!.GetValue<int>(),
            },
            MarketRates = new Dictionary<string, List<double[]>>
            {
                [LoanIndex] = new() { new[] { 0.0, scenario["loanIndexPct"]!.GetValue<double>() } },
            },
        };
        var calc = new CalcCollateralController(NullLogger<CalcCollateralController>.Instance).Calculate(request);
        var rows = ((CalcCollateralResponse)((OkObjectResult)calc.Result!).Value!).Cashflows;
        // The cash of collateral month m is distributed on the next month's Distribution Date.
        for (var m = 0; m < rows.Count; m++)
            rows[m].CashflowDate = FirstPayDate.AddMonths(m);
        return rows;
    }
}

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
///     The reverse mortgage participation asset against fixtures that reproduce two offering documents'
///     published tables (graam-flows#207): each scenario's rep lines, run at its speed and loan index level,
///     must give the fixture's interest accrued, cash and balance in every period, to 1e-6 relative.
/// </summary>
public class ReverseMortgageFixtureTests
{
    private const double Tolerance = 1e-6;

    /// <summary>
    ///     The engine index the loans' level is fed through. The documents' loans reset on 1-year CMT, which
    ///     the engine does not carry yet (#6690); the run reads only the level, so any index stands in.
    /// </summary>
    private const string LoanIndex = "Libor12M";

    public static TheoryData<string, int> Scenarios()
    {
        var data = new TheoryData<string, int>();
        foreach (var file in new[] { "hecm_2025_h20.json", "hecm_2026_h30.json" })
        {
            var count = Load(file)["scenarios"]!.AsArray().Count;
            for (var i = 0; i < count; i++) data.Add(file, i);
        }

        return data;
    }

    private static JsonNode Load(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ReverseMortgage", file)))!;

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void The_engine_reproduces_the_fixture_series(string file, int index)
    {
        var fixture = Load(file);
        var scenario = fixture["scenarios"]![index]!;
        var group = scenario["group"]!.GetValue<string>();
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var lines = fixture["groups"]![group]!.AsArray()
            .Select(n => n.Deserialize<ReverseMortgageDto>(options)!)
            .ToList();
        foreach (var line in lines.Where(l => l.RateType == "ADJUSTABLE"))
            line.Index = LoanIndex;

        var request = new CalcCollateralRequest
        {
            ProjectionDate = new DateTime(2030, 1, 1),
            Assets = lines.Select((l, i) => new AssetDto
            {
                AssetName = $"line{i}",
                AssetId = $"line{i}",
                AssetType = "ReverseMortgageParticipation",
                GroupNum = group,
                ReverseMortgage = l,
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

        var result = new CalcCollateralController(NullLogger<CalcCollateralController>.Instance).Calculate(request);
        var rows = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<CalcCollateralResponse>().Subject.Cashflows;
        var expected = scenario["interestAccruedCashBalance"]!.AsArray()
            .Select(p => p!.AsArray().Select(v => v!.GetValue<double>()).ToArray())
            .ToList();

        rows.Should().HaveCount(expected.Count);
        rows[0].BeginBalance.Should().BeApproximately(
            scenario["participationBalanceAtCutOff"]!.GetValue<double>(), 1e-6);
        for (var p = 0; p < expected.Count; p++)
        {
            var got = new[] { rows[p].AccruedInterest!.Value, rows[p].UnscheduledPrincipal, rows[p].Balance };
            for (var k = 0; k < 3; k++)
            {
                var diff = Math.Abs(got[k] - expected[p][k]) / Math.Max(1.0, Math.Abs(expected[p][k]));
                diff.Should().BeLessThan(Tolerance,
                    $"{file} scenario {index}, period {p + 1}, {new[] { "interest accrued", "cash", "balance" }[k]}");
            }
        }
    }
}

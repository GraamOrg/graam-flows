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
///     step, and every class's balance in every period matched to the fixture's to 1e-6 relative. An MX class
///     over two groups' interest-only classes is their sum (E-H3), and matches its own published table.
/// </summary>
public class AccretingPassThroughFixtureTests
{
    private const double Tolerance = 1e-6;
    private const string LoanIndex = "Cmt1Y";
    private static readonly DateTime CutOff = new(2030, 1, 1);
    private static readonly DateTime FirstPayDate = new(2030, 2, 20);

    public static TheoryData<string, int> Scenarios() => ReverseMortgageFixtureTests.Scenarios();

    private static JsonNode Load(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ReverseMortgage", file)))!;

    private static string F(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>One group of a scenario: its collateral rows, its classes, and its step.</summary>
    private sealed record Group(List<PeriodCashflowDto> Rows, List<TrancheDto> Tranches, WaterfallStepDto Step);

    /// <summary>
    ///     A scenario's group <paramref name="group" /> as group <paramref name="groupNum" /> of a request, its IO
    ///     named <paramref name="io" />.
    /// </summary>
    private static Group GroupOf(JsonNode fixture, JsonNode scenario, string group, string groupNum, string io)
    {
        var terms = fixture["classTerms"]![group]!.AsArray();
        var tranches = terms.Select(t => new TrancheDto
        {
            TrancheName = t!["name"]!.GetValue<string>(),
            OriginalBalance = t["originalBalance"]!.GetValue<double>(),
            CouponType = "Formula",
            // The first period's printed rate, then 30-day Average SOFR + margin; at most the group's WACR,
            // at least the lesser of the margin and the WACR.
            CouponFormula = $"MAX(MIN(IF(VAR('FIRST_PERIOD') > 0, {F(t["firstPeriodRatePct"]!.GetValue<double>())}, " +
                            $"sofr_30avg + {F(t["marginPct"]!.GetValue<double>())}), collat_net_wac), " +
                            $"MIN({F(t["marginPct"]!.GetValue<double>())}, collat_net_wac))",
        }).ToList();
        tranches.Add(new TrancheDto
        {
            TrancheName = io, OriginalBalance = scenario["participationBalanceAtCutOff"]!.GetValue<double>(),
            CouponType = "None",
        });
        var step = new WaterfallStepDto
        {
            Type = "ACCRETING_PASS_THROUGH",
            PrincipalClasses = tranches.Take(terms.Count).Select(t => t.TrancheName).ToList(),
            IoClass = io,
            IoDeferredInterestAtClosing = 0,
        };
        return new Group(Collateral(fixture, scenario, group, groupNum), tranches, step);
    }

    private static WaterfallRequest Request(double classIndexPct, IReadOnlyList<Group> groups,
        List<TrancheDto>? also = null, List<ExchangeShareDto>? exchanges = null)
    {
        var tranches = groups.SelectMany(g => g.Tranches).Concat(also ?? new()).ToList();
        for (var i = 0; i < tranches.Count; i++)
        {
            var t = tranches[i];
            t.SubordinationOrder = i;
            t.FirstPayDate = FirstPayDate;
            t.FirstSettleDate = FirstPayDate.AddMonths(-1);
            t.PayFrequency = 12;
            t.PayDay = FirstPayDate.Day;
            t.DayCount = "30/360";
        }

        return new WaterfallRequest
        {
            ProjectionDate = FirstPayDate,
            CollateralCashflows = groups.SelectMany(g => g.Rows).OrderBy(r => r.CashflowDate).ToList(),
            MarketRates = new Dictionary<string, List<double[]>>
            {
                ["Sofr30Avg"] = new() { new[] { 0.0, classIndexPct } },
            },
            Deal = new DealDto
            {
                DealName = "ACCRETING_PASS_THROUGH_FIXTURE",
                WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed",
                Tranches = tranches,
                ExchangeShares = exchanges,
                ScheduledVariables = new List<ScheduledVariableDto>
                {
                    new() { VariableName = "FIRST_PERIOD", BeginDate = FirstPayDate, EndDate = FirstPayDate, Value = 1 },
                    // A scheduled variable holds its last value: it is 0 from the second Distribution Date on.
                    new() { VariableName = "FIRST_PERIOD", BeginDate = FirstPayDate.AddMonths(1), EndDate = new DateTime(2100, 1, 20), Value = 0 },
                },
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    Steps = new List<WaterfallStepDto> { groups[0].Step },
                    Groups = groups.Skip(1).Select((g, i) => new GroupWaterfallDto
                    {
                        GroupNum = (i + 2).ToString(CultureInfo.InvariantCulture),
                        Steps = new List<WaterfallStepDto> { g.Step },
                    }).ToList(),
                },
            },
        };
    }

    private static WaterfallResponse Ok(WaterfallRequest request)
    {
        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);
        var ok = result.Result.Should().BeOfType<OkObjectResult>(
            JsonSerializer.Serialize((result.Result as ObjectResult)?.Value)).Subject;
        return ok.Value.Should().BeOfType<WaterfallResponse>().Subject;
    }

    private static List<double> Series(JsonNode node) => node.AsArray().Select(v => v!.GetValue<double>()).ToList();

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Every_class_balance_matches_the_fixture(string file, int index)
    {
        var fixture = Load(file);
        var scenario = fixture["scenarios"]![index]!;
        var group = GroupOf(fixture, scenario, scenario["group"]!.GetValue<string>(), "1", "IO");
        var response = Ok(Request(scenario["classIndexPct"]!.GetValue<double>(), new[] { group }));

        foreach (var (name, expectedNode) in scenario["classBalances"]!.AsObject())
        {
            var expected = Series(expectedNode!);
            var got = response.TrancheCashflows[name].Select(c => c.Balance).ToList();
            for (var p = 1; p < expected.Count && p <= got.Count; p++)
            {
                var diff = Math.Abs(got[p - 1] - expected[p]) / Math.Max(1.0, Math.Abs(expected[p]));
                diff.Should().BeLessThan(Tolerance, $"{file} scenario {index}, class {name}, period {p}");
            }
        }
    }

    public static TheoryData<int> AggregateColumns()
    {
        var data = new TheoryData<int>();
        var columns = Load("hecm_2026_h30.json")["aggregateDecrement"]!["columns"]!.AsArray();
        for (var i = 0; i < columns.Count; i++)
            data.Add(i);
        return data;
    }

    /// <summary>
    ///     The MX class received for two groups' interest-only classes, run with both groups in one deal: its
    ///     notional is theirs summed every period, and its published decrement table, the percent of its original
    ///     notional outstanding each year, is matched cell for cell.
    /// </summary>
    [Theory]
    [MemberData(nameof(AggregateColumns))]
    public void An_mx_class_of_two_groups_interest_only_classes_is_their_sum_and_its_published_table(int column)
    {
        var fixture = Load("hecm_2026_h30.json");
        var table = fixture["aggregateDecrement"]!;
        var col = table["columns"]![column]!;
        var (speed, index) = (col["terminationSpeedPct"]!.GetValue<double>(), col["classIndexPct"]!.GetValue<double>());
        var groupsSummed = table["sumsGroupIo"]!.AsArray().Select(g => g!.GetValue<string>()).ToList();
        var scenarios = groupsSummed.Select(g => fixture["scenarios"]!.AsArray().Single(s =>
            s!["group"]!.GetValue<string>() == g && s["terminationSpeedPct"]!.GetValue<double>() == speed &&
            s["classIndexPct"]!.GetValue<double>() == index)!).ToList();
        var ios = groupsSummed.Select(g => $"IO{g}").ToList();
        var groups = groupsSummed.Select((g, i) => GroupOf(fixture, scenarios[i], g, (i + 1).ToString(CultureInfo.InvariantCulture), ios[i]))
            .ToList();
        var mx = table["class"]!.GetValue<string>();
        var face = groups.Sum(g => g.Tranches.Last().OriginalBalance);
        var r = Ok(Request(index, groups,
            new List<TrancheDto> { new() { TrancheName = mx, OriginalBalance = face, CouponType = "None", TrancheType = "Exchanged" } },
            new List<ExchangeShareDto>
            {
                new()
                {
                    ExchangeTranche = mx,
                    Shares = groups.Select((g, i) => new ExShareDto { TrancheName = ios[i], ShareAmount = g.Tranches.Last().OriginalBalance }).ToList(),
                },
            }));

        // Its notional is the components' summed, as the fixture's series state them.
        var expected = scenarios.Select(s => Series(s["classBalances"]!["IO"]!)).ToList();
        var got = r.TrancheCashflows[mx];
        for (var p = 1; p <= got.Count; p++)
        {
            var sum = expected.Sum(e => p < e.Count ? e[p] : 0);
            (Math.Abs(got[p - 1].Balance - sum) / Math.Max(1.0, sum)).Should().BeLessThan(Tolerance, $"period {p}");
        }

        // Its published table: the percent outstanding after each row's Distribution Date, rounded half up; the
        // last row, "thereafter", once the class has paid down.
        var percents = col["percents"]!.AsArray().Select(v => v!.GetValue<int>()).ToList();
        var (first, step) = (table["firstRowPeriod"]!.GetValue<int>(), table["periodsPerRow"]!.GetValue<int>());
        for (var k = 0; k < percents.Count - 1; k++)
        {
            var p = first + k * step;
            var balance = p <= got.Count ? got[p - 1].Balance : 0;
            ((int)Math.Floor(balance / face * 100 + 0.5)).Should().Be(percents[k], $"row {k + 1} (period {p})");
        }

        got[^1].Balance.Should().BeLessThan(face * 0.005, "'thereafter' prints 0");
    }

    /// <summary>The scenario's collateral, one row per Distribution Date, from calc-collateral.</summary>
    private static List<PeriodCashflowDto> Collateral(JsonNode fixture, JsonNode scenario, string group, string groupNum)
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
                GroupNum = groupNum, ReverseMortgage = l,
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

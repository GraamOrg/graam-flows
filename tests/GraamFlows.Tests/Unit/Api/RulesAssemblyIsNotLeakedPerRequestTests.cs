using System.Runtime.Loader;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using GraamFlows.RulesEngine;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     Counts what <see cref="AssemblyLoadContext.Default" /> holds, so no other test may compile
///     rules while one of these is counting.
/// </summary>
[CollectionDefinition(nameof(DefaultLoadContextCounting), DisableParallelization = true)]
public class DefaultLoadContextCounting
{
}

/// <summary>
///     A waterfall request must not leave an assembly behind.
///
///     Historically every /api/Waterfall request compiled the deal's pay rules, triggers and
///     coupon formulas into a RulesHost assembly with Roslyn and loaded it into
///     <see cref="AssemblyLoadContext.Default" />, which is never collected — a per-request leak
///     (and the RCE this interpreter replaced). The interpreter evaluates formulas against a plain
///     RulesHost instance and compiles nothing, so a request now loads NO new assembly at all — a
///     strictly stronger guarantee than the old "bounded by distinct rule sets".
///
///     The test RUNS the endpoint and counts the default context's assemblies; it does not ask
///     the cache what it holds, so it fails on any path that loads a new assembly per request.
/// </summary>
[Collection(nameof(DefaultLoadContextCounting))]
public class RulesAssemblyIsNotLeakedPerRequestTests
{
    private const int Periods = 60;

    private static List<PeriodCashflowDto> Tape()
    {
        var rows = new List<PeriodCashflowDto>();
        double bal = 120_000_000;
        var d = new DateTime(2025, 1, 25);
        for (var p = 0; p < Periods; p++)
        {
            var sched = 2_000_000d;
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

    /// <summary>The repo's own STACR 2025-DNA1 sample: pay rules, triggers and all.</summary>
    private static DealDto SampleDeal()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "GraamFlows.sln")))
            dir = dir.Parent;
        dir.Should().NotBeNull("the test must be able to find the repo root");
        var json = File.ReadAllText(Path.Combine(
            dir!.FullName, "src/GraamFlows.Api/Samples/stacr25dna1_unified.json"));
        var deal = System.Text.Json.JsonSerializer.Deserialize<DealDto>(json,
            new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
            });
        deal.Should().NotBeNull();
        return deal!;
    }

    private static WaterfallResponse Run(DealDto deal)
    {
        var controller = new WaterfallController(NullLogger<WaterfallController>.Instance);
        var result = controller.Execute(new WaterfallRequest
        {
            ProjectionDate = new DateTime(2025, 1, 25),
            CollateralCashflows = Tape(),
            Deal = deal,
        });
        var ok = result.Result as OkObjectResult;
        ok.Should().NotBeNull("the waterfall must run: {0}", (result.Result as ObjectResult)?.Value);
        return (WaterfallResponse)ok!.Value!;
    }

    private static int LoadedAssemblies() => AssemblyLoadContext.Default.Assemblies.Count();

    [Fact]
    public void RepeatingTheSameRequestLoadsNoNewAssembly()
    {
        var first = Run(SampleDeal()); // compiles this deal's rules (and warms up the runtime)
        var before = LoadedAssemblies();

        WaterfallResponse last = first;
        for (var i = 0; i < 5; i++)
            last = Run(SampleDeal());

        LoadedAssemblies().Should().Be(before,
            "the default load context is never collected: an assembly loaded per request is a "
            + "leak that grows until the process is restarted");

        // Reusing the compiled rules must not change the answer.
        last.Summary.TranchesSummary.Keys.Should().BeEquivalentTo(first.Summary.TranchesSummary.Keys);
        foreach (var (name, summary) in first.Summary.TranchesSummary)
            last.Summary.TranchesSummary[name].Wal.Should().Be(summary.Wal, "class {0}", name);
    }

    [Fact]
    public void DifferentRulesAlsoLoadNoNewAssembly()
    {
        // Under the interpreter nothing is compiled, so even a deal with DIFFERENT rules loads no
        // new assembly — the per-request leak and the formula-compilation RCE are both gone. (Under
        // the removed Roslyn path this deal's renamed rules would have compiled their own assembly.)
        Run(SampleDeal());
        var before = LoadedAssemblies();

        var renamed = SampleDeal();
        renamed.DealName = renamed.DealName + "_LEAKTEST";
        Run(renamed);
        LoadedAssemblies().Should().Be(before,
            "the interpreter compiles no request-derived code, so a new rule set adds no assembly");
    }
}

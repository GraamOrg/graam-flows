using System.Text.Json;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>The made-up non-QM deal in the API's samples runs, and pays every class it should.</summary>
public class ExampleDealRunsTests
{
    private static readonly DateTime ProjectionDate = new(2024, 5, 1);

    private static DealDto ExampleDeal()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "GraamFlows.sln")))
            dir = dir.Parent;
        dir.Should().NotBeNull("the test must be able to find the repo root");

        var json = File.ReadAllText(Path.Combine(
            dir!.FullName, "src/GraamFlows.Api/Samples/example_nonqm_unified.json"));
        return JsonSerializer.Deserialize<DealDto>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    /// <summary>A pool that pays level principal and an 8% coupon over 60 months, with no losses.</summary>
    private static List<PeriodCashflowDto> Pool(double balance)
    {
        const int periods = 60;
        var principal = balance / periods;
        return Enumerable.Range(0, periods).Select(p => new PeriodCashflowDto
        {
            Period = p + 1,
            CashflowDate = ProjectionDate.AddMonths(p),
            GroupNum = "1",
            BeginBalance = balance - p * principal,
            Balance = balance - (p + 1) * principal,
            ScheduledPrincipal = principal,
            Interest = (balance - p * principal) * 0.08 / 12,
            NetInterest = (balance - p * principal) * 0.08 / 12,
            Wac = 8.0,
            NetWac = 8.0,
            Wam = periods - p,
        }).ToList();
    }

    [Fact]
    public void Every_class_is_repaid_with_interest_and_X_takes_the_excess()
    {
        var deal = ExampleDeal();
        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(new WaterfallRequest
        {
            ProjectionDate = ProjectionDate,
            CollateralCashflows = Pool(deal.BalanceAtIssuance!.Value),
            Deal = deal,
        });

        var ok = result.Result as OkObjectResult;
        ok.Should().NotBeNull("the waterfall must run: {0}", (result.Result as ObjectResult)?.Value);
        var paid = ((WaterfallResponse)ok!.Value!).TrancheCashflows;

        foreach (var tranche in deal.Tranches.Where(t => t.OriginalBalance > 0))
        {
            var rows = paid[tranche.TrancheName];
            rows.Sum(r => r.ScheduledPrincipal + r.UnscheduledPrincipal).Should()
                .BeApproximately(tranche.OriginalBalance, 0.01, "class {0} is repaid", tranche.TrancheName);
            rows.Sum(r => r.Interest).Should().BePositive("class {0} earns interest", tranche.TrancheName);
        }

        paid["X"].Sum(r => r.Interest).Should().BePositive("X takes what the other classes leave");
    }
}

using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     An asset states the subgroup of its group it is in (<see cref="AssetDto.Subgroup" />): the
///     collateral of a group paid by subgroup (<c>SUBGROUP_SPLIT</c>). Each subgroup is projected on
///     its own and comes back as rows of its group that state the subgroup, the rows the waterfall
///     reads, so a caller no longer projects each subgroup as a group of its own and relabels the
///     engine's rows before the waterfall.
/// </summary>
public class AssetSubgroupTests
{
    private static readonly DateTime ProjectionDate = new(2026, 1, 1);

    private static AssetDto Loan(string id, string group, string? subgroup, double balance, double rate) => new()
    {
        AssetName = id,
        AssetId = id,
        InterestRateType = "FRM",
        OriginalDate = ProjectionDate.AddMonths(-3),
        OriginalBalance = balance,
        CurrentBalance = balance,
        OriginalInterestRate = rate,
        CurrentInterestRate = rate,
        OriginalAmortizationTerm = 360,
        GroupNum = group,
        Subgroup = subgroup
    };

    private static IActionResult Calculate(params AssetDto[] assets) =>
        new CalcCollateralController(NullLogger<CalcCollateralController>.Instance).Calculate(
            new CalcCollateralRequest
            {
                Assets = assets.ToList(),
                ProjectionDate = ProjectionDate,
                Assumptions = new AssumptionsDto { PrepaymentType = "PSA", Cpr = 250.0, Cdr = 0.0 }
            }).Result!;

    private static List<PeriodCashflowDto> Rows(params AssetDto[] assets) =>
        Calculate(assets).Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<CalcCollateralResponse>().Subject.Cashflows;

    private static string Error(params AssetDto[] assets)
    {
        var refused = Calculate(assets).Should().BeOfType<BadRequestObjectResult>().Subject.Value!;
        return refused.GetType().GetProperty("error")!.GetValue(refused)!.ToString()!;
    }

    [Fact]
    public void A_Subgroups_Rows_Are_Its_Groups_Rows_Stating_The_Subgroup()
    {
        var rows = Rows(
            Loan("G1", "1", null, 50_000_000, 6.0),
            Loan("G2A", "2", "2A", 30_000_000, 5.5),
            Loan("G2B", "2", "2B", 20_000_000, 7.0));

        rows.Select(r => (r.GroupNum, r.Subgroup)).Distinct().Should().BeEquivalentTo(new[]
        {
            ("1", (string?)null), ("2", "2A"), ("2", "2B")
        });
        rows.Where(r => r.Subgroup == "2A").First().BeginBalance.Should().BeApproximately(30_000_000, 1e-6);
        rows.Where(r => r.Subgroup == "2B").First().BeginBalance.Should().BeApproximately(20_000_000, 1e-6);
    }

    [Fact]
    public void They_Equal_Each_Subgroup_Projected_As_A_Group_And_Relabelled()
    {
        // What a caller did before: project "2A" and "2B" as groups, then relabel the rows.
        var stated = Rows(
            Loan("G1", "1", null, 50_000_000, 6.0),
            Loan("G2A", "2", "2A", 30_000_000, 5.5),
            Loan("G2B", "2", "2B", 20_000_000, 7.0));
        var relabelled = Rows(
                Loan("G1", "1", null, 50_000_000, 6.0),
                Loan("G2A", "2A", null, 30_000_000, 5.5),
                Loan("G2B", "2B", null, 20_000_000, 7.0))
            .Select(r =>
            {
                if (r.GroupNum is "2A" or "2B")
                {
                    r.Subgroup = r.GroupNum;
                    r.GroupNum = "2";
                }

                return r;
            }).ToList();

        stated.Should().BeEquivalentTo(relabelled, o => o.WithStrictOrdering());
    }

    [Fact]
    public void A_Subgroup_Named_Like_A_Group_Is_Refused()
    {
        Error(Loan("G1", "1", null, 50_000_000, 6.0), Loan("G2", "2", "1", 30_000_000, 5.5))
            .Should().Contain("subgroup 1 is also a group number");
    }

    [Fact]
    public void Two_Groups_Subgroups_Of_One_Name_Are_Each_Projected_On_Their_Own()
    {
        // GNMA 2025-007 has a Subgroup 2A and holds a class of GNMA 2021-073, whose own Subgroup 2A's loans
        // are posted under "2021-073:1".
        AssetDto[] one =
        [
            Loan("P2A", "2", "2A", 30_000_000, 5.5), Loan("P2B", "2", "2B", 20_000_000, 7.0)
        ];
        AssetDto[] held =
        [
            Loan("H2A", "2021-073:1", "2A", 11_000_000, 3.0), Loan("H2B", "2021-073:1", "2B", 9_000_000, 3.5)
        ];

        var together = Rows([one[0], held[0], one[1], held[1]]);

        together.Select(r => (r.GroupNum, r.Subgroup)).Distinct().Should().BeEquivalentTo(new[]
        {
            ("2", "2A"), ("2", "2B"), ("2021-073:1", "2A"), ("2021-073:1", "2B")
        });
        // Each group's rows are what it is projected to alone: neither takes in the other's loans. (Period is
        // the row's number in the response, so it counts the other group's rows too.)
        together.Where(r => r.GroupNum == "2").Should()
            .BeEquivalentTo(Rows(one), o => o.WithStrictOrdering().Excluding(r => r.Period));
        together.Where(r => r.GroupNum == "2021-073:1").Should()
            .BeEquivalentTo(Rows(held), o => o.WithStrictOrdering().Excluding(r => r.Period));
    }

    [Fact]
    public void A_Reverse_Mortgage_Participation_Cannot_State_A_Subgroup()
    {
        var rm = Loan("RM", "1", "1A", 10_000_000, 5.0);
        rm.AssetType = ReverseMortgageCollateral.AssetType;
        Error(rm).Should().Contain("reverse mortgage participation cannot state a subgroup");
    }
}

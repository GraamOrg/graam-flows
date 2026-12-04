using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Objects.TypeEnum;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     An unknown prepaymentType is refused by name wherever assumptions are built. It used to run as CPR
///     (the parse's default branch), so a convention the engine does not model answered as a CPR run.
/// </summary>
public class UnknownPrepaymentTypeTests
{
    [Theory]
    [InlineData(null, PrepaymentTypeEnum.CPR)]
    [InlineData("", PrepaymentTypeEnum.CPR)]
    [InlineData("CPR", PrepaymentTypeEnum.CPR)]
    [InlineData(" cpr ", PrepaymentTypeEnum.CPR)]
    [InlineData("ABS", PrepaymentTypeEnum.ABS)]
    [InlineData("SMM", PrepaymentTypeEnum.SMM)]
    [InlineData("CPY", PrepaymentTypeEnum.CPY)]
    [InlineData("PSA", PrepaymentTypeEnum.PSA)]
    public void KnownConventions_Parse(string? value, PrepaymentTypeEnum expected) =>
        AssumptionsFactory.ParsePrepaymentType(value).Should().Be(expected);

    [Theory]
    [InlineData("CPB")]
    [InlineData("PercentCPR")]
    [InlineData("HEP")]
    public void UnknownConvention_IsRefusedByName(string value)
    {
        var act = () => AssumptionsFactory.ParsePrepaymentType(value);
        act.Should().Throw<ArgumentException>().WithMessage($"*\"{value}\"*not a recognized prepayment convention*");
    }

    [Fact]
    public void UnknownConvention_RefusedWhenAssumptionsAreBuilt()
    {
        // The waterfall builds its reinvestment assumptions here without the collateral endpoint's
        // validation in front of it.
        var act = () => AssumptionsFactory.CreateAssumptions(new DateTime(2026, 1, 1), 0,
            new GraamFlows.Api.Models.AssumptionsDto { Cpr = 10, PrepaymentType = "CPB" });
        act.Should().Throw<ArgumentException>().WithMessage("*\"CPB\"*");
    }
}

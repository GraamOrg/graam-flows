using System.Reflection;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using GraamFlows.Api.Transformers;
using GraamFlows.Objects.DataObjects;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     The DTO seam for the OC target's optional forms (<c>subtractAmt</c>, <c>minimumAmt</c>,
///     <c>afterPaidInFull</c>): the API controller and the CLI runner both carry them, and a form
///     that cannot be read is refused.
/// </summary>
public class OcTargetFormsWiringTests
{
    private static readonly DateTime FactorDate = new(2024, 1, 1);

    private static IDeal Build(Type owner, DealDto dto)
    {
        var m = owner.GetMethod("BuildDeal", BindingFlags.NonPublic | BindingFlags.Static);
        m.Should().NotBeNull($"{owner.Name}.BuildDeal must exist for this seam to be testable");
        return (IDeal)m!.Invoke(null, new object?[] { dto, FactorDate, null })!;
    }

    private static TrancheDto Note(string name, int order) => new()
    {
        TrancheName = name, OriginalBalance = 1_000_000, TrancheType = "Offered",
        CashflowType = "PI", CouponType = "Fixed", FixedCoupon = 4.0,
        SubordinationOrder = order, FirstPayDate = FactorDate.AddMonths(1)
    };

    private static DealDto Dto(OcTargetDto oc) => new()
    {
        DealName = "wiring",
        WaterfallType = "ComposableStructure",
        Tranches = new List<TrancheDto> { Note("A1", 1), Note("A2a", 2), Note("A2b", 3) },
        UnifiedWaterfall = new UnifiedWaterfallDto
        {
            Steps = new List<WaterfallStepDto>
            {
                new() { Type = "INTEREST", Structure = Seq("A1", "A2a", "A2b") },
                new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq("A1", "A2a", "A2b") },
                new() { Type = "WRITEDOWN", Structure = Seq("A1", "A2a", "A2b") },
                new() { Type = "EXCESS_TURBO", Structure = Seq("A1", "A2a", "A2b"), OcTarget = oc }
            }
        },
    };

    private static PayableStructureDto Seq(params string[] t) => new() { Type = "SEQ", Tranches = t.ToList() };

    public static IEnumerable<object[]> Readers => new List<object[]>
    {
        new object[] { typeof(WaterfallController) },
        new object[] { typeof(GraamFlows.Cli.Services.WaterfallRunner) },
    };

    [Theory]
    [MemberData(nameof(Readers))]
    public void EveryReaderCarriesEachForm(Type reader)
    {
        var cfg = Build(reader, Dto(new OcTargetDto
        {
            TargetPct = 0.14, FloorAmt = 15_000, SubtractAmt = 10_000, MinimumAmt = 5_000, CapAmt = 50_000,
            TargetPctOfPool = true,
            AfterPaidInFull = new OcTargetStepDownDto { Classes = new List<string> { "A2a", "A2b" }, TargetPct = 0.13 }
        })).OcTargetConfig!;

        cfg.SubtractAmt.Should().Be(10_000);
        cfg.MinimumAmt.Should().Be(5_000);
        cfg.CapAmt.Should().Be(50_000);
        cfg.StepDown!.Classes.Should().Equal("A2a", "A2b");
        cfg.StepDown.TargetPct.Should().Be(0.13);
        cfg.TargetPctOfPool.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public void WithoutAFormNoReaderSetsOne(Type reader)
    {
        var cfg = Build(reader, Dto(new OcTargetDto { TargetPct = 0.14, FloorAmt = 15_000 })).OcTargetConfig!;

        cfg.SubtractAmt.Should().Be(0);
        cfg.MinimumAmt.Should().BeNull();
        cfg.CapAmt.Should().BeNull();
        cfg.StepDown.Should().BeNull();
        cfg.TargetPctOfPool.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public void EveryReaderCarriesAStepOnADate(Type reader)
    {
        var cfg = Build(reader, Dto(new OcTargetDto
        {
            TargetPct = 0.0075, UseInitialBalance = true, CutoffBalance = 1_000_000,
            AfterDate = new OcTargetDateStepDto { Date = new DateTime(2016, 9, 30), TargetPct = 0.0225 }
        })).OcTargetConfig!;

        cfg.StepDown!.AfterDate.Should().Be(new DateTime(2016, 9, 30));
        cfg.StepDown.Classes.Should().BeEmpty();
        cfg.StepDown.TargetPct.Should().Be(0.0225);
    }

    [Fact]
    public void AStepOnADateWithAStepOnClassesIsRefused() =>
        Apply(new OcTargetDto
        {
            AfterPaidInFull = new OcTargetStepDownDto { Classes = new List<string> { "A1" }, TargetPct = 0.13 },
            AfterDate = new OcTargetDateStepDto { Date = new DateTime(2016, 9, 30), TargetPct = 0.0225 }
        }).Should().Throw<InvalidOperationException>().WithMessage("*both stated*");

    [Fact]
    public void AStepOnNoDateIsRefused() =>
        Apply(new OcTargetDto { AfterDate = new OcTargetDateStepDto { TargetPct = 0.0225 } })
            .Should().Throw<InvalidOperationException>().WithMessage("*afterDate has no date*");

    [Theory]
    [InlineData(2.25)]
    [InlineData(-0.01)]
    public void AStepOnADateShareOutsideZeroToOneIsRefused(double pct) =>
        Apply(new OcTargetDto { AfterDate = new OcTargetDateStepDto { Date = new DateTime(2016, 9, 30), TargetPct = pct } })
            .Should().Throw<InvalidOperationException>().WithMessage("*a fraction from 0 to 1*");

    private static Action Apply(OcTargetDto dto) =>
        () => OcTargetFormsMapper.Apply(new OcTargetConfig(), dto, new[] { "A1", "A2a", "A2b" }, "d");

    [Fact]
    public void AStepDownOnAClassTheDealDoesNotHaveIsRefused() =>
        Apply(new OcTargetDto
        {
            AfterPaidInFull = new OcTargetStepDownDto { Classes = new List<string> { "A2" }, TargetPct = 0.13 }
        }).Should().Throw<InvalidOperationException>().WithMessage("*A2, which the deal does not have*");

    [Fact]
    public void AStepDownNamingNoClassIsRefused() =>
        Apply(new OcTargetDto { AfterPaidInFull = new OcTargetStepDownDto { TargetPct = 0.13 } })
            .Should().Throw<InvalidOperationException>().WithMessage("*names no class*");

    [Theory]
    [InlineData(13.0)]
    [InlineData(-0.01)]
    public void AStepDownShareOutsideZeroToOneIsRefused(double pct) =>
        Apply(new OcTargetDto
        {
            AfterPaidInFull = new OcTargetStepDownDto { Classes = new List<string> { "A1" }, TargetPct = pct }
        }).Should().Throw<InvalidOperationException>().WithMessage("*a fraction from 0 to 1*");

    [Fact]
    public void ANegativeSubtractAmountIsRefused() =>
        Apply(new OcTargetDto { SubtractAmt = -1 }).Should().Throw<InvalidOperationException>()
            .WithMessage("*subtractAmt*");

    [Fact]
    public void ANegativeCapIsRefused() =>
        Apply(new OcTargetDto { CapAmt = -1 }).Should().Throw<InvalidOperationException>()
            .WithMessage("*capAmt*");

    [Fact]
    public void ANegativeMinimumIsRefused() =>
        Apply(new OcTargetDto { MinimumAmt = -1 }).Should().Throw<InvalidOperationException>()
            .WithMessage("*minimumAmt*");
}

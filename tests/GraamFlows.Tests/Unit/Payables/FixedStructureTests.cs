using FluentAssertions;
using GraamFlows.Tests.Fixtures;
using GraamFlows.Tests.Helpers;
using GraamFlows.Waterfall;
using GraamFlows.Waterfall.Structures.PayableStructures;
using Xunit;

namespace GraamFlows.Tests.Unit.Payables;

/// <summary>
/// Tests for FixedStructure.
/// Pays a fixed amount to the primary tranche, remainder to support.
/// </summary>
public class FixedStructureTests
{
    private readonly DateTime _testDate = TestConstants.DefaultFirstPayDate;
    private readonly ConstantTestRateProvider _rateProvider = new();

    [Fact]
    public void PaySp_FixedAmountToFirst_RemainderToSupport()
    {
        var primary = TestPayableBuilder.Mock(balance: 1000, name: "Primary");
        var support = TestPayableBuilder.Mock(balance: 500, name: "Support");
        var fixedStruct = new FixedStructure(300, primary, support);

        fixedStruct.PaySp(null, _testDate, 500, () => { });

        primary.TotalSpPaid.Should().Be(300);
        support.TotalSpPaid.Should().Be(200);
    }

    [Fact]
    public void PaySp_InsufficientForFixed_AllToFixed()
    {
        var primary = TestPayableBuilder.Mock(balance: 1000, name: "Primary");
        var support = TestPayableBuilder.Mock(balance: 500, name: "Support");
        var fixedStruct = new FixedStructure(300, primary, support);

        fixedStruct.PaySp(null, _testDate, 200, () => { });

        primary.TotalSpPaid.Should().Be(200);
        support.TotalSpPaid.Should().Be(0);
    }

    [Fact]
    public void PaySp_FixedExceedsBalance_CappedAtBalance()
    {
        var primary = TestPayableBuilder.Mock(balance: 100, name: "Primary");
        var support = TestPayableBuilder.Mock(balance: 500, name: "Support");
        var fixedStruct = new FixedStructure(300, primary, support);

        fixedStruct.PaySp(null, _testDate, 500, () => { });

        primary.TotalSpPaid.Should().Be(100);
        support.TotalSpPaid.Should().BeApproximately(400, 1);
    }

    [Fact]
    public void PayInterest_PrimaryFirst()
    {
        var primary = TestPayableBuilder.Mock(interestDue: 200, name: "Primary");
        var support = TestPayableBuilder.Mock(interestDue: 100, name: "Support");
        var fixedStruct = new FixedStructure(300, primary, support);

        var paid = fixedStruct.PayInterest(null, _testDate, 300, _rateProvider, null);

        paid.Should().Be(300);
        primary.TotalInterestPaid.Should().Be(200);
        support.TotalInterestPaid.Should().Be(100);
    }

    [Fact]
    public void CurrentBalance_SumsBoth()
    {
        var primary = TestPayableBuilder.Mock(balance: 1000);
        var support = TestPayableBuilder.Mock(balance: 500);
        var fixedStruct = new FixedStructure(300, primary, support);

        fixedStruct.CurrentBalance(_testDate).Should().Be(1500);
    }

    [Fact]
    public void One_amount_per_date_is_shared_by_the_structures_of_each_principal_source()
    {
        var primary = TestPayableBuilder.Mock(balance: 10_000, name: "Primary");
        var support = TestPayableBuilder.Mock(balance: 10_000, name: "Support");
        var ledger = new FixedAmountLedger();
        FixedStructure Step() => new(300, primary, support, ledger);

        Step().PaySp(null, _testDate, 200, () => { });
        Step().PayUsp(null, _testDate, 250, () => { });
        Step().PayRp(null, _testDate, 50, () => { });

        primary.TotalSpPaid.Should().Be(200);
        primary.TotalUspPaid.Should().Be(100, "the scheduled principal used 200 of the 300");
        primary.TotalRpPaid.Should().Be(0);
        support.TotalUspPaid.Should().Be(150);
        support.TotalRpPaid.Should().Be(50);
    }

    [Fact]
    public void The_amount_starts_again_on_the_next_date_without_what_was_not_paid()
    {
        var primary = TestPayableBuilder.Mock(balance: 10_000, name: "Primary");
        var support = TestPayableBuilder.Mock(balance: 10_000, name: "Support");
        var fixedStruct = new FixedStructure(300, primary, support);

        fixedStruct.PaySp(null, _testDate, 100, () => { });
        fixedStruct.PaySp(null, _testDate.AddMonths(1), 900, () => { });

        primary.TotalSpPaid.Should().Be(400);
        support.TotalSpPaid.Should().Be(600);
    }

    [Fact]
    public void Different_amounts_do_not_share()
    {
        var a = TestPayableBuilder.Mock(balance: 10_000, name: "A");
        var b = TestPayableBuilder.Mock(balance: 10_000, name: "B");
        var support = TestPayableBuilder.Mock(balance: 10_000, name: "Support");
        var ledger = new FixedAmountLedger();

        new FixedStructure(300, a, support, ledger).PaySp(null, _testDate, 300, () => { });
        new FixedStructure(300, b, support, ledger).PaySp(null, _testDate, 300, () => { });

        a.TotalSpPaid.Should().Be(300);
        b.TotalSpPaid.Should().Be(300, "the same dollars to another class is another amount");
    }

    [Fact]
    public void A_writedown_does_not_use_the_amount()
    {
        var primary = TestPayableBuilder.Mock(balance: 10_000, name: "Primary");
        var support = TestPayableBuilder.Mock(balance: 10_000, name: "Support");
        var fixedStruct = new FixedStructure(300, primary, support);

        fixedStruct.PayWritedown(null, _testDate, 300, () => { });
        fixedStruct.PaySp(null, _testDate, 300, () => { });

        primary.TotalSpPaid.Should().Be(300);
    }
}

using FluentAssertions;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Tests.Fixtures;
using GraamFlows.Tests.Helpers;
using Xunit;

namespace GraamFlows.Tests.Unit.Waterfall;

/// <summary>
/// A Guaranteed Maturity Class (<c>guaranteedMaturityDate</c>), as Freddie Mac and Fannie Mae issue
/// them: an underlying pass-through class GX is paid the group's principal; "principal payments
/// allocated to GX, as described above, will be distributed to GB, while outstanding"; GI's notional
/// "reduces proportionately with" GB; and GB is "subject to a GMC Mandatory Redemption": the guarantor
/// redeems it on its Final Payment Date "by paying a redemption price equal to 100% of the unpaid
/// principal amount ... plus interest at the applicable Class Coupon accrued during the related
/// Accrual Period". GX goes on paying to its own final date.
///
/// The fixture's pool is 100M and returns 5M of principal every month for 20 months, all of it to GX.
/// GB's guaranteed maturity is the 6th Payment Date: it is paid that Payment Date's 5M, then the 70M
/// left.
/// </summary>
public class GuaranteedMaturityTests
{
    private static readonly DateTime FirstPayDate = TestConstants.DefaultFirstPayDate;
    private const double Monthly = 5_000_000;
    private static DateTime PaymentDate(int k) => FirstPayDate.AddMonths(k - 1);

    private static CollateralCashflows Pool()
    {
        var builder = new TestCollateralBuilder().WithGroupNum("1");
        var balance = 100_000_000.0;
        for (var i = 0; i < 20; i++)
        {
            builder.WithPeriod(date: FirstPayDate.AddMonths(i), beginBalance: balance,
                scheduledPrincipal: Monthly, unscheduledPrincipal: 0, interest: 400_000,
                defaultedPrincipal: 0, recoveryPrincipal: 0);
            balance -= Monthly;
        }

        return builder.Build();
    }

    private static TestDealBuilder Deal(DateTime? guaranteed)
    {
        var builder = new TestDealBuilder()
            .WithTranche("GX", 100_000_000, 4.8, subOrder: 0)
            .WithExchangeClassStatingCoupon("GB", 50, 3.9, "GX")
            .WithNotionalClass("GI", "GB", 100_000_000, 0.9)
            .WithSequentialWaterfall("GX");
        if (guaranteed != null)
            builder.WithGuaranteedMaturity("GB", guaranteed.Value);
        return builder;
    }

    private static Dictionary<DateTime, TrancheCashflow> Rows(DealCashflows cf, string tranche) =>
        cf.TrancheCashflows.Single(t => t.Key.TrancheName == tranche).Value.Cashflows;

    private static double Principal(TrancheCashflow c) => c.ScheduledPrincipal + c.UnscheduledPrincipal;

    [Fact]
    public void TheClassIsPaidItsUnderlyingPrincipalThenTheRestOfItsBalanceOnItsGuaranteedMaturity()
    {
        // Stated as a mid-month date: the Payment Date in that month is the one.
        var (_, cf) = Deal(new DateTime(PaymentDate(6).Year, PaymentDate(6).Month, 1)).BuildAndRun(Pool());
        var gb = Rows(cf, "GB");

        for (var k = 1; k <= 5; k++)
            Principal(gb[PaymentDate(k)]).Should().BeApproximately(Monthly, 0.01,
                "before its guaranteed maturity GB is paid what GX is paid");
        var redeemed = gb[PaymentDate(6)];
        Principal(redeemed).Should().BeApproximately(75_000_000, 0.01,
            "the 6th Payment Date's 5M, then the 70M the guarantor pays");
        redeemed.UnscheduledPrincipal.Should().BeApproximately(70_000_000, 0.01,
            "the redemption is reported as unscheduled principal, as a call's payoff is");
        redeemed.Balance.Should().BeApproximately(0, 0.01);
        redeemed.Interest.Should().BeApproximately(75_000_000 * 0.039 / 12, 1,
            "the Payment Date's interest at its coupon, on its balance before either payment");

        foreach (var row in gb.Where(r => r.Key > PaymentDate(6)))
        {
            Principal(row.Value).Should().Be(0, "a redeemed class is paid none of GX's principal");
            row.Value.Interest.Should().Be(0, "nor any of its interest");
        }
    }

    [Fact]
    public void TheUnderlyingClassGoesOnPayingAsIfThereWereNoRedemption()
    {
        var (_, plain) = Deal(null).BuildAndRun(Pool());
        var (_, gmc) = Deal(PaymentDate(6)).BuildAndRun(Pool());
        var before = Rows(plain, "GX");
        var after = Rows(gmc, "GX");

        after.Keys.Should().BeEquivalentTo(before.Keys);
        foreach (var date in before.Keys)
        {
            Principal(after[date]).Should().BeApproximately(Principal(before[date]), 0.01);
            after[date].Interest.Should().BeApproximately(before[date].Interest, 0.01);
        }

        Principal(after[PaymentDate(20)]).Should().BeApproximately(Monthly, 0.01,
            "GX is paid to its own last Payment Date");
    }

    [Fact]
    public void TheNotionalThatFollowsTheClassEndsWithIt()
    {
        var (_, cf) = Deal(PaymentDate(6)).BuildAndRun(Pool());
        var gi = Rows(cf, "GI");

        gi[PaymentDate(5)].Balance.Should().BeApproximately(75_000_000, 0.01);
        gi[PaymentDate(6)].Balance.Should().BeApproximately(0, 0.01,
            "GI's notional reduces proportionately with GB, so the redemption retires it");
        gi.Where(r => r.Key > PaymentDate(6)).Should().OnlyContain(r => r.Value.Balance < 0.01,
            "a notional of nothing accrues nothing");
    }

    [Fact]
    public void AnExchangeClassMadeOfTheGuaranteedClassEndsWithIt()
    {
        // A MACR class GA of all of GB: its principal is GB's, the redemption included.
        var (_, cf) = Deal(PaymentDate(6))
            .WithExchangeClass("GA", 60, "GB")
            .BuildAndRun(Pool());
        var ga = Rows(cf, "GA");

        Principal(ga[PaymentDate(6)]).Should().BeApproximately(75_000_000, 0.01);
        ga[PaymentDate(6)].Balance.Should().BeApproximately(0, 0.01);
        ga.Where(r => r.Key > PaymentDate(6)).Should().OnlyContain(r => Principal(r.Value) == 0);
    }

    [Fact]
    public void AGuaranteedMaturityAfterTheUnderlyingRetiresChangesNothing()
    {
        var (_, plain) = Deal(null).BuildAndRun(Pool());
        var (_, late) = Deal(PaymentDate(40)).BuildAndRun(Pool());
        var before = Rows(plain, "GB");
        var after = Rows(late, "GB");
        foreach (var date in before.Keys)
            Principal(after[date]).Should().BeApproximately(Principal(before[date]), 0.01);
    }

    [Fact]
    public void AGuaranteedMaturityOnAClassTheWaterfallPaysIsRefused()
    {
        var builder = new TestDealBuilder()
            .WithTranche("GX", 100_000_000, 4.8, subOrder: 0)
            .WithSequentialWaterfall("GX")
            .WithGuaranteedMaturity("GX", PaymentDate(6));
        var act = () => builder.BuildAndRun(Pool());
        act.Should().Throw<Exception>().Which.ToString().Should()
            .Contain("GX states a guaranteedMaturityDate").And.Contain("payFrom \"Exchange\"");
    }

    [Fact]
    public void ARedeemedClassReportsEveryPaymentDateToTheDealsEndAtNothing()
    {
        // As every other retired class does: a reader lining classes up by Payment Date finds it.
        var (_, cf) = Deal(PaymentDate(6)).BuildAndRun(Pool());
        var gb = Rows(cf, "GB");
        var gx = Rows(cf, "GX");

        gb.Keys.Should().BeEquivalentTo(gx.Keys, "the redeemed class has a row on each of the deal's Payment Dates");
        foreach (var row in gb.Where(r => r.Key > PaymentDate(6)).Select(r => r.Value))
        {
            row.BeginBalance.Should().Be(0);
            row.Balance.Should().Be(0);
            Principal(row).Should().Be(0);
            row.Interest.Should().Be(0);
        }
    }

    [Fact]
    public void AGuaranteedMaturityOnAnInterestOnlyClassIsRefused()
    {
        // An exchange class sent as an interest-only tranche has no principal to redeem: its notional
        // would be zeroed on the date.
        var deal = Deal(null).WithExchangeClass("GJ", 70, "GX").WithGuaranteedMaturity("GJ", PaymentDate(6)).Build();
        ((GraamFlows.Domain.Tranche)deal.Tranches.First(t => t.TrancheName == "GJ")).CashflowType = "IO";
        var act = () => GraamFlows.Waterfall.GuaranteedMaturity.Validate(deal);
        act.Should().Throw<Exception>().Which.ToString().Should()
            .Contain("GJ states a guaranteedMaturityDate").And.Contain("interest-only");
    }

    [Fact]
    public void AGuaranteedMaturityOnAClassWhoseNotionalFollowsAnotherIsRefused()
    {
        var deal = Deal(null).WithExchangeClass("GJ", 70, "GX").WithGuaranteedMaturity("GJ", PaymentDate(6)).Build();
        ((GraamFlows.Domain.DealStructure)deal.DealStructures.First(ds => ds.ClassGroupName == "GJ"))
            .NotionalReference = "GX";
        var act = () => GraamFlows.Waterfall.GuaranteedMaturity.Validate(deal);
        act.Should().Throw<Exception>().Which.ToString().Should()
            .Contain("GJ states a guaranteedMaturityDate").And.Contain("interest-only");
    }

    [Fact]
    public void AGuaranteedMaturityOnAClassOfAccretingClassesIsRefused()
    {
        var deal = (GraamFlows.Domain.Deal)Deal(PaymentDate(6)).Build();
        deal.AccretingPassThroughs = new[] { new AccretingPassThroughConfig { PrincipalClasses = new[] { "GX" } } };
        var act = () => GraamFlows.Waterfall.GuaranteedMaturity.Validate(deal);
        act.Should().Throw<Exception>().Which.ToString().Should()
            .Contain("GB states a guaranteedMaturityDate").And.Contain("accreting pass-through");
    }

    [Fact]
    public void AGuaranteedMaturityBeforeTheFirstPaymentDateIsRefused()
    {
        var act = () => Deal(FirstPayDate.AddMonths(-1)).BuildAndRun(Pool());
        act.Should().Throw<Exception>().Which.ToString().Should()
            .Contain("GB states a guaranteedMaturityDate").And.Contain("before its first Payment Date");
    }

    [Fact]
    public void AGuaranteedMaturityInTheFirstPaymentDatesMonthIsAccepted()
    {
        var (_, cf) = Deal(new DateTime(FirstPayDate.Year, FirstPayDate.Month, 1)).BuildAndRun(Pool());
        Rows(cf, "GB")[PaymentDate(1)].Balance.Should().BeApproximately(0, 0.01);
    }
}

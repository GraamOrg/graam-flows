using FluentAssertions;
using GraamFlows.Api.Models;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A loan started partway through, from its own balance and the rate in force, is the same loan: the
///     rows left are the rows it would have had, run from its first payment (the month after its
///     OriginalDate). An adjustable-rate loan started past its first reset used to take each later reset a
///     month early, and one started on the month its interest-only period ends never amortized.
/// </summary>
public class LoanStartedPartwayTests
{
    private static readonly DateTime Originated = new(2026, 7, 1);

    private static AssetDto Loan(Action<AssetDto> terms)
    {
        var a = new AssetDto
        {
            AssetName = "L1", AssetId = "L1", InterestRateType = "FRM",
            OriginalDate = Originated, OriginalBalance = 1_000_000, CurrentBalance = 1_000_000,
            OriginalInterestRate = 4, CurrentInterestRate = 4, OriginalAmortizationTerm = 360,
            ServiceFee = 0, GroupNum = "1",
        };
        terms(a);
        return a;
    }

    private static void FiveOne(AssetDto a)
    {
        a.InterestRateType = "ARM";
        a.InitialAdjustmentPeriod = 60;
        a.AdjustmentPeriod = 12;
        a.IndexName = "Sofr30Avg";
        a.IndexMargin = 3;
        a.LifeAdjustmentCap = 9;
        a.LifeAdjustmentFloor = 0;
        a.AdjustmentCap = 1;
    }

    private static List<PeriodCashflowDto> Rows(AssetDto asset, int paymentsMade)
    {
        // Index 3 + 3 = 6: the coupon steps 4, 5, 6 under the one-point cap.
        return ArmResetCapsTests.Run(asset, new List<double[]> { new[] { 0.0, 3.0 } },
                projectionDate: Originated.AddMonths(paymentsMade + 1))
            .Cashflows.Where(c => c.BeginBalance > 0.01).OrderBy(c => c.Period).ToList();
    }

    private static double Coupon(PeriodCashflowDto c) => Math.Round(c.Interest * 1200 / c.BeginBalance, 3);

    [Theory]
    [InlineData(1)]
    [InlineData(23)]
    [InlineData(59)]
    [InlineData(61)]
    [InlineData(63)]
    [InlineData(71)]
    [InlineData(72)]
    [InlineData(73)]
    [InlineData(100)]
    public void AnAdjustableRateLoan_ResetsInTheSameMonths(int paymentsMade)
    {
        var whole = Rows(Loan(FiveOne), 0);
        var rest = whole.Skip(paymentsMade).ToList();
        var started = Rows(Loan(a =>
        {
            FiveOne(a);
            a.CurrentBalance = rest[0].BeginBalance;
            a.CurrentInterestRate = Coupon(rest[0]);
            a.DebtService = rest[0].Interest + rest[0].ScheduledPrincipal;
        }), paymentsMade);

        started.Select(Coupon).Should().Equal(rest.Select(Coupon));
        started.Zip(rest).Should().OnlyContain(r => Math.Abs(r.First.BeginBalance - r.Second.BeginBalance) < 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(59)]
    [InlineData(60)]
    [InlineData(61)]
    [InlineData(100)]
    public void AnInterestOnlyLoan_AmortizesFromTheSameMonth(int paymentsMade)
    {
        static void Io(AssetDto a) { a.IsIO = true; a.IOTerm = 60; }
        var rest = Rows(Loan(Io), 0).Skip(paymentsMade).ToList();
        var started = Rows(Loan(a => { Io(a); a.CurrentBalance = rest[0].BeginBalance; }), paymentsMade);

        started.Should().HaveCount(rest.Count);
        started.Zip(rest).Should().OnlyContain(r => Math.Abs(r.First.BeginBalance - r.Second.BeginBalance) < 1);
    }

    [Fact]
    public void AResetInTheFirstRow_ReadsTheIndex()
    {
        // 60 payments made, so the first reset is this row's. Unlimited, it is index + margin: 3 + 3. The
        // index was read as 0 there.
        var r = Rows(Loan(a => { FiveOne(a); a.AdjustmentCap = 100; }), 60);
        Coupon(r[0]).Should().Be(6);
    }

    [Fact]
    public void ALoanResettingMonthly_KeepsItsStatedRateInTheFirstRow()
    {
        var r = Rows(Loan(a => { FiveOne(a); a.InitialAdjustmentPeriod = 1; a.AdjustmentPeriod = 1; a.AdjustmentCap = 100; }), 30);
        r.Take(2).Select(Coupon).Should().Equal(4, 6);
    }
}

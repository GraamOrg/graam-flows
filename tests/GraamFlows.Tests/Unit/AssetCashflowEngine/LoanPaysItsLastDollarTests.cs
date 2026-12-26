using FluentAssertions;
using GraamFlows.Assumptions;
using GraamFlows.Domain;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.Functions;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Objects.Util;
using Xunit;

namespace GraamFlows.Tests.Unit.AssetCashflowEngine;

/// <summary>
///     A loan ends once less than $1 of it is left, and pays what is left. It used to end without paying it,
///     so up to $1 of every loan was never paid: at a fast prepayment speed the class it backed kept that
///     balance, and earned interest on it, to the end of the run.
/// </summary>
public class LoanPaysItsLastDollarTests
{
    private static readonly DateTime FirstProjDate = new(2024, 6, 1);

    private static Asset Loan(double balance = 1_000_000, int term = 360, int ioTerm = 0, int balloonAmortTerm = 0,
        AmortizationType amortType = AmortizationType.Amortizing, double? forbearance = null)
    {
        return new Asset
        {
            AssetName = "A",
            AssetId = "A",
            InterestRateType = InterestRateType.FRM,
            AmortizationType = amortType,
            OriginalDate = new DateTime(2024, 5, 1),
            OriginalBalance = balance,
            CurrentBalance = balance,
            BalanceAtIssuance = balance,
            OriginalInterestRate = 6.0,
            CurrentInterestRate = 6.0,
            OriginalAmortizationTerm = term,
            IOTerm = ioTerm,
            BalloonAmortizationTerm = balloonAmortTerm,
            ForbearanceAmt = forbearance,
            ServiceFee = 0.0,
            GroupNum = "1",
            IsIO = false
        };
    }

    private static List<PeriodCashflows> Run(double cprPct, double cdrPct, params Asset[] loans)
    {
        var anchor = DateUtil.CalcAbsT(FirstProjDate);
        IRateProvider rates = null!;
        return CfCore.GenerateAssetCashflows(loans.Cast<IAsset>().ToList(), FirstProjDate, null,
                _ => new AssetAssumptions(
                    PrepaymentTypeEnum.CPR, new ConstVector(anchor, cprPct),
                    DefaultTypeEnum.CDR, new ConstVector(anchor, cdrPct),
                    new ConstVector(anchor, 40.0)), rates)
            .PeriodCashflows.OrderBy(p => p.CashflowDate).ToList();
    }

    private static double PrincipalOut(IEnumerable<PeriodCashflows> rows)
    {
        return rows.Sum(p => p.ScheduledPrincipal + p.UnscheduledPrincipal + p.DefaultedPrincipal);
    }

    [Theory]
    [InlineData(40.0, 0.0)]
    [InlineData(70.0, 0.0)]
    [InlineData(95.0, 0.0)]
    [InlineData(70.0, 10.0)]
    public void ALevelPayLoan_AtAFastSpeed_PaysAllOfItsBalance(double cpr, double cdr)
    {
        var rows = Run(cpr, cdr, Loan());

        PrincipalOut(rows).Should().BeApproximately(1_000_000, 1e-6);
        rows.Last().Balance.Should().Be(0.0);
        rows.Count.Should().BeLessThanOrEqualTo(360, "the loan's own schedule ends it");
    }

    [Fact]
    public void ABalloonAnInterestOnlyAndABulletLoan_PayAllOfTheirBalance()
    {
        foreach (var loan in new[]
                 {
                     Loan(term: 120, balloonAmortTerm: 360),
                     Loan(term: 120, ioTerm: 120),
                     Loan(term: 120, ioTerm: 60, balloonAmortTerm: 360),
                     Loan(term: 120, amortType: AmortizationType.Bullet)
                 })
        {
            var rows = Run(80.0, 0.0, loan);

            PrincipalOut(rows).Should().BeApproximately(1_000_000, 1e-6);
            rows.Last().Balance.Should().Be(0.0);
            rows.Count.Should().BeLessThanOrEqualTo(120);
        }
    }

    [Fact]
    public void ManyLoans_LeaveNothingUnpaid()
    {
        // 94 loans each stopped below $1 left the class up to $94 it was never paid.
        var rows = Run(60.0, 0.0, Enumerable.Range(0, 94).Select(i => Loan(1_000_000 + i * 12_345)).ToArray());

        PrincipalOut(rows).Should().BeApproximately(rows[0].BeginBalance, 1e-4);
    }

    [Fact]
    public void ALoanOfLessThanADollar_IsPaid()
    {
        PrincipalOut(Run(0.0, 0.0, Loan(0.80))).Should().BeApproximately(0.80, 1e-9);
    }

    [Fact]
    public void AForbornAmount_IsSettledWhenItsLoanEnds()
    {
        var rows = Run(70.0, 0.0, Loan(forbearance: 50_000));

        rows.Sum(p => p.ForbearanceLiquidated).Should().BeApproximately(50_000, 1e-6,
            "the loan used to end with part of its forborne amount outstanding");
    }

    [Fact]
    public void ALoanPrepaidInFullInAMonthWithADefault_EndsThatMonth()
    {
        // $1,051,854.74 at CDR 7: subtracting the default, the schedule and the prepayment leaves a
        // rounding residue, not a balance to run on.
        var rows = Run(100.0, 7.0, Loan(1_051_854.74));

        rows.Should().HaveCount(1);
        rows[0].Balance.Should().Be(0.0);
    }

    [Fact]
    public void ALoanEndsInTheMonthItFallsBelowADollar()
    {
        var rows = Run(70.0, 0.0, Loan());

        rows.Take(rows.Count - 1).Should().OnlyContain(p => p.Balance >= 1.0);
        rows.Count.Should().BeInRange(100, 200, "the loan does not run on to its maturity at 360");
    }

    [Fact]
    public void AnUnprepaidLoan_IsUnchanged()
    {
        var rows = Run(0.0, 0.0, Loan());

        rows.Should().HaveCount(360);
        PrincipalOut(rows).Should().BeApproximately(1_000_000, 1e-6);
    }
}

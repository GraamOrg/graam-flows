using FluentAssertions;
using GraamFlows.AssetCashflowEngine;
using GraamFlows.Assumptions;
using GraamFlows.Domain;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.Functions;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Objects.Util;
using Xunit;

namespace GraamFlows.Tests.Unit.AssetCashflowEngine;

/// <summary>
/// An asset's rate steps (<see cref="IAsset.StepDatesList" /> / <see cref="IAsset.StepRatesList" />):
/// a step dated in month d is paid from the row at d + 1. A step dated at the projection's first
/// month is therefore paid from the second row, exactly as a later step is paid from the row after
/// its month; only a step dated before the projection start is past. All numbers are synthetic.
/// </summary>
public class RateStepTests
{
    private const double FromPct = 9.0;
    private const double ToPct = 3.0;
    private const double Balance = 1_000_000.0;
    private static readonly DateTime FirstProjDate = new(2026, 2, 1);
    private static readonly int Start = DateUtil.CalcAbsT(FirstProjDate);

    /// <summary>A loan paying the interest at its first rate, then its stated P&I at the stepped one.</summary>
    private static Asset Loan(int stepAbsT, int ioRows)
    {
        var level = Balance * (ToPct / 1200.0) / (1 - Math.Pow(1 + ToPct / 1200.0, -(120 - ioRows)));
        var payments = Enumerable.Range(0, 120)
            .Select(i => i < ioRows ? Balance * FromPct / 1200.0 : level)
            .ToArray();
        return new Asset
        {
            AssetName = "CLC",
            AssetId = "CLC",
            InterestRateType = InterestRateType.FRM,
            OriginalDate = FirstProjDate,
            OriginalBalance = Balance,
            CurrentBalance = Balance,
            BalanceAtIssuance = Balance,
            OriginalInterestRate = FromPct,
            CurrentInterestRate = FromPct,
            OriginalAmortizationTerm = 120,
            GroupNum = "1",
            ScheduledPayments = payments,
            StepDatesList = stepAbsT.ToString(),
            StepRatesList = ToPct.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    private static List<PeriodCashflows> Run(IAsset asset)
    {
        IAssetAssumptions Assump(IAsset _) => new AssetAssumptions(
            PrepaymentTypeEnum.CPR, new ConstVector(Start, 0.0),
            DefaultTypeEnum.CDR, new ConstVector(Start, 0.0),
            new ConstVector(Start, 0.0));
        var result = CfCore.GenerateAssetCashflows(new List<IAsset> { asset }, FirstProjDate, null, Assump, null!);
        return result.PeriodCashflows.OrderBy(p => p.CashflowDate).ToList();
    }

    /// <summary>The annual rate a row's interest was accrued at.</summary>
    private static double RatePct(PeriodCashflows p) => p.Interest / p.BeginBalance * 1200.0;

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void A_Step_Is_Paid_From_The_Row_After_Its_Month_Including_The_First_Month(int ioRows)
    {
        // ioRows = 1: the step is dated at the projection start, and the second row is the first at
        // the new rate. Before, a step dated at the start was dropped as past, and the loan kept its
        // first rate for good while its payment was set at the stepped one.
        var periods = Run(Loan(Start + ioRows - 1, ioRows));

        for (var t = 0; t < ioRows; t++)
            RatePct(periods[t]).Should().BeApproximately(FromPct, 1e-9, $"row {t} is before the step");
        for (var t = ioRows; t < periods.Count; t++)
            RatePct(periods[t]).Should().BeApproximately(ToPct, 1e-9, $"row {t} is on or after the step");

        periods.Sum(p => p.ScheduledPrincipal).Should().BeApproximately(Balance, 0.05,
            "the loan pays back its balance and no more");
        periods.Should().OnlyContain(p => p.Balance <= p.BeginBalance + 1e-6, "nothing accretes");
    }

    [Fact]
    public void A_Step_Dated_Before_The_Projection_Start_Is_Past()
    {
        // The caller's current rate already carries a past step: it is not applied again.
        var periods = Run(Loan(Start - 1, 0));

        RatePct(periods[0]).Should().BeApproximately(FromPct, 1e-9);
        RatePct(periods[5]).Should().BeApproximately(FromPct, 1e-9);
    }
}

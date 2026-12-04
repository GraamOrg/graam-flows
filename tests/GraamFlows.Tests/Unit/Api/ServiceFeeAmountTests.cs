using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A servicing fee stated in dollars per loan per month (serviceFeeAmount), capped at the interest due,
///     charged on the loans still outstanding (loanCount x the asset's survival factor). It is part of the
///     period's servicing fee, so it comes off net interest exactly as the percent serviceFee does.
/// </summary>
public class ServiceFeeAmountTests
{
    private static readonly DateTime ProjDate = new(2026, 1, 1);

    private static AssetDto Loan(double balance = 500_000, double rate = 6.0, double serviceFee = 0.0,
        double? feeAmount = null, double? loanCount = null) => new()
    {
        AssetName = "L1",
        AssetId = "L1",
        InterestRateType = "FRM",
        OriginalDate = ProjDate,
        OriginalBalance = balance,
        CurrentBalance = balance,
        OriginalInterestRate = rate,
        CurrentInterestRate = rate,
        OriginalAmortizationTerm = 360,
        ServiceFee = serviceFee,
        ServiceFeeAmount = feeAmount,
        LoanCount = loanCount,
        GroupNum = "1",
    };

    private static CalcCollateralResponse Run(AssetDto asset, double cpr = 0, double cdr = 0)
    {
        var request = new CalcCollateralRequest
        {
            Assets = new List<AssetDto> { asset },
            ProjectionDate = ProjDate,
            Assumptions = new AssumptionsDto { Cpr = cpr, Cdr = cdr, Severity = 40 },
        };
        var result = new CalcCollateralController(NullLogger<CalcCollateralController>.Instance).Calculate(request);
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeOfType<CalcCollateralResponse>().Subject;
    }

    private static List<PeriodCashflowDto> Rows(CalcCollateralResponse r) =>
        r.Cashflows.OrderBy(c => c.Period).ToList();

    [Fact]
    public void FortyDollarsPerLoanPerMonth_ComesOffNetInterest()
    {
        var r = Run(Loan(feeAmount: 40));
        var rows = Rows(r);
        rows[0].ServiceFee.Should().BeApproximately(40.0, 1e-9);
        rows[0].NetInterest.Should().BeApproximately(rows[0].Interest - 40.0, 1e-9);
        rows[100].ServiceFee.Should().BeApproximately(40.0, 1e-9, "a loan still outstanding pays the full fee");
        r.ServiceFeeAmountAssetIds.Should().Equal("L1");
    }

    [Fact]
    public void AddsToThePercentFee()
    {
        var pct = Rows(Run(Loan(serviceFee: 0.25)));
        var both = Rows(Run(Loan(serviceFee: 0.25, feeAmount: 40)));
        both[0].ServiceFee.Should().BeApproximately(pct[0].ServiceFee + 40.0, 1e-9);
        both[0].NetInterest.Should().BeApproximately(pct[0].NetInterest - 40.0, 1e-9);
        both.Select(c => c.Balance).Should().Equal(pct.Select(c => c.Balance), "the fee moves no principal");
    }

    [Fact]
    public void RepLine_ChargesEachLoanItRepresents()
    {
        // A rep line of 25 loans: 25 x $40 = $1,000 a month while all are outstanding.
        var rows = Rows(Run(Loan(balance: 12_500_000, feeAmount: 40, loanCount: 25)));
        rows[0].ServiceFee.Should().BeApproximately(1000.0, 1e-9);
    }

    [Fact]
    public void LoansThatPrepayOrDefault_StopPaying()
    {
        // Under 12 CPR and 2 CDR the loans still outstanding are the survival factor: the performing
        // balance over the scheduled balance, the same fraction the percent fee sees.
        var withFee = Rows(Run(Loan(feeAmount: 40, loanCount: 10), cpr: 12, cdr: 2));
        var sched = Rows(Run(Loan()));
        for (var p = 0; p < 60; p++)
        {
            var survival = withFee[p].BeginBalance / sched[p].BeginBalance;
            withFee[p].ServiceFee.Should().BeApproximately(400.0 * survival, 1e-6, $"period {p + 1}");
        }

        withFee[59].ServiceFee.Should().BeLessThan(400.0 * 0.6);
    }

    [Fact]
    public void CappedAtTheInterestDue()
    {
        // A $5,000 loan at 6% pays $25 of interest: the $40 fee takes all of it and no more.
        var rows = Rows(Run(Loan(balance: 5_000, feeAmount: 40)));
        rows[0].ServiceFee.Should().BeApproximately(rows[0].Interest, 1e-9);
        rows[0].NetInterest.Should().BeApproximately(0.0, 1e-9);
        rows.Should().OnlyContain(c => c.NetInterest >= -1e-9);
    }

    [Fact]
    public void Unstated_ChangesNothing()
    {
        var plain = Rows(Run(Loan(serviceFee: 0.25), cpr: 10));
        var zero = Rows(Run(Loan(serviceFee: 0.25, feeAmount: 0, loanCount: 7), cpr: 10));
        zero.Select(c => (c.Interest, c.NetInterest, c.ServiceFee, c.Balance))
            .Should().Equal(plain.Select(c => (c.Interest, c.NetInterest, c.ServiceFee, c.Balance)));
        Run(Loan(serviceFee: 0.25)).ServiceFeeAmountAssetIds.Should().BeEmpty();
    }

    [Fact]
    public void NegativeFee_IsRefusedByName()
    {
        var request = new CalcCollateralRequest
        {
            Assets = new List<AssetDto> { Loan(feeAmount: -40) },
            ProjectionDate = ProjDate,
            Assumptions = new AssumptionsDto(),
        };
        var result = new CalcCollateralController(NullLogger<CalcCollateralController>.Instance).Calculate(request);
        var bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        bad.Value!.ToString().Should().Contain("serviceFeeAmount");
    }
}

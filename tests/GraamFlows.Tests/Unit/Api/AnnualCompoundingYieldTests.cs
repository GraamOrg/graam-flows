using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A yield quoted on Annual compounding. The solver searches from -100%, where an annual
///     compound factor is (1 - 1)^t = 0 and every discount factor is 1/0 = infinity. A period with
///     no cash then valued 0 x infinity = NaN, the whole price was NaN, and the solver could not
///     bracket any price: a bond paid off before its last period ("no yield between -100% and
///     10,000,000% was solved"). Every such refusal on prod was an Annual-compounded class.
///     A period with no cash now adds nothing, as it always did at any yield the solver lands on,
///     so every yield that solved before is unchanged to the last digit.
/// </summary>
public class AnnualCompoundingYieldTests
{
    private sealed record Stream(DateTime Settle, double Balance, List<CashflowEntryDto> Cashflows);

    // A 3,000,000 level-pay bond at 5.72097% (30/360), settling 2026-12-06 and paid off over 52
    // months from 2026-12-25, then zeroCashPeriods more monthly rows with no cash, as a class paid
    // off early reports them.
    private static Stream PaidOffBond(int zeroCashPeriods)
    {
        const double face = 3_000_000;
        const double monthly = 0.0572097 / 12;
        var payment = face * monthly / (1 - Math.Pow(1 + monthly, -52));
        var balance = face;
        var cashflows = new List<CashflowEntryDto>();
        for (var month = 0; month < 52 + zeroCashPeriods; month++)
        {
            var interest = month < 52 ? balance * monthly : 0;
            var principal = month < 52 ? (month == 51 ? balance : payment - interest) : 0;
            balance -= principal;
            cashflows.Add(new CashflowEntryDto
            {
                Date = new DateTime(2026, 12, 25).AddMonths(month),
                Interest = interest,
                Principal = principal,
                Balance = balance
            });
        }

        return new Stream(new DateTime(2026, 12, 6), face, cashflows);
    }

    // The 6% monthly-pay bullet on 1,000,000 that UnsolvedYieldIsRefusedTests prices: cash every period.
    private static Stream Bullet()
    {
        var settle = new DateTime(2026, 10, 29);
        return new Stream(settle, 1_000_000, Enumerable.Range(1, 60).Select(m => new CashflowEntryDto
        {
            Date = settle.AddMonths(m),
            Interest = 1_000_000 * 0.06 / 12,
            Principal = m == 60 ? 1_000_000 : 0,
            Balance = m == 60 ? 0 : 1_000_000
        }).ToList());
    }

    private static PricingResponse Priced(Stream stream, string compounding, string inputType, double inputValue)
    {
        var request = new PricingRequest
        {
            Cashflows = stream.Cashflows,
            Params = new PricingParamsDto
            {
                InputType = inputType,
                InputValue = inputValue,
                SettleDate = stream.Settle,
                Balance = stream.Balance,
                DayCount = "30/360",
                Compounding = compounding
            }
        };
        return new PricingController(NullLogger<PricingController>.Instance).Stats(request)
            .Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should()
            .BeOfType<PricingResponse>().Subject;
    }

    private static double YieldAt(double price, Stream stream, string compounding)
        => Priced(stream, compounding, "price", price).Yield!.Value;

    [Fact]
    public void ABondPaidOffBeforeItsLastPeriodIsSolvedOnAnnualCompounding()
    {
        // Refused before the fix; the yield is the one the same bond has without the empty rows.
        var bond = PaidOffBond(zeroCashPeriods: 8);

        var solved = YieldAt(100, bond, "Annual");

        solved.Should().Be(5.961855933560424);
        Priced(bond, "Annual", "yield", solved).Price.Should().BeApproximately(100, 1e-6);
    }

    [Theory]
    [InlineData("Annual")]
    [InlineData("SemiAnnual")]
    [InlineData("Quarterly")]
    [InlineData("Monthly")]
    public void RowsWithNoCashDoNotMoveTheYield(string compounding)
    {
        YieldAt(100, PaidOffBond(zeroCashPeriods: 8), compounding).Should()
            .Be(YieldAt(100, PaidOffBond(zeroCashPeriods: 0), compounding));
    }

    [Fact]
    public void AtMinusOneHundredPercentAnnualTheCashIsWorthInfinityNotNaN()
    {
        // The bottom of the solver's range: a finite stream of positive cash is worth +infinity
        // there, which brackets every price; NaN brackets none.
        Priced(PaidOffBond(zeroCashPeriods: 8), "Annual", "yield", -100).Price.Should()
            .Be(double.PositiveInfinity);
    }

    [Theory]
    // The answers the solver gave before the fix, to the last digit: Annual with cash every period
    // (it always solved) and SemiAnnual (it never reaches a zero compound factor).
    [InlineData("Annual", 0, 100.0, 5.961855933560424)]
    [InlineData("SemiAnnual", 0, 100.0, 5.87555150866868)]
    [InlineData("SemiAnnual", 8, 100.0, 5.87555150866868)]
    public void APaidOffBondsYieldIsUnchanged(string compounding, int zeroCashPeriods, double price,
        double before)
    {
        YieldAt(price, PaidOffBond(zeroCashPeriods), compounding).Should().Be(before);
    }

    [Theory]
    [InlineData("Annual", 100.0, 6.167851462712477)]
    [InlineData("Annual", 98.5, 6.539176918214738)]
    [InlineData("SemiAnnual", 100.0, 6.075570092361531)]
    [InlineData("SemiAnnual", 98.5, 6.435633472122131)]
    public void ABulletsYieldIsUnchanged(string compounding, double price, double before)
    {
        YieldAt(price, Bullet(), compounding).Should().Be(before);
    }
}

using FluentAssertions;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Tests.Fixtures;
using GraamFlows.Tests.Helpers;
using GraamFlows.Util;
using Xunit;

namespace GraamFlows.Tests.Unit.Waterfall;

/// <summary>
/// A clean-up call stated on the notes (<c>callBasis: Notes</c>): "on any payment date on which the
/// aggregate principal amount of the notes, after giving effect to payments on that date, is 10% or
/// less of the initial principal amount of the notes".
///
/// The fixture's pool is 100M and its notes 80M (A 60M, B 20M): the other 20M is
/// overcollateralization. The pool returns 5M of principal every month and all of it pays the notes
/// sequentially, so after the k-th Payment Date the notes are 80M - 5M·k and the pool 100M - 5M·k.
/// 10% of the notes (8M) is reached on the 15th Payment Date (5M left). The pool reaches 10% of the
/// pool four Payment Dates later, after the notes are already paid off.
/// </summary>
public class NotesCleanUpCallTests
{
    private static readonly DateTime FirstPayDate = TestConstants.DefaultFirstPayDate;
    private const double Monthly = 5_000_000;

    private static CollateralCashflows Pool()
    {
        var builder = new TestCollateralBuilder().WithGroupNum("1");
        var balance = 100_000_000.0;
        for (var i = 0; i < 20; i++)
        {
            builder.WithPeriod(date: FirstPayDate.AddMonths(i), beginBalance: balance,
                scheduledPrincipal: Monthly, unscheduledPrincipal: 0, interest: 600_000,
                defaultedPrincipal: 0, recoveryPrincipal: 0);
            balance -= Monthly;
        }

        return builder.Build();
    }

    private static TestDealBuilder Deal(double pct, string? callBasis, bool mandatory = true,
        bool certificate = false)
    {
        var builder = new TestDealBuilder()
            .WithTranche("A", 60_000_000, 5.0, subOrder: 0)
            .WithTranche("B", 20_000_000, 6.0, subOrder: 1);
        if (certificate)
            builder.WithCertificateTranche(originalBalance: 20_000_000);
        return builder.WithSequentialWaterfall("A", "B")
            .WithCleanUpTermination(pct, callBasis: callBasis, mandatory: mandatory);
    }

    private static Dictionary<DateTime, TrancheCashflow> Rows(TestDealBuilder deal, string tranche)
    {
        var (_, cf) = deal.BuildAndRun(Pool());
        return cf.TrancheCashflows.Single(t => t.Key.TrancheName == tranche).Value.Cashflows;
    }

    /// <summary>The Payment Date that retired the class: the last one paying it principal.</summary>
    private static DateTime PaidOff(Dictionary<DateTime, TrancheCashflow> rows) =>
        rows.Where(r => r.Value.ScheduledPrincipal + r.Value.UnscheduledPrincipal > 0.005)
            .Max(r => r.Key);

    private static DateTime PaymentDate(int k) => FirstPayDate.AddMonths(k - 1);

    [Fact]
    public void TheCallEndsTheDealOnThePaymentDateWhosePrincipalBringsTheNotesToTheThreshold()
    {
        var b = Rows(Deal(10, "Notes"), "B");

        PaidOff(b).Should().Be(PaymentDate(15),
            "after the 15th Payment Date the notes are 5M, at most 10% of 80M; after the 14th they were 10M");
        var called = b[PaymentDate(15)];
        (called.ScheduledPrincipal + called.UnscheduledPrincipal).Should().BeApproximately(10_000_000, 1,
            "B is paid the Payment Date's 5M of principal and then the 5M the call redeems");
        called.Balance.Should().BeApproximately(0, 0.01);
    }

    [Fact]
    public void ACallOnTheCollateralReadsThePoolAndTheNotesRunToTheirLastPayment()
    {
        // The pool is still 30M (30%) when the notes are paid off: a 10% call on the pool never
        // comes, and B is paid to its last 5M on the 16th Payment Date.
        PaidOff(Rows(Deal(10, null), "B")).Should().Be(PaymentDate(16));
        PaidOff(Rows(Deal(10, "Collateral"), "B")).Should().Be(PaymentDate(16));
    }

    [Fact]
    public void TheNotesAtTheThresholdReachIt()
    {
        // 12.5% of 80M is 10M, the notes exactly, after the 14th Payment Date: "10% or less".
        PaidOff(Rows(Deal(12.5, "Notes"), "B")).Should().Be(PaymentDate(14));
    }

    [Fact]
    public void TheCertificateIsNotANote()
    {
        // A 20M certificate beside the notes: the threshold is still 10% of the 80M of notes. Read
        // with the certificate, 10% of 100M would call the deal on the 14th Payment Date.
        PaidOff(Rows(Deal(10, "Notes", certificate: true), "B")).Should().Be(PaymentDate(15));
    }

    [Fact]
    public void AnOptionalCallIsExercisedOnlyWhenTheRunAsksForIt()
    {
        // Not mandatory and no trigger forecast: a to-maturity run, the notes run to their end.
        PaidOff(Rows(Deal(10, "Notes", mandatory: false), "B")).Should().Be(PaymentDate(16));
    }

    [Fact]
    public void AnUnknownBasisIsRefused()
    {
        var act = () => Deal(10, "Bonds").BuildAndRun(Pool());
        act.Should().Throw<Exception>().Which.ToString().Should().Contain("callBasis 'Bonds'");
    }

    [Fact]
    public void ANotesCallOnEveryGroupIsRefused()
    {
        var builder = new TestDealBuilder()
            .WithTranche("A", 60_000_000, 5.0, subOrder: 0)
            .WithTranche("B", 20_000_000, 6.0, subOrder: 1)
            .WithSequentialWaterfall("A", "B")
            .WithCleanUpTermination(10, callBasis: "Notes", group: "0");
        var act = () => builder.BuildAndRun(Pool());
        act.Should().Throw<Exception>().Which.ToString().Should().Contain("is not modelled");
    }
}

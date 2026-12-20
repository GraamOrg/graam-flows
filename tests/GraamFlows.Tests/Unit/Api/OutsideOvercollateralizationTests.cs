using System.Text.Json;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A note paid outside the overcollateralization (<see cref="TrancheDto.OutsideOvercollateralization" />),
///     as Exeter's Class N is. Its servicer report measures the overcollateralization on the "Note Balance
///     (excluding Class N)" and pays, after the notes' interest, the Principal Payment Amount, then Class N's
///     interest, then its principal, then the certificateholders. The deal here is synthetic and shaped the
///     same way: sequential A and B notes under an OC target that starts below where the target sits, so
///     the excess turbo-pays them for a while, a Class N outside the OC, and a certificate.
/// </summary>
public class OutsideOvercollateralizationTests
{
    private static readonly DateTime FirstPay = new(2026, 4, 15);
    private const double Pool = 100_000_000, Wac = 18.0;
    private const double A = 80_000_000, B = 12_000_000, N = 3_000_000;

    private static TrancheDto Note(string name, double balance, double coupon, int order, bool outside = false) => new()
    {
        TrancheName = name, ClassReference = name, OriginalBalance = balance, TrancheType = "Offered",
        CashflowType = "PI", CouponType = "Fixed", FixedCoupon = coupon, SubordinationOrder = order,
        FirstPayDate = FirstPay, PayDay = 15, DayCount = "30/360",
        OutsideOvercollateralization = outside ? true : null
    };

    private static PayableStructureDto Seq(params string[] t) => new() { Type = "SEQ", Tranches = t.ToList() };

    private static List<PeriodCashflowDto> Collateral()
    {
        var rows = new List<PeriodCashflowDto>();
        var balance = Pool;
        for (var i = 0; i < 60 && balance > 0.01; i++)
        {
            var interest = balance * Wac / 1200;
            var sched = i == 59 ? balance : balance * 0.012;
            var unsched = i == 59 ? 0.0 : (balance - sched) * 0.015;
            rows.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = FirstPay.AddMonths(i), GroupNum = "1",
                BeginBalance = balance, Balance = balance - sched - unsched,
                ScheduledPrincipal = sched, UnscheduledPrincipal = unsched,
                Interest = interest, NetInterest = interest, Wac = Wac, NetWac = Wac
            });
            balance -= sched + unsched;
        }

        return rows;
    }

    private static WaterfallRequest Request(bool withN = true, Action<DealDto>? edit = null)
    {
        var tranches = new List<TrancheDto> { Note("A", A, 4.5, 0), Note("B", B, 5.5, 1) };
        if (withN)
            tranches.Add(Note("N", N, 6.89, 2, outside: true));
        tranches.Add(new TrancheDto
        {
            TrancheName = "CERTIFICATE", ClassReference = "CERTIFICATE", OriginalBalance = Pool - A - B,
            TrancheType = "Certificate", CashflowType = "PI", CouponType = "None", SubordinationOrder = 3,
            FirstPayDate = FirstPay, PayDay = 15
        });
        var deal = new DealDto
        {
            DealName = "SYNTH_N", WaterfallType = "ComposableStructure", Tranches = tranches,
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = new List<string>
                {
                    "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY",
                    "WRITEDOWN", "EXCESS_TURBO", "EXCESS_RELEASE"
                },
                Steps = new List<WaterfallStepDto>
                {
                    new() { Type = "INTEREST", Structure = Seq("A", "B") },
                    new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq("A", "B", "CERTIFICATE") },
                    new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq("A", "B", "CERTIFICATE") },
                    new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq("A", "B", "CERTIFICATE") },
                    new() { Type = "WRITEDOWN", Structure = Seq("CERTIFICATE", "B", "A") },
                    new()
                    {
                        Type = "EXCESS_TURBO", Structure = Seq("A", "B"),
                        OcTarget = new OcTargetDto
                            { TargetPct = 0.117, FloorAmt = 0.015 * Pool, FormulaType = "max", CutoffBalance = Pool }
                    },
                    new() { Type = "EXCESS_RELEASE", Structure = new PayableStructureDto { Type = "SINGLE", Tranche = "CERTIFICATE" } }
                }
            }
        };
        edit?.Invoke(deal);
        return new WaterfallRequest
        {
            ProjectionDate = FirstPay.AddMonths(-1), SettleDate = FirstPay.AddMonths(-1),
            CollateralCashflows = Collateral(), Deal = deal, ReportCashLedger = true
        };
    }

    private static ActionResult<WaterfallResponse> Run(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);

    private static WaterfallResponse Ok(WaterfallRequest request)
    {
        var result = Run(request).Result;
        if (result is BadRequestObjectResult bad)
            throw new Xunit.Sdk.XunitException(JsonSerializer.Serialize(bad.Value));
        return result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WaterfallResponse>().Subject;
    }

    private static string Refusal(WaterfallRequest request)
    {
        var result = Run(request).Result;
        var bad = result.Should().BeOfType<BadRequestObjectResult>("the request should be refused").Subject;
        return JsonSerializer.Serialize(bad.Value);
    }

    private static double Principal(TrancheCashflowDto cf) => cf.ScheduledPrincipal + cf.UnscheduledPrincipal;

    [Fact]
    public void TheNotesTheOcIsMeasuredOnPayAsIfTheOutsideNoteWereNotThere()
    {
        var with = Ok(Request());
        var without = Ok(Request(withN: false));

        foreach (var cls in new[] { "A", "B" })
            JsonSerializer.Serialize(with.TrancheCashflows[cls].Select(cf => new { cf.CashflowDate, cf.Balance, cf.ScheduledPrincipal, cf.UnscheduledPrincipal }))
                .Should().Be(JsonSerializer.Serialize(without.TrancheCashflows[cls].Select(cf => new { cf.CashflowDate, cf.Balance, cf.ScheduledPrincipal, cf.UnscheduledPrincipal })),
                    $"{cls}'s principal does not depend on a note outside the OC");
        // The certificate stands at the pool less the notes the OC is measured on either way; what
        // it is PAID differs, by what N takes ahead of it.
        with.TrancheCashflows["CERTIFICATE"].Select(cf => cf.Balance)
            .Should().Equal(without.TrancheCashflows["CERTIFICATE"].Select(cf => cf.Balance));
        foreach (var cls in new[] { "A", "B" })
        {
            with.TrancheCashflows[cls].Select(cf => cf.Interest)
                .Should().Equal(without.TrancheCashflows[cls].Select(cf => cf.Interest));
            with.TrancheCashflows[cls].Select(cf => (cf.CreditSupport, cf.BeginCreditSupport))
                .Should().Equal(without.TrancheCashflows[cls].Select(cf => (cf.CreditSupport, cf.BeginCreditSupport)),
                    "a note paid from what the target leaves is no class's subordination");
        }
    }

    [Fact]
    public void TheOutsideNoteIsPaidFromWhatTheTargetLeavesAndTheCertificateGetsTheRest()
    {
        var with = Ok(Request());
        var without = Ok(Request(withN: false));
        var n = with.TrancheCashflows["N"];

        n.Sum(Principal).Should().BeApproximately(N, 0.01, "N is paid in full");
        var nPaid = n.Sum(cf => cf.Interest + Principal(cf));
        var certWith = with.TrancheCashflows["CERTIFICATE"].Sum(cf => cf.Interest + Principal(cf));
        var certWithout = without.TrancheCashflows["CERTIFICATE"].Sum(cf => cf.Interest + Principal(cf));
        (certWithout - certWith).Should().BeApproximately(nPaid, 0.05,
            "every dollar N is paid comes out of what the certificate would otherwise have had");

        with.CashLedger!.LeftInterest.Should().BeApproximately(0, 0.01);
        with.CashLedger.LeftPrincipal.Should().BeApproximately(0, 0.01);
        with.CashLedger.Steps.Should().OnlyContain(s => Math.Abs(s.TakenNotPaid) < 0.01 && Math.Abs(s.PaidNotTaken) < 0.01);
    }

    [Fact]
    public void WhileTheTurboTakesAllTheExcessTheOutsideNoteAccruesItsInterestAndIsPaidItBeforeItsPrincipal()
    {
        var with = Ok(Request());
        var n = with.TrancheCashflows["N"];
        var a = with.TrancheCashflows["A"];
        var b = with.TrancheCashflows["B"];

        // The first period: the OC opens at 8% against an 11.7% target, so the excess interest all
        // turbo-pays A and N gets nothing; its coupon is carried as a shortfall.
        n[0].Interest.Should().Be(0);
        n[0].AccumInterestShortfall.Should().BeApproximately(N * 6.89 / 1200, 0.01);

        // Its first principal comes once the target is met, and by then its shortfall is repaid.
        var first = n.FindIndex(cf => Principal(cf) > 0.005);
        first.Should().BeGreaterThan(0);
        n[first].AccumInterestShortfall.Should().BeApproximately(0, 0.01);
        n[first].Interest.Should().BeGreaterThan(N * 6.89 / 1200, "it is paid the shortfall it carried");
        n.Take(first).Should().OnlyContain(cf => Principal(cf) <= 0.005);

        // Once the OC is at target the notes it is measured on stand at the pool less the target.
        var row = with.TrancheCashflows["CERTIFICATE"][first];
        var pool = Collateral()[first].Balance;
        (pool - a[first].Balance - b[first].Balance).Should().BeApproximately(Math.Max(0.117 * pool, 0.015 * Pool), 1.0);
        row.Balance.Should().BeApproximately(pool - a[first].Balance - b[first].Balance, 0.01,
            "the certificate is the pool less the notes the OC is measured on");
    }

    [Fact]
    public void AnOutsideNoteWithNoExcessTurboToPayItIsRefused()
    {
        var request = Request(edit: d =>
        {
            d.UnifiedWaterfall!.ExecutionOrder!.Remove("EXCESS_TURBO");
            d.UnifiedWaterfall.Steps!.RemoveAll(s => s.Type == "EXCESS_TURBO");
        });
        Refusal(request).Should().Contain("paid outside the overcollateralization").And.Contain("EXCESS_TURBO");
    }

    [Fact]
    public void AnOutsideNoteAStepThatPaysTheNotesNamesIsRefused()
    {
        var request = Request(edit: d => d.UnifiedWaterfall!.Steps![0].Structure = Seq("A", "B", "N"));
        Refusal(request).Should().Contain("would be paid twice");
    }
}

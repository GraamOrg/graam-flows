using System.Text.Json;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     Exchange and component classes over accreting pass-through classes (E-H3): each the sum of its components
///     every period. Synthetic groups, each $1,000-scale collateral accruing its own rate and paying a cash amount
///     that runs short of the classes' interest in some months and over it in others, so the principal-bearing
///     classes accrete and the IOs' Deferred Interest Amounts grow and are paid back.
/// </summary>
public class AccretingAggregateTests
{
    private static readonly DateTime FirstPayDate = new(2030, 2, 20);

    /// <summary>Months of cash as a share of what the collateral holds: short months, then paydown.</summary>
    private static readonly double[] CashPct = { 0.1, 0.2, 0.1, 5, 8, 0.3, 12, 6, 0.2, 9, 15, 4, 20, 25, 30, 40, 50, 100 };

    private sealed record GroupSpec(string Num, double Collateral, double Wacr, (string Name, double Face, double Coupon)[] Pb,
        string Io, double Dia);

    private static readonly GroupSpec[] Groups =
    {
        new("1", 1000, 7.2, new[] { ("A1", 900.0, 6.0) }, "I1", 100),
        new("2", 500, 6.6, new[] { ("A2", 450.0, 5.5) }, "I2", 50),
        new("3", 800, 7.8, new[] { ("A3", 700.0, 4.5) }, "I3", 100),
    };

    private static List<PeriodCashflowDto> Collateral(GroupSpec g)
    {
        var rows = new List<PeriodCashflowDto>();
        var balance = g.Collateral;
        for (var m = 0; m < CashPct.Length; m++)
        {
            var accrued = balance * g.Wacr / 1200;
            var paid = Math.Min(balance + accrued, balance * CashPct[m] / 100);
            rows.Add(new PeriodCashflowDto
            {
                Period = m + 1, CashflowDate = FirstPayDate.AddMonths(m), GroupNum = g.Num,
                BeginBalance = balance, AccruedInterest = accrued, UnscheduledPrincipal = paid,
                Balance = balance + accrued - paid,
            });
            balance += accrued - paid;
        }

        return rows;
    }

    private static TrancheDto Class(string name, double face, string couponType, double coupon = 0,
        string trancheType = "Offered") => new()
    {
        TrancheName = name, OriginalBalance = face, CouponType = couponType, FixedCoupon = coupon,
        TrancheType = trancheType, SubordinationOrder = 0, FirstPayDate = FirstPayDate,
        FirstSettleDate = FirstPayDate.AddMonths(-1), PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360",
    };

    private static List<WaterfallStepDto> Step(GroupSpec g) => new()
    {
        new()
        {
            Type = "ACCRETING_PASS_THROUGH", PrincipalClasses = g.Pb.Select(p => p.Name).ToList(), IoClass = g.Io,
            IoDeferredInterestAtClosing = g.Dia,
        },
    };

    /// <summary>The three groups and the exchange classes named (components at their whole face unless given).</summary>
    private static WaterfallRequest Request(params (string Name, string CouponType, (string Of, double? Amount)[] Shares)[] exchanges)
    {
        var tranches = Groups.SelectMany(g => g.Pb.Select(p => Class(p.Name, p.Face, "Fixed", p.Coupon))
            .Append(Class(g.Io, g.Collateral, "None"))).ToList();
        var face = tranches.ToDictionary(t => t.TrancheName, t => t.OriginalBalance);
        var shares = new List<ExchangeShareDto>();
        foreach (var (name, couponType, parts) in exchanges)
        {
            var amounts = parts.Select(p => (p.Of, Amount: p.Amount ?? face[p.Of])).ToList();
            tranches.Add(Class(name, amounts.Sum(a => a.Amount), couponType, trancheType: "Exchanged"));
            shares.Add(new ExchangeShareDto
            {
                ExchangeTranche = name,
                Shares = amounts.Select(a => new ExShareDto { TrancheName = a.Of, ShareAmount = a.Amount }).ToList(),
            });
            face[name] = amounts.Sum(a => a.Amount);
        }

        return new WaterfallRequest
        {
            ProjectionDate = FirstPayDate,
            CollateralCashflows = Groups.SelectMany(Collateral).OrderBy(r => r.CashflowDate).ToList(),
            Deal = new DealDto
            {
                DealName = "ACCRETING_AGGREGATE_TEST",
                WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed",
                Tranches = tranches,
                ExchangeShares = shares,
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    Steps = Step(Groups[0]),
                    Groups = Groups.Skip(1).Select(g => new GroupWaterfallDto { GroupNum = g.Num, Steps = Step(g) }).ToList(),
                },
            },
        };
    }

    private static (string, double?) Whole(string name) => (name, null);

    private static ActionResult<WaterfallResponse> Run(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);

    private static WaterfallResponse Ok(WaterfallRequest request)
    {
        var result = Run(request).Result;
        var ok = result.Should().BeOfType<OkObjectResult>(JsonSerializer.Serialize((result as ObjectResult)?.Value)).Subject;
        return ok.Value.Should().BeOfType<WaterfallResponse>().Subject;
    }

    private static string Refusal(WaterfallRequest request) =>
        JsonSerializer.Serialize(Run(request).Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value);

    private static TrancheCashflowDto On(List<TrancheCashflowDto> cfs, DateTime date) => cfs.Single(c => c.CashflowDate == date);

    [Fact]
    public void A_sum_of_principal_bearing_classes_of_two_groups_is_their_balance_principal_accretion_and_interest()
    {
        var r = Ok(Request(("AB", "None", new[] { Whole("A1"), Whole("A2") })));
        var (ab, a1, a2) = (r.TrancheCashflows["AB"], r.TrancheCashflows["A1"], r.TrancheCashflows["A2"]);

        a1.Sum(c => c.CapitalizedInterest).Should().BeGreaterThan(0, "the short months accrete");
        foreach (var date in a1.Select(c => c.CashflowDate))
        {
            var (x, y, z) = (On(ab, date), On(a1, date), On(a2, date));
            x.Balance.Should().BeApproximately(y.Balance + z.Balance, 1e-9, $"{date:d}");
            x.UnscheduledPrincipal.Should().BeApproximately(y.UnscheduledPrincipal + z.UnscheduledPrincipal, 1e-9);
            x.CapitalizedInterest.Should().BeApproximately(y.CapitalizedInterest + z.CapitalizedInterest, 1e-9);
            x.Interest.Should().BeApproximately(y.Interest + z.Interest, 1e-9);
        }

        // Its WAL is its components' balance-weighted: their principal, summed, at the same dates.
        double Wal(string name) => r.Summary.TranchesSummary[name].Wal!.Value;
        double Paid(List<TrancheCashflowDto> cfs) => cfs.Sum(c => c.ScheduledPrincipal + c.UnscheduledPrincipal);
        (Wal("AB") * Paid(ab)).Should().BeApproximately(Wal("A1") * Paid(a1) + Wal("A2") * Paid(a2), 1e-6);
    }

    [Fact]
    public void A_sum_of_interest_only_classes_is_their_notional_deferred_interest_and_interest()
    {
        var r = Ok(Request(("IX", "None", new[] { Whole("I1"), Whole("I2") })));
        var (ix, i1, i2) = (r.TrancheCashflows["IX"], r.TrancheCashflows["I1"], r.TrancheCashflows["I2"]);

        i1.Max(c => c.AccumInterestShortfall).Should().BeGreaterThan(100, "the DIA grows in the short months");
        i1.Sum(c => c.InterestShortfallPayback).Should().BeGreaterThan(0, "and is paid back");
        i1.Max(c => c.Balance).Should().BeGreaterThan(1000, "the notional grows with the collateral");
        foreach (var date in i1.Select(c => c.CashflowDate))
        {
            var (x, y, z) = (On(ix, date), On(i1, date), On(i2, date));
            x.Balance.Should().BeApproximately(y.Balance + z.Balance, 1e-9, $"{date:d}");
            x.AccumInterestShortfall.Should().BeApproximately(y.AccumInterestShortfall + z.AccumInterestShortfall, 1e-9);
            x.Interest.Should().BeApproximately(y.Interest + z.Interest, 1e-9);
            x.InterestShortfallPayback.Should().BeApproximately(y.InterestShortfallPayback + z.InterestShortfallPayback, 1e-9);
            x.InterestShortfall.Should().BeApproximately(y.InterestShortfall + z.InterestShortfall, 1e-9);
        }
    }

    [Fact]
    public void A_component_class_of_three_subgroups_accreting_at_different_rates_is_their_sum()
    {
        var r = Ok(Request(("AF", "None", new[] { Whole("A1"), Whole("A2"), Whole("A3") })));
        var parts = new[] { "A1", "A2", "A3" }.Select(n => r.TrancheCashflows[n]).ToList();
        parts.Select(p => Math.Round(p.Sum(c => c.CapitalizedInterest) / p[0].BeginBalance, 6)).Distinct().Count()
            .Should().Be(3, "each subgroup accretes at its own rate");
        foreach (var date in parts[0].Select(c => c.CashflowDate))
            On(r.TrancheCashflows["AF"], date).Balance.Should().BeApproximately(parts.Sum(p => On(p, date).Balance), 1e-9);
    }

    [Fact]
    public void An_aggregate_of_aggregates_is_their_sum_and_the_components_are_paid_as_without_them()
    {
        var plain = Ok(Request()).TrancheCashflows;
        var r = Ok(Request(("IX", "None", new[] { Whole("I1"), Whole("I2") }),
            ("IY", "None", new[] { Whole("IX"), Whole("I3") })));
        foreach (var date in plain["I1"].Select(c => c.CashflowDate))
            On(r.TrancheCashflows["IY"], date).Balance.Should().BeApproximately(
                new[] { "I1", "I2", "I3" }.Sum(n => On(r.TrancheCashflows[n], date).Balance), 1e-9);
        foreach (var name in new[] { "A1", "I1", "A2", "I2", "A3", "I3" })
            r.TrancheCashflows[name].Select(c => (c.Balance, c.Interest))
                .Should().Equal(plain[name].Select(c => (c.Balance, c.Interest)), $"{name} is held, not exchanged");
    }

    [Fact]
    public void A_share_of_a_principal_bearing_class_is_that_share_of_its_balance_principal_accretion_and_interest()
    {
        var r = Ok(Request(("AH", "None", new (string, double?)[] { ("A1", 450), Whole("A2") })));
        var (ah, a1, a2) = (r.TrancheCashflows["AH"], r.TrancheCashflows["A1"], r.TrancheCashflows["A2"]);
        foreach (var date in a1.Select(c => c.CashflowDate))
        {
            var (x, y, z) = (On(ah, date), On(a1, date), On(a2, date));
            x.Balance.Should().BeApproximately(0.5 * y.Balance + z.Balance, 1e-9, $"{date:d}");
            x.UnscheduledPrincipal.Should().BeApproximately(0.5 * y.UnscheduledPrincipal + z.UnscheduledPrincipal, 1e-9);
            x.CapitalizedInterest.Should().BeApproximately(0.5 * y.CapitalizedInterest + z.CapitalizedInterest, 1e-9);
            x.Interest.Should().BeApproximately(0.5 * y.Interest + z.Interest, 1e-9);
        }
    }

    [Fact]
    public void Two_shares_of_an_interest_only_class_that_make_the_whole_are_paid_all_of_it_and_it_is_held()
    {
        var plain = Ok(Request()).TrancheCashflows;
        var i1Face = Request().Deal.Tranches.Single(t => t.TrancheName == "I1").OriginalBalance;
        var r = Ok(Request(("IP", "None", new (string, double?)[] { ("I1", 0.3 * i1Face) }),
            ("IQ", "None", new (string, double?)[] { ("I1", 0.7 * i1Face) })));
        var (ip, iq, i1) = (r.TrancheCashflows["IP"], r.TrancheCashflows["IQ"], r.TrancheCashflows["I1"]);

        i1.Max(c => c.AccumInterestShortfall).Should().BeGreaterThan(100, "the DIA grows in the short months");
        foreach (var date in i1.Select(c => c.CashflowDate))
        {
            var (x, y, z) = (On(ip, date), On(iq, date), On(i1, date));
            x.AccumInterestShortfall.Should().BeApproximately(0.3 * z.AccumInterestShortfall, 1e-9, $"{date:d}");
            (x.Balance + y.Balance).Should().BeApproximately(z.Balance, 1e-9);
            (x.Interest + y.Interest).Should().BeApproximately(z.Interest, 1e-9);
            (x.InterestShortfallPayback + y.InterestShortfallPayback).Should().BeApproximately(z.InterestShortfallPayback, 1e-9);
        }

        i1.Select(c => (c.Balance, c.Interest)).Should().Equal(plain["I1"].Select(c => (c.Balance, c.Interest)));
    }

    [Fact]
    public void More_than_the_whole_of_an_accreting_class_is_refused_by_name()
    {
        Refusal(Request(("AH", "None", new (string, double?)[] { ("A1", 1350), Whole("A2") })))
            .Should().Contain("Class AH takes 150% of A1");
    }

    [Fact]
    public void A_sum_of_a_principal_bearing_class_and_its_groups_interest_only_class_is_their_balance_and_deferred_interest()
    {
        // The whole of Group 1: its balance is the collateral's, A1's 900 and I1's 100 of Deferred Interest.
        var request = Request(("MA", "None", new[] { Whole("A1"), Whole("I1") }));
        request.Deal.Tranches.Single(t => t.TrancheName == "MA").OriginalBalance = 1000;
        var r = Ok(request);
        var plain = Ok(Request()).TrancheCashflows;
        var (ma, a1, i1) = (r.TrancheCashflows["MA"], r.TrancheCashflows["A1"], r.TrancheCashflows["I1"]);

        var pool = Collateral(Groups[0]);
        pool.Sum(p => p.UnscheduledPrincipal).Should().BeGreaterThan(0);
        foreach (var p in pool)
        {
            var (x, y, z) = (On(ma, p.CashflowDate), On(a1, p.CashflowDate), On(i1, p.CashflowDate));
            x.Balance.Should().BeApproximately(y.Balance + z.AccumInterestShortfall, 1e-9, $"{p.CashflowDate:d}");
            x.Balance.Should().BeApproximately(p.Balance, 1e-9, "the two are all of the group's collateral");
            (x.Interest + x.UnscheduledPrincipal).Should().BeApproximately(p.UnscheduledPrincipal, 1e-9, "and all its cash");
            (x.Interest + x.CapitalizedInterest).Should().BeApproximately(p.AccruedInterest!.Value, 1e-9,
                "its Interest Accrual Amount is the collateral's");
        }

        foreach (var name in new[] { "A1", "I1" })
            r.TrancheCashflows[name].Select(c => (c.Balance, c.Interest))
                .Should().Equal(plain[name].Select(c => (c.Balance, c.Interest)), $"{name} is held, not exchanged");
    }

    [Fact]
    public void Such_a_sum_whose_original_balance_is_not_theirs_is_refused()
    {
        // 1,900.00: the notional counted as principal.
        Refusal(Request(("MA", "None", new[] { Whole("A1"), Whole("I1") })))
            .Should().Contain("Class MA opens").And.Contain("not the 1,000.00 its components hold");
    }

    private static readonly string[] OrdinaryOrder =
        { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "ACCRUAL", "WRITEDOWN" };

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    /// <summary>The three groups and a fourth of ordinary pools: B, then the accrual class ZB, whose accretion
    /// pays B first. <paramref name="name" /> is exchanged for whole <paramref name="of" />.</summary>
    private static WaterfallRequest WithAnOrdinaryGroup(string name, params string[] of)
    {
        var request = Request();
        var deal = request.Deal;
        TrancheDto Ordinary(string n, double face, double coupon, string cashflowType = "PI")
        {
            var t = Class(n, face, "Fixed", coupon);
            t.CashflowType = cashflowType;
            return t;
        }

        deal.Tranches.AddRange(new[] { Ordinary("B", 300, 6), Ordinary("ZB", 200, 6), Ordinary("IB", 500, 0.6, "IO") });
        deal.UnifiedWaterfall!.ExecutionOrder = OrdinaryOrder.ToList();
        deal.UnifiedWaterfall.Groups!.Add(new GroupWaterfallDto
        {
            GroupNum = "4",
            Steps = new List<WaterfallStepDto>
            {
                new() { Type = "INTEREST", Structure = Seq("B", "ZB", "IB") },
                new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq("B", "ZB") },
                new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq("B", "ZB") },
                new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq("B", "ZB") },
                new() { Type = "ACCRUAL", Tranche = "ZB", Structure = Seq("B", "ZB") },
                new() { Type = "WRITEDOWN", Structure = Seq("ZB", "B") },
            },
        });
        var balance = 500.0;
        for (var m = 0; m < CashPct.Length; m++)
        {
            var paid = m == CashPct.Length - 1 ? balance : balance * 0.08;
            request.CollateralCashflows.Add(new PeriodCashflowDto
            {
                Period = m + 1, CashflowDate = FirstPayDate.AddMonths(m), GroupNum = "4", BeginBalance = balance,
                Balance = balance - paid, UnscheduledPrincipal = paid, Interest = balance * 6.6 / 1200,
                NetInterest = balance * 6.6 / 1200, Wac = 6.6,
            });
            balance -= paid;
        }

        var face = deal.Tranches.ToDictionary(t => t.TrancheName, t => t.OriginalBalance);
        deal.Tranches.Add(Class(name, of.Sum(n => face[n]), "None", trancheType: "Exchanged"));
        deal.ExchangeShares!.Add(new ExchangeShareDto
        {
            ExchangeTranche = name,
            Shares = of.Select(n => new ExShareDto { TrancheName = n, ShareAmount = face[n] }).ToList(),
        });
        return request;
    }

    [Fact]
    public void A_sum_of_an_accreting_class_and_an_ordinary_accrual_class_is_their_balance_cash_and_accretion()
    {
        // graam-flows#279: Ginnie Mae 2018-154's Class WZ, of XZ (another trust's accrual class) and ZW (its own pools').
        var r = Ok(WithAnOrdinaryGroup("CZ", "A1", "ZB"));
        var (cz, a1, zb) = (r.TrancheCashflows["CZ"], r.TrancheCashflows["A1"], r.TrancheCashflows["ZB"]);

        a1.Sum(c => c.CapitalizedInterest).Should().BeGreaterThan(0, "the short months accrete");
        zb.Should().Contain(c => c.ScheduledPrincipal < -0.5, "ZB accretes once B is retired or B's room is short");
        foreach (var date in a1.Select(c => c.CashflowDate))
        {
            var (x, y, z) = (On(cz, date), On(a1, date), On(zb, date));
            x.BeginBalance.Should().BeApproximately(y.BeginBalance + z.BeginBalance, 1e-9, $"{date:d}");
            x.Balance.Should().BeApproximately(y.Balance + z.Balance, 1e-9, $"{date:d}");
            x.Interest.Should().BeApproximately(y.Interest + z.Interest, 1e-9);
            x.CapitalizedInterest.Should().BeApproximately(y.CapitalizedInterest, 1e-9);
            (x.ScheduledPrincipal + x.UnscheduledPrincipal).Should().BeApproximately(
                y.ScheduledPrincipal + y.UnscheduledPrincipal + z.ScheduledPrincipal + z.UnscheduledPrincipal, 1e-9);
        }

        var plain = Ok(WithAnOrdinaryGroup("BZ", "B", "ZB")).TrancheCashflows;
        foreach (var name in new[] { "A1", "ZB", "B" })
            r.TrancheCashflows[name].Select(c => (c.Balance, c.Interest))
                .Should().Equal(plain[name].Select(c => (c.Balance, c.Interest)), $"{name} is held, not exchanged");
    }

    [Theory]
    [InlineData("I1", "ZB")]
    [InlineData("A1", "IB")]
    public void A_sum_with_an_interest_only_class_beside_an_ordinary_one_is_refused(string first, string second) =>
        Refusal(WithAnOrdinaryGroup("CZ", first, second)).Should().Contain("only of principal-bearing classes");
}

using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A notional on a dollar band of one group's or subgroup's collateral, or of classes (<c>notionalSlice</c>): a Ginnie Mae
///     REMIC's "the first $43,135,741 of the Subgroup 5A Trust Assets", "the last $18,486,746", "the second
///     $2,739,000", or "9.9777776% of the first $49,554,562.13 of the Group 2 Trust Assets". After every period
///     the notional is its weight times the part of that collateral's balance inside the band,
///     clamp(balance − from, 0, to − from): a first slice is paid down first and then nothing, a last slice
///     nothing until the balance falls into it.
///     <para>
///         Synthetic deal: Group 1's collateral is stated by Subgroups X and Y and pays Class A; Group 2's pays C
///         then D, and takes losses. These tests drive the DTO -> controller -> engine path.
///     </para>
/// </summary>
public class NotionalSliceTests
{
    private static readonly DateTime FirstPayDate = new(2026, 10, 20);
    private const double X = 40_000_000, Y = 60_000_000, G2 = 80_000_000;

    private sealed record Notional(string Name, string Group, string Reference, Dictionary<string, double>? Weights,
        double Balance, bool Exchange = false, string? Component = null, NotionalSliceDto? Slice = null);

    private static TrancheDto Class(string name, double balance, int order) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = 4.0, SubordinationOrder = order, FirstPayDate = FirstPayDate,
        PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360"
    };

    private static TrancheDto Io(Notional n, int order) => new()
    {
        TrancheName = n.Name, OriginalBalance = n.Balance, TrancheType = n.Exchange ? "Exchanged" : "Offered",
        CashflowType = "IO", CouponType = n.Exchange ? "None" : "Fixed", FixedCoupon = 1.0,
        SubordinationOrder = order, FirstPayDate = FirstPayDate, PayFrequency = 12, PayDay = FirstPayDate.Day,
        DayCount = "30/360", PayFrom = n.Exchange ? null : "Notional", NotionalReference = n.Reference,
        NotionalWeights = n.Weights, NotionalSlice = n.Slice
    };

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static List<WaterfallStepDto> Steps(IEnumerable<string> interest, string[] principal, string[] writedown) =>
        new()
        {
            new() { Type = "INTEREST", Structure = Seq(interest.ToArray()) },
            new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq(principal) },
            new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq(principal) },
            new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq(principal) },
            new() { Type = "WRITEDOWN", Structure = Seq(writedown) }
        };

    private static WaterfallRequest Request(params Notional[] notionals)
    {
        var ios = notionals.Where(n => !n.Exchange).ToList();
        return new WaterfallRequest
        {
            ProjectionDate = FirstPayDate.AddMonths(-1),
            CollateralCashflows = Collateral(),
            Deal = new DealDto
            {
                DealName = "NOTIONAL_SLICE_TEST",
                WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed",
                Tranches = new[] { Class("A", X + Y, 0), Class("C", 50_000_000, 1), Class("D", 30_000_000, 2) }
                    .Concat(notionals.Select((n, i) => Io(n, 10 + i))).ToList(),
                ExchangeShares = notionals.Where(n => n.Exchange).Select(n => new ExchangeShareDto
                {
                    ExchangeTranche = n.Name,
                    Shares = new List<ExShareDto> { new() { TrancheName = n.Component!, ShareAmount = n.Balance } }
                }).ToList(),
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    ExecutionOrder = new List<string>
                        { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" },
                    Steps = Steps(new[] { "A" }.Concat(ios.Where(n => n.Group == "1").Select(n => n.Name)),
                        new[] { "A" }, new[] { "A" }),
                    Groups = new List<GroupWaterfallDto>
                    {
                        new()
                        {
                            GroupNum = "2",
                            Steps = Steps(new[] { "C", "D" }.Concat(ios.Where(n => n.Group == "2").Select(n => n.Name)),
                                new[] { "C", "D" }, new[] { "D", "C" })
                        }
                    }
                }
            }
        };
    }

    /// <summary>
    ///     Group 1 by subgroup: X 1%/month scheduled + 6% prepaid, Y 1% + 2%. Group 2: 1% + 3%, with 0.4% a
    ///     month lost, to zero in 120 months.
    /// </summary>
    private static List<PeriodCashflowDto> Collateral()
    {
        var periods = new List<PeriodCashflowDto>();
        double x = X, y = Y, g2 = G2;
        for (var i = 0; i < 240; i++)
        {
            var date = FirstPayDate.AddMonths(i);
            PeriodCashflowDto Row(string group, string? sub, double begin, double sched, double prin, double loss) => new()
            {
                Period = i + 1, CashflowDate = date, GroupNum = group, Subgroup = sub, BeginBalance = begin,
                Balance = begin - prin - loss, ScheduledPrincipal = sched, UnscheduledPrincipal = prin - sched,
                DefaultedPrincipal = loss, CollateralLoss = loss, Interest = begin * 5.0 / 1200,
                NetInterest = begin * 5.0 / 1200, Wac = 5.0
            };

            var last = i == 239;
            if (x > 0.005)
            {
                var (s, p) = last ? (x, x) : (x * 0.01, x * 0.07);
                periods.Add(Row("1", "X", x, s, p, 0));
                x -= p;
            }

            var (ys, yp) = last ? (y, y) : (y * 0.01, y * 0.03);
            periods.Add(Row("1", "Y", y, ys, yp, 0));
            y -= yp;
            if (g2 > 0.005)
            {
                var end = i == 119;
                var (s, p, l) = end ? (g2, g2, 0.0) : (g2 * 0.01, g2 * 0.04, g2 * 0.004);
                periods.Add(Row("2", null, g2, s, p, l));
                g2 -= p + l;
            }
        }

        return periods;
    }

    /// <summary>{date: each collateral balance a reference names, after that date's distribution}.</summary>
    private static Dictionary<DateTime, Dictionary<string, double>> CollateralBalances()
    {
        var rows = Collateral();
        return rows.Select(r => r.CashflowDate).Distinct().ToDictionary(d => d, d =>
        {
            var on = rows.Where(r => r.CashflowDate == d).ToList();
            return new Dictionary<string, double>
            {
                ["GROUP_1"] = on.Where(r => r.GroupNum == "1").Sum(r => r.Balance),
                ["GROUP_2"] = on.Where(r => r.GroupNum == "2").Sum(r => r.Balance),
                ["SUBGROUP_X"] = on.Where(r => r.Subgroup == "X").Sum(r => r.Balance)
            };
        });
    }

    private static ActionResult<WaterfallResponse> Run(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);

    private static Dictionary<string, List<TrancheCashflowDto>> Ok(WaterfallRequest request)
    {
        var result = Run(request).Result;
        if (result is ObjectResult { StatusCode: >= 400 } bad)
            throw new Xunit.Sdk.XunitException(System.Text.Json.JsonSerializer.Serialize(bad.Value));
        return result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WaterfallResponse>().Subject
            .TrancheCashflows;
    }

    private static string Refusal(WaterfallRequest request)
    {
        var bad = Run(request).Result.Should().BeAssignableTo<ObjectResult>().Subject;
        bad.StatusCode.Should().BeGreaterThanOrEqualTo(400);
        return bad.Value!.ToString()!;
    }

    private static double Band(double balance, double from, double to) => Math.Clamp(balance - from, 0, to - from);

    /// <summary>The notional after every distribution is weight × the band of its collateral's balance after it.</summary>
    private static void IsItsBand(Dictionary<string, List<TrancheCashflowDto>> cf, string name, string reference,
        double from, double to, double weight = 1.0)
    {
        var collateral = CollateralBalances();
        var rows = cf[name];
        rows.Should().NotBeEmpty();
        foreach (var row in rows)
            row.Balance.Should().BeApproximately(weight * Band(collateral[row.CashflowDate][reference], from, to), 0.005,
                $"{name} on {row.CashflowDate:yyyy-MM-dd}");
        rows.Sum(r => r.ScheduledPrincipal + r.UnscheduledPrincipal).Should().BeApproximately(0, 0.005,
            "a notional class is paid no principal");
    }

    private static Notional Slice(string name, string group, string reference, double from, double to,
        double weight = 1.0, bool exchange = false, string? component = null) =>
        new(name, group, reference, weight == 1.0 ? null : new Dictionary<string, double> { [reference] = weight },
            weight * (to - from), exchange, component, new NotionalSliceDto { From = from, To = to });

    // Subgroup X ($40,000,000) in three slices: the first $15,000,000, the second $10,000,000, the last $15,000,000.
    private static readonly Notional FirstX = Slice("XF", "1", "SUBGROUP_X", X - 15_000_000, X);
    private static readonly Notional SecondX = Slice("XS", "1", "SUBGROUP_X", X - 25_000_000, X - 15_000_000);
    private static readonly Notional LastX = Slice("XL", "1", "SUBGROUP_X", 0, 15_000_000);

    [Fact]
    public void A_subgroups_first_second_and_last_slices_are_each_their_band_and_together_its_balance()
    {
        var cf = Ok(Request(FirstX, SecondX, LastX));
        IsItsBand(cf, "XF", "SUBGROUP_X", X - 15_000_000, X);
        IsItsBand(cf, "XS", "SUBGROUP_X", X - 25_000_000, X - 15_000_000);
        IsItsBand(cf, "XL", "SUBGROUP_X", 0, 15_000_000);
        var collateral = CollateralBalances();
        double At(string n, DateTime d) => cf[n].SingleOrDefault(r => r.CashflowDate == d)?.Balance ?? 0;
        foreach (var d in cf["XL"].Select(r => r.CashflowDate))
            (At("XF", d) + At("XS", d) + At("XL", d)).Should().BeApproximately(collateral[d]["SUBGROUP_X"], 0.01,
                $"{d:yyyy-MM-dd}: the slices tile the subgroup");
    }

    [Fact]
    public void A_first_slice_is_paid_first_and_a_last_slice_only_once_the_balance_falls_into_it()
    {
        var cf = Ok(Request(FirstX, LastX));
        var collateral = CollateralBalances();
        var retired = cf["XF"].FindIndex(r => r.Balance < 0.005);
        retired.Should().BeGreaterThan(0, "the first $15,000,000 is paid off while X pays");
        var xFalls = collateral.Where(kv => kv.Value["SUBGROUP_X"] < 15_000_000).Min(kv => kv.Key);
        cf["XL"].Where(r => r.CashflowDate < xFalls)
            .Should().OnlyContain(r => Math.Abs(r.Balance - 15_000_000) < 0.005, "nothing reaches the last slice");
        cf["XL"].Single(r => r.CashflowDate == xFalls).Balance.Should().BeLessThan(15_000_000);
        cf["XF"].Single(r => r.CashflowDate == xFalls).Balance.Should().BeApproximately(0, 0.005,
            "the first slice is gone before the last is paid");
    }

    [Fact]
    public void A_percentage_of_the_last_slice_of_a_group_with_losses_is_its_weighted_band()
    {
        // "9.9777776% of the last $50,000,000 of the Group 2 Trust Assets": Group 2 takes losses, so its band is
        // written down as well as paid.
        var n = Slice("GL", "1", "GROUP_2", 0, 50_000_000, 0.099777776);
        var cf = Ok(Request(n));
        IsItsBand(cf, "GL", "GROUP_2", 0, 50_000_000, 0.099777776);
        var first = Slice("GF", "1", "GROUP_2", 50_000_000, G2, 0.099777776);
        var both = Ok(Request(n, first));
        IsItsBand(both, "GF", "GROUP_2", 50_000_000, G2, 0.099777776);
    }

    [Fact]
    public void An_mx_interest_only_class_stating_a_slice_is_its_band()
    {
        var notional = Slice("GF", "1", "GROUP_2", 50_000_000, G2);
        var mx = Slice("IM", "0", "GROUP_2", 50_000_000, G2, exchange: true, component: "GF");
        var cf = Ok(Request(notional, mx));
        IsItsBand(cf, "IM", "GROUP_2", 50_000_000, G2);
        cf["IM"].Select(r => r.Balance).Should().Equal(cf["GF"].Select(r => r.Balance), (a, b) => Math.Abs(a - b) < 0.005);
    }

    [Fact]
    public void Slices_of_one_class_and_of_classes_together_are_bands_of_their_balances()
    {
        // "The first $20,000,000 of C (SEQ Class)" and "25% of the last $45,000,000 of C and D (in the aggregate)":
        // C is paid before D, and both are written down from D up.
        var one = Slice("CF", "2", "C", 30_000_000, 50_000_000);
        var two = Slice("CD", "2", "C,D", 0, 45_000_000) with
        {
            Balance = 11_250_000, Weights = new Dictionary<string, double> { ["C"] = 0.25, ["D"] = 0.25 }
        };
        var cf = Ok(Request(one, two));
        double At(string n, DateTime d) => cf[n].SingleOrDefault(r => r.CashflowDate == d)?.Balance ?? 0;
        cf["CF"].Should().NotBeEmpty();
        foreach (var r in cf["CF"])
            r.Balance.Should().BeApproximately(Band(At("C", r.CashflowDate), 30_000_000, 50_000_000), 0.005);
        foreach (var r in cf["CD"])
            r.Balance.Should().BeApproximately(0.25 * Band(At("C", r.CashflowDate) + At("D", r.CashflowDate), 0, 45_000_000), 0.005);
        cf["CF"].Should().Contain(r => r.Balance > 1 && r.Balance < 19_999_999, "the class passes through its slice");
        cf["CF"].Last().Balance.Should().BeApproximately(0, 0.005);
    }

    [Fact]
    public void A_share_of_a_slice_printed_to_the_whole_dollar_starts_at_the_printed_balance_and_ends_at_zero()
    {
        // GNMA 2018-071's SL: "90% of the first $6,821,674 of KF" is $6,139,506.60, printed $6,139,506.
        var sl = Slice("SL", "2", "C", 43_178_326, 50_000_000) with
        {
            Balance = 6_139_506, Weights = new Dictionary<string, double> { ["C"] = 0.9 }
        };
        var cf = Ok(Request(sl));
        double At(DateTime d) => cf["C"].SingleOrDefault(r => r.CashflowDate == d)?.Balance ?? 0;
        foreach (var r in cf["SL"])
            r.Balance.Should().BeApproximately(6_139_506 / 6_821_674.0 * Band(At(r.CashflowDate), 43_178_326, 50_000_000), 0.005);
        cf["SL"].First().BeginBalance.Should().BeApproximately(6_139_506, 0.005);
        cf["SL"].Last().Balance.Should().BeApproximately(0, 0.005);
        cf["SL"].Should().OnlyContain(r => r.Balance > -0.005);
        // A dollar off is not rounding.
        Refusal(Request(sl with { Balance = 6_139_505 })).Should().Contain("not its notionalSlice's 6,139,506.60");
    }

    [Fact]
    public void A_slice_of_an_accrual_class_and_the_class_its_accrual_pays_falls_as_their_total_does()
    {
        // GNMA 2017-136's IA and IB: "the first / the last $X of GA, GB and GZ (in the aggregate) (PAC/AD Classes)". The
        // Z's accretion adds to its balance and pays the other, so their total falls by the collateral's principal alone.
        var first = Slice("GF", "2", "C,D", 50_000_000, G2);
        var last = Slice("GL", "2", "C,D", 0, 50_000_000);
        var request = Request(first, last);
        request.Deal.UnifiedWaterfall!.ExecutionOrder!.Insert(4, "ACCRUAL");
        request.Deal.UnifiedWaterfall.Groups![0].Steps.Insert(4,
            new WaterfallStepDto { Type = "ACCRUAL", Tranche = "D", Structure = Seq("C", "D") });
        var cf = Ok(request);
        cf["D"][0].ScheduledPrincipal.Should().BeApproximately(-100_000, 0.01, "D accretes a month of 4% on $30,000,000");
        double At(string n, DateTime d) => cf[n].SingleOrDefault(r => r.CashflowDate == d)?.Balance ?? 0;
        foreach (var r in cf["GF"])
            r.Balance.Should().BeApproximately(Band(At("C", r.CashflowDate) + At("D", r.CashflowDate), 50_000_000, G2), 0.005);
        foreach (var r in cf["GL"])
            r.Balance.Should().BeApproximately(Band(At("C", r.CashflowDate) + At("D", r.CashflowDate), 0, 50_000_000), 0.005);
    }

    [Fact]
    public void An_mx_interest_only_class_stating_a_slice_of_a_class_is_its_band()
    {
        var notional = Slice("CF", "2", "C", 30_000_000, 50_000_000);
        var mx = Slice("IM", "0", "C", 30_000_000, 50_000_000, exchange: true, component: "CF");
        var cf = Ok(Request(notional, mx));
        cf["IM"].Should().NotBeEmpty();
        foreach (var r in cf["IM"])
            r.Balance.Should().BeApproximately(cf["CF"].Single(c => c.CashflowDate == r.CashflowDate).Balance, 0.005);
    }

    [Fact]
    public void A_slice_on_what_is_not_one_balance_is_refused()
    {
        const string said = "a band is of one group's or one subgroup's";
        Dictionary<string, double> Ones(params string[] refs) => refs.ToDictionary(r => r, _ => 1.0);
        Refusal(Request(FirstX with { Reference = "GROUP_1,GROUP_2", Weights = Ones("GROUP_1", "GROUP_2") }))
            .Should().Contain(said);
        Refusal(Request(FirstX with { Reference = "GROUP_1,C", Weights = Ones("GROUP_1", "C") })).Should().Contain(said);
        Refusal(Request(Slice("CD", "2", "C,D", 0, 20_000_000) with
        {
            Weights = new Dictionary<string, double> { ["C"] = 1, ["D"] = 0.5 }
        })).Should().Contain("at different notionalWeights");
        // Above C's $50,000,000.
        Refusal(Request(Slice("CF", "2", "C", 50_000_000, 60_000_000))).Should().Contain("the band is above the balance");
    }

    [Fact]
    public void A_slice_that_is_not_a_band_of_the_balance_is_refused()
    {
        Refusal(Request(FirstX with { Slice = new NotionalSliceDto { From = -1, To = 15_000_000 } }))
            .Should().Contain("a band of a balance runs from 0 or more");
        Refusal(Request(FirstX with { Slice = new NotionalSliceDto { From = 5, To = 5 } }))
            .Should().Contain("a band of a balance runs from 0 or more");
        // Above the subgroup's $40,000,000.
        Refusal(Request(Slice("XF", "1", "SUBGROUP_X", X, X + 15_000_000)))
            .Should().Contain("the band is above the balance");
        // An original that is not the band's width.
        Refusal(Request(FirstX with { Balance = 14_000_000 }))
            .Should().Contain("not its notionalSlice's 15,000,000.00");
        // On a class with principal.
        var request = Request(FirstX);
        request.Deal.Tranches.Single(t => t.TrancheName == "A").NotionalSlice =
            new NotionalSliceDto { From = 0, To = 1 };
        Refusal(request).Should().Contain("states a notionalSlice but is paid");
    }
}

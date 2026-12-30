using System.Text.Json;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Json;
using GraamFlows.Api.Models;
using GraamFlows.Api.Transformers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A collateral group backed by classes of another deal (<see cref="GroupWaterfallDto.Underlying" />):
///     an agency re-REMIC's Security Group whose Trust Assets are Underlying Certificates. The child deal
///     is run whole on its own loans' rows, and the group is paid from the held fraction of its classes.
///     Every deal here is synthetic. The shape is a re-REMIC's: a parent group holding 100% of a child's
///     exchange class, whose components are the back of the child's sequential stack, with the parent's
///     own classes (two sequential classes, a Z, and an exchange class over the first two) bearing the
///     rate the held class pays. Each check is against a reference computed here from the rules alone.
/// </summary>
public class UnderlyingWaterfallTests
{
    private static readonly DateTime ChildFirstPay = new(2026, 10, 16);
    private static readonly DateTime ParentFirstPay = new(2026, 10, 20);
    private const string ChildRows = "2:SYNTH_CHILD";

    // The child: a sequential stack AC, BK, BL, BM, BN, BH on one pool; BC (MX) = BK + BL + BM + BN + BH;
    // IO a 0.25% strip on the pool. AC has paid down to 60% (its current balance); the rest are whole.
    private static readonly (string Name, double Original, double Current, double Coupon)[] ChildClasses =
    {
        ("AC", 70_000_000, 42_000_000, 4.00), ("BK", 10_000_000, 10_000_000, 4.00),
        ("BL", 8_000_000, 8_000_000, 4.25), ("BM", 6_000_000, 6_000_000, 4.50),
        ("BN", 5_000_000, 5_000_000, 4.50), ("BH", 4_000_000, 4_000_000, 4.50)
    };

    private static readonly string[] BcComponents = { "BK", "BL", "BM", "BN", "BH" };
    private const double ChildPool = 75_000_000, ChildWac = 5.6, IoCoupon = 0.25;
    private const double Bc = 33_000_000;

    // The parent's group 2: VK, VL, ZC on 100% of BC; VC (MX) = VK + VL.
    private const double VK = 13_000_000, VL = 10_000_000, ZC = 10_000_000;

    // The parent's group 1: its own loans and one class.
    private const double Pool1 = 50_000_000, Wac1 = 5.0;

    // The parent's group 3: an IO class on half the child's IO strip.
    private const double IoHeld = 0.5;

    private static readonly List<string> Order = new()
        { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" };

    /// <summary>The parent's order: its group 2 has a Z.</summary>
    private static readonly List<string> ParentOrder = new()
        { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "ACCRUAL", "WRITEDOWN" };

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static List<WaterfallStepDto> Steps(string[] interest, string[] principal, string? z = null, string[]? accrual = null)
    {
        var steps = new List<WaterfallStepDto>
        {
            new() { Type = "INTEREST", Structure = Seq(interest) },
            new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq(principal) },
            new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq(principal) },
            new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq(principal) }
        };
        if (z != null)
            steps.Add(new WaterfallStepDto { Type = "ACCRUAL", Tranche = z, Structure = Seq(accrual!) });
        steps.Add(new WaterfallStepDto { Type = "WRITEDOWN", Structure = Seq(principal.Reverse().ToArray()) });
        return steps;
    }

    private static TrancheDto Class(string name, double original, DateTime firstPay, double? coupon = null,
        string cashflowType = "PI", string type = "Offered", int order = 0) => new()
    {
        TrancheName = name, OriginalBalance = original, TrancheType = type, CashflowType = cashflowType,
        CouponType = coupon == null ? "Formula" : "Fixed", FixedCoupon = coupon,
        CouponFormula = coupon == null ? "collat_net_wac" : null, SubordinationOrder = order,
        FirstPayDate = firstPay, PayFrequency = 12, PayDay = firstPay.Day, DayCount = "30/360"
    };

    /// <summary>An exchange (MX) class: its components' principal, and their interest at their weighted coupon.</summary>
    private static TrancheDto Exchange(string name, double original, DateTime firstPay, string[] components, int order)
    {
        var t = Class(name, original, firstPay, type: "Exchanged", order: order);
        t.CouponType = "TrancheWac";
        t.CouponFormula = string.Join(",", components);
        return t;
    }

    private static DealDto ChildDeal()
    {
        var tranches = ChildClasses.Select((c, i) => Class(c.Name, c.Original, ChildFirstPay, c.Coupon, order: i)).ToList();
        tranches.Add(Class("IO", ChildPool, ChildFirstPay, IoCoupon, "IO", order: 6));
        tranches.Add(Exchange("BC", Bc, ChildFirstPay, BcComponents, 7));
        var stack = ChildClasses.Select(c => c.Name).ToArray();
        return new DealDto
        {
            DealName = "SYNTH_CHILD", WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
            Tranches = tranches,
            ExchangeShares = new List<ExchangeShareDto>
            {
                new()
                {
                    ExchangeTranche = "BC",
                    Shares = BcComponents.Select(n => new ExShareDto
                        { TrancheName = n, ShareAmount = ChildClasses.First(c => c.Name == n).Original }).ToList()
                }
            },
            UnifiedWaterfall = new UnifiedWaterfallDto
            {
                ExecutionOrder = Order,
                Steps = Steps(stack.Append("IO").ToArray(), stack)
            }
        };
    }

    private static Dictionary<string, double> ChildCurrent() => ChildClasses.ToDictionary(c => c.Name, c => c.Current);

    private static UnderlyingDealDto Holding(DealDto child, params (string Class, double Fraction)[] held) => new()
    {
        Deal = child, CollateralGroup = ChildRows, CurrentBalances = ChildCurrent(),
        Holdings = held.Select(h => new HoldingDto { Class = h.Class, Fraction = h.Fraction }).ToList()
    };

    /// <summary>
    ///     The child's pool: a small scheduled amortization each month, no prepayment for two years (a
    ///     lockout), then 1.2% a month.
    /// </summary>
    private static List<PeriodCashflowDto> ChildCollateral(string group = ChildRows)
    {
        var rows = new List<PeriodCashflowDto>();
        var balance = ChildPool;
        for (var i = 0; i < 360 && balance > 0.01; i++)
        {
            var interest = balance * ChildWac / 1200;
            var sched = i == 359 ? balance : balance * 0.004;
            var unsched = i < 24 || i == 359 ? 0.0 : (balance - sched) * 0.012;
            rows.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = ChildFirstPay.AddMonths(i), GroupNum = group,
                BeginBalance = balance, Balance = balance - sched - unsched,
                ScheduledPrincipal = sched, UnscheduledPrincipal = unsched,
                Interest = interest, NetInterest = interest, Wac = ChildWac, NetWac = ChildWac
            });
            balance -= sched + unsched;
        }

        return rows;
    }

    private static List<PeriodCashflowDto> GroupOneCollateral()
    {
        var rows = new List<PeriodCashflowDto>();
        var balance = Pool1;
        for (var i = 0; i < 240 && balance > 0.01; i++)
        {
            var interest = balance * Wac1 / 1200;
            var sched = i == 239 ? balance : balance * 0.01;
            var unsched = i == 239 ? 0.0 : balance * 0.008;
            rows.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = ChildFirstPay.AddMonths(i), GroupNum = "1",
                BeginBalance = balance, Balance = balance - sched - unsched,
                ScheduledPrincipal = sched, UnscheduledPrincipal = unsched,
                Interest = interest, NetInterest = interest, Wac = Wac1, NetWac = Wac1
            });
            balance -= sched + unsched;
        }

        return rows;
    }

    /// <summary>
    ///     The parent: group 1 on its own loans (class A); group 2 on 100% of the child's BC (VK, VL, ZC,
    ///     and VC = VK + VL); group 3 on half the child's IO strip (class SI, an IO class on group 3's notional).
    /// </summary>
    internal static WaterfallRequest Request(Action<WaterfallRequest>? edit = null)
    {
        var child = ChildDeal();
        var request = new WaterfallRequest
        {
            ProjectionDate = ChildFirstPay.AddMonths(-1),
            CollateralCashflows = GroupOneCollateral().Concat(ChildCollateral()).ToList(),
            Deal = new DealDto
            {
                DealName = "SYNTH_PARENT", WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
                Tranches = new List<TrancheDto>
                {
                    Class("A", Pool1, ParentFirstPay, 4.0),
                    Class("VK", VK, ParentFirstPay, order: 1), Class("VL", VL, ParentFirstPay, order: 2),
                    Class("ZC", ZC, ParentFirstPay, order: 3),
                    Exchange("VC", VK + VL, ParentFirstPay, new[] { "VK", "VL" }, 4),
                    Class("SI", IoHeld * ChildPool, ParentFirstPay, cashflowType: "IO", order: 5)
                },
                ExchangeShares = new List<ExchangeShareDto>
                {
                    new()
                    {
                        ExchangeTranche = "VC",
                        Shares = new List<ExShareDto> { new() { TrancheName = "VK", ShareAmount = VK }, new() { TrancheName = "VL", ShareAmount = VL } }
                    }
                },
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    ExecutionOrder = ParentOrder,
                    Steps = Steps(new[] { "A" }, new[] { "A" }),
                    Groups = new List<GroupWaterfallDto>
                    {
                        new()
                        {
                            GroupNum = "2",
                            Steps = Steps(new[] { "VK", "VL", "ZC" }, new[] { "VK", "VL", "ZC" }, "ZC", new[] { "VK", "VL", "ZC" }),
                            Underlying = new List<UnderlyingDealDto> { Holding(child, ("BC", 1.0)) }
                        },
                        new()
                        {
                            GroupNum = "3",
                            Steps = Steps(new[] { "SI" }, new[] { "SI" }),
                            Underlying = new List<UnderlyingDealDto> { Holding(child, ("IO", IoHeld)) }
                        }
                    }
                }
            }
        };
        edit?.Invoke(request);
        return request;
    }

    private static ActionResult<WaterfallResponse> Run(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);

    internal static WaterfallResponse Ok(WaterfallRequest request)
    {
        var result = Run(request).Result;
        if (result is BadRequestObjectResult bad)
            throw new Xunit.Sdk.XunitException(JsonSerializer.Serialize(bad.Value));
        return result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WaterfallResponse>().Subject;
    }

    internal static string Refusal(WaterfallRequest request)
    {
        var result = Run(request).Result;
        var bad = result.Should().BeOfType<BadRequestObjectResult>("the request should be refused").Subject;
        return JsonDocument.Parse(JsonSerializer.Serialize(bad.Value)).RootElement.GetProperty("error").GetString()!;
    }

    // ---------------------------------------------------------------- the reference, from the rules alone

    private sealed record ChildPeriod(double BcBegin, double BcEnd, double BcPrincipal, double BcInterest,
        double PoolBegin, double PoolEnd, double IoInterest);

    /// <summary>
    ///     The child, period by period: the pool's principal to AC, BK, BL, BM, BN, BH in turn, each class's
    ///     interest its coupon on its balance (30/360), the IO its coupon on the pool. BC is the sum of its
    ///     components.
    /// </summary>
    private static List<ChildPeriod> ChildReference()
    {
        var bal = ChildClasses.ToDictionary(c => c.Name, c => c.Current);
        var rows = new List<ChildPeriod>();
        foreach (var p in ChildCollateral())
        {
            var interest = ChildClasses.ToDictionary(c => c.Name, c => bal[c.Name] * c.Coupon / 1200);
            var begin = BcComponents.Sum(n => bal[n]);
            var prin = p.ScheduledPrincipal + p.UnscheduledPrincipal;
            var paid = new Dictionary<string, double>();
            foreach (var c in ChildClasses)
            {
                var x = Math.Min(prin, bal[c.Name]);
                bal[c.Name] -= x;
                prin -= x;
                paid[c.Name] = x;
            }

            rows.Add(new ChildPeriod(begin, BcComponents.Sum(n => bal[n]), BcComponents.Sum(n => paid[n]),
                BcComponents.Sum(n => interest[n]), p.BeginBalance, p.Balance, p.BeginBalance * IoCoupon / 1200));
        }

        return rows;
    }

    private sealed record ParentPeriod(double VK, double VL, double ZC, double VkInterest, double VlInterest, double Rate);

    /// <summary>
    ///     Group 2, period by period, on BC: its rate is BC's interest over BC's balance; VK and VL are paid
    ///     it; ZC accrues it; BC's principal and ZC's accrual go to VK, VL and ZC in turn.
    /// </summary>
    private static List<ParentPeriod> ParentReference()
    {
        var (vk, vl, zc) = (VK, VL, ZC);
        var rows = new List<ParentPeriod>();
        foreach (var c in ChildReference().TakeWhile(c => c.BcBegin > 0))
        {
            var rate = c.BcInterest / c.BcBegin * 12;
            var (vkInt, vlInt, accrual) = (vk * rate / 12, vl * rate / 12, zc * rate / 12);
            var cash = c.BcPrincipal + accrual;
            zc += accrual;
            var x = Math.Min(cash, vk); vk -= x; cash -= x;
            x = Math.Min(cash, vl); vl -= x; cash -= x;
            zc -= Math.Min(cash, zc);
            rows.Add(new ParentPeriod(vk, vl, zc, vkInt, vlInt, rate));
        }

        return rows;
    }

    // ---------------------------------------------------------------------------------------- the checks

    private const double Tol = 1e-6;

    [Fact]
    public void The_held_class_is_the_childs_own_waterfall_run_on_its_own_loans()
    {
        var response = Ok(Request());
        var bc = response.UnderlyingDeals!["SYNTH_CHILD"].TrancheCashflows["BC"];
        var reference = ChildReference();
        reference.Count.Should().BeGreaterThan(100);
        for (var i = 0; i < reference.Count; i++)
        {
            var label = $"period {i + 1}";
            var r = reference[i];
            bc[i].BeginBalance.Should().BeApproximately(r.BcBegin, Tol, label);
            bc[i].Balance.Should().BeApproximately(r.BcEnd, Tol, label);
            (bc[i].ScheduledPrincipal + bc[i].UnscheduledPrincipal).Should().BeApproximately(r.BcPrincipal, Tol, label);
            bc[i].Interest.Should().BeApproximately(r.BcInterest, Tol, label);
        }
    }

    [Fact]
    public void The_parent_group_is_paid_its_own_waterfall_on_the_held_class_to_1e6()
    {
        var cf = Ok(Request()).TrancheCashflows;
        var reference = ParentReference();
        var checkedPeriods = 0;
        for (var i = 0; i < reference.Count; i++)
        {
            var label = $"period {i + 1}";
            var r = reference[i];
            cf["VK"][i].Balance.Should().BeApproximately(r.VK, Tol, label);
            cf["VL"][i].Balance.Should().BeApproximately(r.VL, Tol, label);
            cf["ZC"][i].Balance.Should().BeApproximately(r.ZC, Tol, label);
            cf["VC"][i].Balance.Should().BeApproximately(r.VK + r.VL, Tol, label);
            cf["VK"][i].Interest.Should().BeApproximately(r.VkInterest, Tol, label);
            cf["VL"][i].Interest.Should().BeApproximately(r.VlInterest, Tol, label);
            cf["VK"][i].CashflowDate.Day.Should().Be(ParentFirstPay.Day, "the parent's classes pay on their own day");
            checkedPeriods++;
        }

        checkedPeriods.Should().BeGreaterThan(100);
        // The test means something only if the rate moves and every class is paid down within it.
        reference.Select(r => r.Rate).Distinct().Count().Should().BeGreaterThan(10, "BC's rate is a blend that moves as its components pay");
        reference[^1].ZC.Should().BeApproximately(0, Tol);
        reference.First(r => r.VK == 0).Should().NotBeNull();
    }

    [Fact]
    public void Every_period_the_group_pays_out_exactly_the_cash_of_the_class_it_holds()
    {
        var response = Ok(Request());
        var bc = response.UnderlyingDeals!["SYNTH_CHILD"].TrancheCashflows["BC"];
        var cf = response.TrancheCashflows;
        for (var i = 0; i < bc.Count && bc[i].BeginBalance > 0; i++)
        {
            var held = bc[i].Interest + bc[i].ScheduledPrincipal + bc[i].UnscheduledPrincipal;
            var paid = new[] { "VK", "VL", "ZC" }.Sum(n => cf[n][i].Interest + cf[n][i].ScheduledPrincipal + cf[n][i].UnscheduledPrincipal);
            paid.Should().BeApproximately(held, Tol, $"period {i + 1}");
        }
    }

    [Fact]
    public void An_interest_only_holding_pays_the_group_its_fraction_of_the_strip_on_its_fraction_of_the_notional()
    {
        var response = Ok(Request());
        var si = response.TrancheCashflows["SI"];
        var reference = ChildReference();
        for (var i = 0; i < reference.Count; i++)
        {
            var label = $"period {i + 1}";
            si[i].Interest.Should().BeApproximately(IoHeld * reference[i].IoInterest, Tol, label);
            si[i].BeginBalance.Should().BeApproximately(IoHeld * reference[i].PoolBegin, Tol, label);
            si[i].Balance.Should().BeApproximately(IoHeld * reference[i].PoolEnd, Tol, label);
            (si[i].ScheduledPrincipal + si[i].UnscheduledPrincipal).Should().Be(0, label);
        }

        var minted = response.UnderlyingCashflows!.Single(u => u.GroupNum == "3").GroupCollateral;
        minted.Sum(r => r.ScheduledPrincipal + r.UnscheduledPrincipal).Should().Be(0, "an IO holding passes up no principal");
    }

    [Fact]
    public void A_group_of_interest_only_classes_alone_is_paid_on_its_own_collateral_too()
    {
        // Not an underlying: group 3's notional rows posted as its own collateral. A group whose
        // only class is an IO ran no rules (its notional is not a funded balance) and was refused
        // for want of the INTEREST structure its steps state.
        var nested = Ok(Request());
        var cf = Ok(Request(r =>
        {
            r.CollateralCashflows.RemoveAll(p => p.GroupNum == ChildRows);
            r.CollateralCashflows.AddRange(nested.UnderlyingCashflows!.Single(u => u.GroupNum == "3").GroupCollateral);
            r.Deal.UnifiedWaterfall!.Groups!.RemoveAt(0);
            r.Deal.UnifiedWaterfall.Groups[0].Underlying = null;
            r.Deal.UnifiedWaterfall.ExecutionOrder = Order;
            r.Deal.Tranches.RemoveAll(t => t.TrancheName is "VK" or "VL" or "ZC" or "VC");
            r.Deal.ExchangeShares = null;
        })).TrancheCashflows;
        var reference = ChildReference();
        for (var i = 0; i < reference.Count; i++)
            cf["SI"][i].Interest.Should().BeApproximately(IoHeld * reference[i].IoInterest, Tol, $"period {i + 1}");
    }

    [Fact]
    public void Holding_an_exchange_class_is_holding_its_components()
    {
        var viaMx = Ok(Request()).TrancheCashflows;
        var viaComponents = Ok(Request(r =>
        {
            var g2 = r.Deal.UnifiedWaterfall!.Groups![0];
            g2.Underlying![0].Holdings = BcComponents.Select(n => new HoldingDto { Class = n, Fraction = 1.0 }).ToList();
        })).TrancheCashflows;
        foreach (var name in new[] { "VK", "VL", "ZC", "VC" })
            for (var i = 0; i < viaMx[name].Count; i++)
            {
                var label = $"{name} period {i + 1}";
                viaComponents[name][i].Balance.Should().BeApproximately(viaMx[name][i].Balance, Tol, label);
                viaComponents[name][i].Interest.Should().BeApproximately(viaMx[name][i].Interest, Tol, label);
            }
    }

    [Fact]
    public void A_fraction_of_a_class_is_that_fraction_of_its_cashflows()
    {
        // 63.47% of BC backs classes 63.47% the size: every balance is 63.47% of the 100% case's.
        const double f = 0.6347;
        var whole = Ok(Request()).TrancheCashflows;
        var part = Ok(Request(r =>
        {
            r.Deal.UnifiedWaterfall!.Groups![0].Underlying![0].Holdings[0].Fraction = f;
            foreach (var t in r.Deal.Tranches.Where(t => t.TrancheName is "VK" or "VL" or "ZC" or "VC"))
                t.OriginalBalance *= f;
            foreach (var s in r.Deal.ExchangeShares![0].Shares)
                s.ShareAmount *= f;
        })).TrancheCashflows;
        foreach (var name in new[] { "VK", "VL", "ZC", "VC" })
            for (var i = 0; i < whole[name].Count; i++)
                part[name][i].Balance.Should().BeApproximately(f * whole[name][i].Balance, 1e-5, $"{name} period {i + 1}");
    }

    [Fact]
    public void The_parent_is_paid_exactly_as_if_its_groups_rows_had_been_posted_to_it()
    {
        // The nested run is the data flow a caller could do by hand: run the child, take the held
        // fraction, post it as the group's collateral. Posting those rows gives the same cashflows.
        var nested = Ok(Request());
        var posted = Ok(Request(r =>
        {
            r.CollateralCashflows = GroupOneCollateral()
                .Concat(nested.UnderlyingCashflows!.Single(u => u.GroupNum == "2").GroupCollateral)
                .Concat(nested.UnderlyingCashflows!.Single(u => u.GroupNum == "3").GroupCollateral).ToList();
            foreach (var g in r.Deal.UnifiedWaterfall!.Groups!)
                g.Underlying = null;
        }));
        JsonSerializer.Serialize(posted.TrancheCashflows, ApiJson.Options)
            .Should().Be(JsonSerializer.Serialize(nested.TrancheCashflows, ApiJson.Options));
    }

    [Fact]
    public void A_group_paid_from_its_own_loans_is_untouched_by_another_groups_underlying()
    {
        var withUnderlying = Ok(Request()).TrancheCashflows["A"];
        var alone = Ok(Request(r =>
        {
            r.CollateralCashflows = GroupOneCollateral();
            r.Deal.Tranches = r.Deal.Tranches.Where(t => t.TrancheName == "A").ToList();
            r.Deal.ExchangeShares = null;
            r.Deal.UnifiedWaterfall!.Groups = null;
            r.Deal.UnifiedWaterfall.ExecutionOrder = Order;
        })).TrancheCashflows["A"];
        JsonSerializer.Serialize(withUnderlying, ApiJson.Options).Should().Be(JsonSerializer.Serialize(alone, ApiJson.Options));
    }

    [Fact]
    public void A_child_held_by_two_groups_is_run_once_and_reported_under_each()
    {
        var response = Ok(Request());
        response.UnderlyingCashflows!.Select(u => (u.Holder, u.GroupNum, u.DealName)).Should()
            .BeEquivalentTo(new[] { ("SYNTH_PARENT", "2", "SYNTH_CHILD"), ("SYNTH_PARENT", "3", "SYNTH_CHILD") });
        response.UnderlyingDeals!.Keys.Should().Equal("SYNTH_CHILD");
        response.TrancheCashflows.Keys.Should().NotContain("BC", "a child's classes are reported under the child, not the parent");
    }

    [Fact]
    public void A_deal_without_an_underlying_reports_none()
    {
        var response = Ok(Request(r =>
        {
            r.CollateralCashflows = GroupOneCollateral();
            r.Deal.Tranches = r.Deal.Tranches.Where(t => t.TrancheName == "A").ToList();
            r.Deal.ExchangeShares = null;
            r.Deal.UnifiedWaterfall!.Groups = null;
            r.Deal.UnifiedWaterfall.ExecutionOrder = Order;
        }));
        response.UnderlyingCashflows.Should().BeNull();
        response.UnderlyingDeals.Should().BeNull();
        JsonSerializer.Serialize(response, ApiJson.Options).Should().NotContain("underlying");
    }

    // ------------------------------------------------------------- a child paying the month after its collateral

    /// <summary>
    ///     The hand-test request with every collateral row dated the month before the distribution it funds,
    ///     as a pool projected from the month before the first pay date is: each deal's classes pay the
    ///     month after the collateral month they distribute. The child's last distribution falls a month
    ///     after its last collateral row.
    /// </summary>
    private static WaterfallRequest Lagged(Action<WaterfallRequest>? edit = null) => Request(r =>
    {
        r.ProjectionDate = r.ProjectionDate.AddMonths(-1);
        foreach (var row in r.CollateralCashflows)
            row.CashflowDate = row.CashflowDate.AddMonths(-1);
        edit?.Invoke(r);
    });

    [Fact]
    public void A_child_paying_the_month_after_its_collateral_is_held_by_the_collateral_month_each_payment_distributes()
    {
        var request = Lagged();
        var lastCollateral = request.CollateralCashflows.Where(c => c.GroupNum == ChildRows).Max(c => c.CashflowDate);
        var response = Ok(request);
        var bc = response.UnderlyingDeals!["SYNTH_CHILD"].TrancheCashflows["BC"];
        bc[0].CashflowDate.Should().Be(ChildFirstPay);
        bc[^1].CashflowDate.Should().Be(lastCollateral.AddMonths(1), "the child's last distribution is a month after its last collateral row");

        // The child against the hand reference, and the parent's group 2 on it.
        var child = ChildReference();
        for (var i = 0; i < child.Count; i++)
        {
            var label = $"child period {i + 1}";
            bc[i].BeginBalance.Should().BeApproximately(child[i].BcBegin, Tol, label);
            bc[i].Balance.Should().BeApproximately(child[i].BcEnd, Tol, label);
            (bc[i].ScheduledPrincipal + bc[i].UnscheduledPrincipal).Should().BeApproximately(child[i].BcPrincipal, Tol, label);
            bc[i].Interest.Should().BeApproximately(child[i].BcInterest, Tol, label);
        }

        var cf = response.TrancheCashflows;
        var parent = ParentReference();
        parent.Count.Should().BeGreaterThan(100);
        for (var i = 0; i < parent.Count; i++)
        {
            var label = $"parent period {i + 1}";
            cf["VK"][i].Balance.Should().BeApproximately(parent[i].VK, Tol, label);
            cf["VL"][i].Balance.Should().BeApproximately(parent[i].VL, Tol, label);
            cf["ZC"][i].Balance.Should().BeApproximately(parent[i].ZC, Tol, label);
            cf["VK"][i].Interest.Should().BeApproximately(parent[i].VkInterest, Tol, label);
            cf["VL"][i].Interest.Should().BeApproximately(parent[i].VlInterest, Tol, label);
            (cf["VK"][i].CashflowDate.Year, cf["VK"][i].CashflowDate.Month).Should()
                .Be((bc[i].CashflowDate.Year, bc[i].CashflowDate.Month), $"{label}: the parent pays in the month the child pays");
        }

        // Group 2's rows are the child's distributions, each dated as the collateral month it distributes,
        // and they carry every dollar of BC, its last distribution's included.
        var g2 = response.UnderlyingCashflows!.Single(u => u.GroupNum == "2").GroupCollateral;
        for (var i = 0; i < g2.Count; i++)
        {
            g2[i].CashflowDate.Should().Be(bc[i].CashflowDate.AddMonths(-1), $"row {i + 1}");
            (g2[i].ScheduledPrincipal + g2[i].UnscheduledPrincipal).Should()
                .BeApproximately(bc[i].ScheduledPrincipal + bc[i].UnscheduledPrincipal, Tol, $"row {i + 1}");
            g2[i].Interest.Should().BeApproximately(bc[i].Interest, Tol, $"row {i + 1}");
        }

        g2.Sum(r => r.ScheduledPrincipal + r.UnscheduledPrincipal).Should()
            .BeApproximately(bc.Sum(c => c.ScheduledPrincipal + c.UnscheduledPrincipal), Tol);
    }

    [Fact]
    public void A_child_paying_the_month_after_its_collateral_pays_every_class_as_one_paying_in_the_same_month()
    {
        // The same deals on the same cash: only the collateral's dates move (and the projection date with
        // them, from which the summaries' WALs are measured), so every class is paid exactly as before, on
        // the same pay dates. The rows a group was paid from carry the collateral's dates.
        var same = Ok(Request());
        var lagged = Ok(Lagged());
        JsonSerializer.Serialize(lagged.TrancheCashflows, ApiJson.Options)
            .Should().Be(JsonSerializer.Serialize(same.TrancheCashflows, ApiJson.Options));
        JsonSerializer.Serialize(lagged.UnderlyingDeals!["SYNTH_CHILD"].TrancheCashflows, ApiJson.Options)
            .Should().Be(JsonSerializer.Serialize(same.UnderlyingDeals!["SYNTH_CHILD"].TrancheCashflows, ApiJson.Options));
        foreach (var (l, s) in lagged.UnderlyingCashflows!.Zip(same.UnderlyingCashflows!))
            l.GroupCollateral.Select(r => r.CashflowDate).Should().Equal(s.GroupCollateral.Select(r => r.CashflowDate.AddMonths(-1)));
    }

    [Fact]
    public void A_lagged_child_is_paid_exactly_as_if_its_groups_rows_had_been_posted_to_the_parent()
    {
        var nested = Ok(Lagged());
        var posted = Ok(Lagged(r =>
        {
            r.CollateralCashflows = r.CollateralCashflows.Where(c => c.GroupNum == "1")
                .Concat(nested.UnderlyingCashflows!.Single(u => u.GroupNum == "2").GroupCollateral)
                .Concat(nested.UnderlyingCashflows!.Single(u => u.GroupNum == "3").GroupCollateral).ToList();
            foreach (var g in r.Deal.UnifiedWaterfall!.Groups!)
                g.Underlying = null;
        }));
        JsonSerializer.Serialize(posted.TrancheCashflows, ApiJson.Options)
            .Should().Be(JsonSerializer.Serialize(nested.TrancheCashflows, ApiJson.Options));
    }

    [Fact]
    public void A_child_paying_other_than_monthly_is_refused()
    {
        Refusal(Request(r =>
        {
            foreach (var t in G2(r).Deal!.Tranches) // the one child both groups hold
                t.PayFrequency = 3;
        })).Should().Contain("do not pay a fixed number of months after the collateral they distribute");
    }

    // ------------------------------------------------------------------------------- penalties

    /// <summary>A penalty on the child's pool in the months after its lockout: 400, 800, ... a month.</summary>
    private static double ChildPenalty(int i) => i is >= 24 and < 60 ? 400.0 * (i - 23) : 0.0;

    /// <summary>
    ///     The request with prepayment penalties on the child's pool, paid by the child 100% to its IO (the
    ///     class group 3 holds half of), and by group 3 100% to SI. Group 2 holds BC, which is paid none.
    /// </summary>
    private static WaterfallRequest Penalized(bool penalties = true) => Request(r =>
    {
        foreach (var c in r.CollateralCashflows.Where(c => c.GroupNum == ChildRows))
            c.PrepaymentPenalty = penalties ? ChildPenalty(c.Period - 1) : 0.0;
        var child = G2(r).Deal!;
        child.UnifiedWaterfall!.ExecutionOrder = new List<string>(Order);
        child.UnifiedWaterfall.ExecutionOrder.Insert(1, "PREPAYMENT_PENALTY");
        child.UnifiedWaterfall.Steps!.Add(new WaterfallStepDto
            { Type = "PREPAYMENT_PENALTY", Shares = new() { new() { Tranche = "IO", Pct = 100 } } });
        var uw = r.Deal.UnifiedWaterfall!;
        uw.ExecutionOrder = new List<string>(ParentOrder);
        uw.ExecutionOrder.Insert(1, "PREPAYMENT_PENALTY");
        uw.Groups!.Single(g => g.GroupNum == "3").Steps!.Add(new WaterfallStepDto
            { Type = "PREPAYMENT_PENALTY", Shares = new() { new() { Tranche = "SI", Pct = 100 } } });
    });

    [Fact]
    public void A_held_class_paid_penalties_passes_them_up_once_as_penalties_not_as_interest()
    {
        // The child pays its IO each penalty as interest (reported apart, in PrepaymentPenalty). The
        // group holding half of it collects half of the penalty as a penalty, once: its collateral's
        // interest, which sets its net WAC, is the IO's interest less it.
        var response = Ok(Penalized());
        var io = response.UnderlyingDeals!["SYNTH_CHILD"].TrancheCashflows["IO"];
        var minted = response.UnderlyingCashflows!.Single(u => u.GroupNum == "3").GroupCollateral;
        var si = response.TrancheCashflows["SI"];
        var reference = ChildReference();
        io.Sum(c => c.PrepaymentPenalty).Should().BeGreaterThan(100_000, "the fixture pays the IO penalties");
        for (var i = 0; i < reference.Count; i++)
        {
            var label = $"period {i + 1}";
            io[i].PrepaymentPenalty.Should().BeApproximately(ChildPenalty(i), Tol, label);
            minted[i].PrepaymentPenalty.Should().BeApproximately(IoHeld * ChildPenalty(i), Tol, label);
            minted[i].Interest.Should().BeApproximately(IoHeld * reference[i].IoInterest, Tol, label);
            si[i].PrepaymentPenalty.Should().BeApproximately(IoHeld * ChildPenalty(i), Tol, label);
            (si[i].Interest - si[i].PrepaymentPenalty).Should().BeApproximately(IoHeld * reference[i].IoInterest, Tol, label);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Every_period_each_group_pays_out_exactly_the_cash_its_held_classes_paid_up(bool penalties)
    {
        // Total cash, penalties included: what the parent's classes of a group are paid (it has no
        // residual of its own) is the held fraction of everything the held classes were paid.
        var response = Ok(Penalized(penalties));
        var child = response.UnderlyingDeals!["SYNTH_CHILD"].TrancheCashflows;
        var cf = response.TrancheCashflows;
        static double Cash(TrancheCashflowDto c) => c.Interest + c.ScheduledPrincipal + c.UnscheduledPrincipal;
        var groups = new (string[] Classes, string Held, double Fraction)[]
            { (new[] { "VK", "VL", "ZC" }, "BC", 1.0), (new[] { "SI" }, "IO", IoHeld) };
        foreach (var (classes, held, fraction) in groups)
        {
            var total = 0.0;
            for (var i = 0; i < child[held].Count && child[held][i].BeginBalance > 0; i++)
            {
                var up = fraction * Cash(child[held][i]);
                classes.Sum(n => Cash(cf[n][i])).Should().BeApproximately(up, Tol, $"{held}, period {i + 1}");
                total += up;
            }

            total.Should().BeGreaterThan(0);
        }

        // The case with penalties has some to conserve.
        (child["IO"].Sum(c => c.PrepaymentPenalty) > 0).Should().Be(penalties);
    }

    // ------------------------------------------------------------------------------------- trees

    /// <summary>A pass-through trust: one class, P{name}, bearing its group's rate.</summary>
    private static DealDto Trust(string name, double original = ChildPool) => new()
    {
        DealName = name, WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
        Tranches = new List<TrancheDto> { Class($"P{name}", original, ChildFirstPay) },
        UnifiedWaterfall = new UnifiedWaterfallDto { ExecutionOrder = Order, Steps = Steps(new[] { $"P{name}" }, new[] { $"P{name}" }) }
    };

    /// <summary>A holding of <paramref name="fraction" /> of a trust's one class; <paramref name="tag" /> for a trust on loans.</summary>
    private static UnderlyingDealDto Holds(DealDto child, double fraction = 1.0, string? tag = null) => new()
    {
        Deal = child, CollateralGroup = tag,
        Holdings = new List<HoldingDto> { new() { Class = $"P{child.DealName}", Fraction = fraction } }
    };

    /// <summary>Group 1 of <paramref name="deal" /> holds <paramref name="u" />.</summary>
    private static DealDto Holding(DealDto deal, UnderlyingDealDto u)
    {
        deal.UnifiedWaterfall!.Underlying = new List<UnderlyingDealDto> { u };
        return deal;
    }

    /// <summary>A group of its own in <paramref name="deal" />, with one class, holding <paramref name="u" />.</summary>
    private static void AddGroup(DealDto deal, string groupNum, double original, UnderlyingDealDto u)
    {
        var cls = $"P{deal.DealName}_{groupNum}";
        deal.Tranches.Add(Class(cls, original, ChildFirstPay, order: deal.Tranches.Count));
        deal.UnifiedWaterfall!.Groups ??= new List<GroupWaterfallDto>();
        deal.UnifiedWaterfall.Groups.Add(new GroupWaterfallDto
            { GroupNum = groupNum, Steps = Steps(new[] { cls }, new[] { cls }), Underlying = new List<UnderlyingDealDto> { u } });
    }

    private static WaterfallRequest On(DealDto top, params (string Tag, double Scale)[] pools) => new()
    {
        ProjectionDate = ChildFirstPay.AddMonths(-1), Deal = top,
        CollateralCashflows = (pools.Length == 0 ? new[] { ("POOL", 1.0) } : pools)
            .SelectMany(p => ChildCollateral(p.Item1).Select(r => Scaled(r, p.Item2))).ToList()
    };

    private static PeriodCashflowDto Scaled(PeriodCashflowDto r, double k)
    {
        r.BeginBalance *= k; r.Balance *= k; r.ScheduledPrincipal *= k; r.UnscheduledPrincipal *= k;
        r.Interest *= k; r.NetInterest *= k;
        return r;
    }

    /// <summary>
    ///     A chain of pass-through trusts: L0 holds all of L1's class, which holds all of L2's, ... and the
    ///     last, L{levels}, holds the loans.
    /// </summary>
    internal static WaterfallRequest Chain(int levels, Action<List<DealDto>>? edit = null)
    {
        var deals = Enumerable.Range(0, levels + 1).Select(k => Trust($"L{k}")).ToList();
        for (var k = 0; k < levels; k++)
            Holding(deals[k], Holds(deals[k + 1], tag: k + 1 == levels ? "POOL" : null));
        edit?.Invoke(deals);
        return On(deals[0]);
    }

    /// <summary>A class pays its fraction of the pool each period: principal and interest, to 1e-6.</summary>
    private static void PaysItsShareOfThePool(List<TrancheCashflowDto> cfs, double share)
    {
        var pool = ChildCollateral();
        cfs.Should().HaveCount(pool.Count);
        for (var i = 0; i < pool.Count; i++)
        {
            var label = $"period {i + 1}";
            (cfs[i].ScheduledPrincipal + cfs[i].UnscheduledPrincipal)
                .Should().BeApproximately(share * (pool[i].ScheduledPrincipal + pool[i].UnscheduledPrincipal), Tol, label);
            cfs[i].Interest.Should().BeApproximately(share * pool[i].Interest, Tol, label);
            cfs[i].Balance.Should().BeApproximately(share * pool[i].Balance, Tol, label);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(12)]
    [InlineData(32)]
    public void A_chain_passes_the_loans_through_every_level(int levels)
    {
        var response = Ok(Chain(levels));
        PaysItsShareOfThePool(response.TrancheCashflows["PL0"], 1.0);

        response.UnderlyingCashflows!.Select(h => (h.Holder, h.DealName)).Should()
            .Equal(Enumerable.Range(1, levels).Select(k => ($"L{k - 1}", $"L{k}")), "every holding, top down");
        response.UnderlyingDeals!.Keys.Should().Equal(Enumerable.Range(1, levels).Select(k => $"L{k}"));
        for (var k = 1; k <= levels; k++)
            PaysItsShareOfThePool(response.UnderlyingDeals[$"L{k}"].TrancheCashflows[$"PL{k}"], 1.0);
    }

    [Fact]
    public void A_chain_deeper_than_the_ceiling_is_refused_before_any_waterfall_runs()
    {
        Refusal(Chain(UnderlyingWaterfall.MaxDepth + 1)).Should()
            .Contain($"L0 -> L1 -> L2").And.Contain($"-> L33 runs at least 33 trusts deep, more than the 32 the engine runs");
    }

    [Fact]
    public void A_chain_that_returns_to_a_deal_is_refused()
    {
        Refusal(Chain(3, deals => deals[3].DealName = "L1")).Should().Contain("returns to L1 (L0 -> L1 -> L2 -> L1)");
    }

    /// <summary>
    ///     A diamond: T's group 1 holds all of A's class and its group 2 all of B's; A holds 60% of C's class
    ///     and B the other 40%; C is on the loans.
    /// </summary>
    private static WaterfallRequest Diamond(Action<DealDto>? editC = null)
    {
        var c = Trust("C");
        editC?.Invoke(c);
        var a = Holding(Trust("A", 0.6 * ChildPool), Holds(c, 0.6, "POOL"));
        var b = Holding(Trust("B", 0.4 * ChildPool), Holds(c, 0.4, "POOL"));
        var t = Holding(Trust("T", 0.6 * ChildPool), Holds(a));
        AddGroup(t, "2", 0.4 * ChildPool, Holds(b));
        return On(t);
    }

    [Fact]
    public void A_diamond_runs_the_shared_deal_once_and_each_side_is_paid_its_share()
    {
        var response = Ok(Diamond());
        PaysItsShareOfThePool(response.TrancheCashflows["PT"], 0.6);
        PaysItsShareOfThePool(response.TrancheCashflows["PT_2"], 0.4);

        response.UnderlyingCashflows!.Select(h => (h.Holder, h.GroupNum, h.DealName, h.Holdings.Single().Fraction)).Should()
            .Equal(("T", "1", "A", 1.0), ("T", "2", "B", 1.0), ("A", "1", "C", 0.6), ("B", "1", "C", 0.4));
        response.UnderlyingDeals!.Keys.Should().Equal(new[] { "A", "B", "C" }, "the deal both sides hold is run, and reported, once");
        PaysItsShareOfThePool(response.UnderlyingDeals["C"].TrancheCashflows["PC"], 1.0);
        PaysItsShareOfThePool(response.UnderlyingDeals["A"].TrancheCashflows["PA"], 0.6);
        PaysItsShareOfThePool(response.UnderlyingDeals["B"].TrancheCashflows["PB"], 0.4);
    }

    /// <summary>The diamond with C stated once, in the request's underlyingDeals, and held by name on both sides.</summary>
    private static WaterfallRequest DiamondByName(Action<WaterfallRequest>? edit = null)
    {
        var request = Diamond();
        var sides = new[] { request.Deal.UnifiedWaterfall!.Underlying![0], request.Deal.UnifiedWaterfall.Groups![0].Underlying![0] };
        var c = sides[0].Deal!.UnifiedWaterfall!.Underlying![0];
        request.UnderlyingDeals = new List<UnderlyingDealDto> { new() { Deal = c.Deal, CollateralGroup = c.CollateralGroup } };
        foreach (var side in sides)
        {
            var held = side.Deal!.UnifiedWaterfall!.Underlying![0];
            side.Deal.UnifiedWaterfall.Underlying[0] = new UnderlyingDealDto { DealName = "C", Holdings = held.Holdings };
        }

        edit?.Invoke(request);
        return request;
    }

    private static UnderlyingDealDto ASide(WaterfallRequest r) => r.Deal.UnifiedWaterfall!.Underlying![0].Deal!.UnifiedWaterfall!.Underlying![0];

    [Fact]
    public void A_deal_held_by_name_is_paid_exactly_as_one_stated_inline()
    {
        var inline = JsonSerializer.Serialize(Ok(Diamond()), ApiJson.Options);
        JsonSerializer.Serialize(Ok(DiamondByName()), ApiJson.Options).Should().Be(inline);
    }

    [Fact]
    public void A_holding_by_name_of_a_deal_underlyingDeals_does_not_state_is_refused()
    {
        Refusal(DiamondByName(r => ASide(r).DealName = "Q")).Should().Contain("Deal A: group 1 holds Q by name, which underlyingDeals does not state");
    }

    [Fact]
    public void A_holding_by_name_that_restates_the_deals_collateral_group_is_refused()
    {
        Refusal(DiamondByName(r => ASide(r).CollateralGroup = "POOL")).Should().Contain("State those once, in its underlyingDeals entry");
    }

    [Fact]
    public void A_holding_stating_both_a_deal_and_a_deal_name_is_refused()
    {
        Refusal(DiamondByName(r => ASide(r).Deal = Trust("C"))).Should().Contain("states both a deal and a dealName");
    }

    [Fact]
    public void An_underlyingDeals_entry_no_group_holds_is_refused()
    {
        Refusal(DiamondByName(r => r.UnderlyingDeals!.Add(new UnderlyingDealDto { Deal = Trust("Q"), CollateralGroup = "QPOOL" })))
            .Should().Contain("underlyingDeals states Q, which no group in its tree holds");
    }

    // ------------------------------------------------- a mixed group: pools and Underlying Certificates as subgroups

    private const double Pool2A = 20_000_000;

    /// <summary>
    ///     The parent's group 2 as a mixed Trust Asset Group: its own pool as Subgroup 2A (rows stated with their
    ///     subgroup) and 100% of the child's BC as Subgroup 2B (the holding states its subgroup). Class PA is paid
    ///     first, then VK, VL, ZC; SB is an interest-only class on Subgroup 2B's balance ("100% of the Subgroup 2B
    ///     Trust Assets").
    /// </summary>
    private static WaterfallRequest MixedBySubgroup(Action<WaterfallRequest>? edit = null) => Request(r =>
    {
        r.CollateralCashflows.AddRange(GroupOneCollateral().Select(row =>
        {
            var k = Pool2A / Pool1;
            return new PeriodCashflowDto
            {
                Period = row.Period, CashflowDate = row.CashflowDate, GroupNum = "2", Subgroup = "2A",
                BeginBalance = row.BeginBalance * k, Balance = row.Balance * k, ScheduledPrincipal = row.ScheduledPrincipal * k,
                UnscheduledPrincipal = row.UnscheduledPrincipal * k, Interest = row.Interest * k,
                NetInterest = row.NetInterest * k, Wac = row.Wac, NetWac = row.NetWac
            };
        }));
        r.Deal.Tranches.Add(Class("PA", Pool2A, ParentFirstPay, 4.0, order: 6));
        var sb = Class("SB", Bc, ParentFirstPay, 0.5, "IO", order: 7);
        sb.PayFrom = "Notional";
        sb.NotionalReference = "SUBGROUP_2B";
        r.Deal.Tranches.Add(sb);
        var g2 = r.Deal.UnifiedWaterfall!.Groups!.Single(g => g.GroupNum == "2");
        var stack = new[] { "PA", "VK", "VL", "ZC" };
        g2.Steps = Steps(stack.Append("SB").ToArray(), stack, "ZC", stack);
        g2.Underlying![0].Subgroup = "2B";
        edit?.Invoke(r);
    });

    [Fact]
    public void A_holding_stating_a_subgroup_mints_its_rows_as_that_subgroup_of_the_group()
    {
        var r = Ok(MixedBySubgroup());
        var held = r.UnderlyingCashflows!.Single(u => u.GroupNum == "2");
        held.Subgroup.Should().Be("2B");
        held.GroupCollateral.Should().OnlyContain(row => row.GroupNum == "2" && row.Subgroup == "2B");

        // SB's notional is Subgroup 2B's balance: the held BC, not the group's pools and certificates together.
        var sb = r.TrancheCashflows["SB"];
        var byDate = held.GroupCollateral.ToDictionary(row => (row.CashflowDate.Year, row.CashflowDate.Month));
        var compared = 0;
        foreach (var c in sb.Where(c => byDate.ContainsKey((c.CashflowDate.Year, c.CashflowDate.Month))))
        {
            var bc = byDate[(c.CashflowDate.Year, c.CashflowDate.Month)];
            c.Balance.Should().BeApproximately(bc.Balance, 1e-4, $"{c.CashflowDate:yyyy-MM}");
            compared++;
        }

        compared.Should().BeGreaterThan(100);
    }

    [Fact]
    public void A_mixed_group_is_paid_exactly_as_if_its_subgroup_rows_had_been_posted_to_it()
    {
        // Nested: the certificates minted as Subgroup 2B. Posted: the same rows stated by hand beside 2A's.
        var nested = Ok(MixedBySubgroup());
        var posted = Ok(MixedBySubgroup(r =>
        {
            r.CollateralCashflows = r.CollateralCashflows.Where(row => row.GroupNum is "1" or "2")
                .Concat(nested.UnderlyingCashflows!.Single(u => u.GroupNum == "2").GroupCollateral)
                .Concat(nested.UnderlyingCashflows!.Single(u => u.GroupNum == "3").GroupCollateral).ToList();
            foreach (var g in r.Deal.UnifiedWaterfall!.Groups!)
                g.Underlying = null;
        }));
        JsonSerializer.Serialize(posted.TrancheCashflows, ApiJson.Options)
            .Should().Be(JsonSerializer.Serialize(nested.TrancheCashflows, ApiJson.Options));
    }

    [Fact]
    public void A_held_deals_subgroup_named_as_the_holders_is_its_own()
    {
        // The child's collateral is its own Subgroup 2A, beside the parent's Subgroup 2A: BC's rate is the net WAC
        // of the child's. Read from the parent's pool it would be another rate; found in both, a refusal.
        WaterfallRequest OnSubgroup(string name) => MixedBySubgroup(r =>
        {
            foreach (var row in r.CollateralCashflows.Where(c => c.GroupNum == ChildRows))
                row.Subgroup = name;
            var child = r.Deal.UnifiedWaterfall!.Groups!.Single(g => g.GroupNum == "2").Underlying![0].Deal!;
            var bk = child.Tranches.Single(t => t.TrancheName == "BK");
            bk.CouponType = "Formula";
            bk.FixedCoupon = null;
            bk.CouponFormula = $"SUBGROUP_NET_WAC('{name}') / 2";
        });

        var shared = Ok(OnSubgroup("2A"));
        var apart = Ok(OnSubgroup("9A"));

        shared.TrancheCashflows.Should().BeEquivalentTo(apart.TrancheCashflows, o => o.WithStrictOrdering());
        shared.UnderlyingDeals.Should().BeEquivalentTo(apart.UnderlyingDeals, o => o.WithStrictOrdering());
        double NetWac(IEnumerable<PeriodCashflowDto> rows) => rows.First().NetInterest / rows.First().BeginBalance * 1200;
        var childs = NetWac(ChildCollateral());
        childs.Should().NotBeApproximately(NetWac(GroupOneCollateral()), 0.01);
        shared.UnderlyingDeals!.Values.Single().TrancheCashflows["BK"].First().Coupon.Should()
            .BeApproximately(childs / 2, 1e-6);
    }

    [Fact]
    public void A_subgroup_holding_beside_own_rows_stating_no_subgroup_is_refused()
    {
        Refusal(MixedBySubgroup(r =>
        {
            foreach (var row in r.CollateralCashflows.Where(row => row.GroupNum == "2"))
                row.Subgroup = null;
        })).Should().Contain("group 2's underlying certificates are its subgroup 2B, and rows of its own state no subgroup");
    }

    [Fact]
    public void A_subgroup_the_groups_own_rows_state_too_is_refused()
    {
        Refusal(MixedBySubgroup(r =>
        {
            foreach (var row in r.CollateralCashflows.Where(row => row.GroupNum == "2"))
                row.Subgroup = "2B";
        })).Should().Contain("its subgroup 2B, which rows of its own state too");
    }

    [Fact]
    public void A_group_stating_a_subgroup_for_some_holdings_and_not_others_is_refused()
    {
        Refusal(MixedBySubgroup(r =>
        {
            var g2 = r.Deal.UnifiedWaterfall!.Groups!.Single(g => g.GroupNum == "2");
            g2.Underlying!.Add(Holding(ChildDeal(), ("AC", 0.5)));
        })).Should().Contain("group 2's underlying deals state a subgroup for some holdings and not others");
    }

    /// <summary>
    ///     2025-071 Group 6's shape: a mixed group whose Underlying Certificates are interest-only classes. Group 2
    ///     is its own pool as Subgroup 2A and half the child's IO strip as Subgroup 2B. PA is paid the group's
    ///     principal; IQ is an IO on "100% of the Subgroup 2B Trust Assets" (the held notional); IP an IO on "50%
    ///     of the Subgroup 2A Trust Assets".
    /// </summary>
    private static WaterfallRequest MixedIo(Action<WaterfallRequest>? edit = null) => MixedBySubgroup(r =>
    {
        var g2 = r.Deal.UnifiedWaterfall!.Groups!.Single(g => g.GroupNum == "2");
        var held = Holding(ChildDeal(), ("IO", IoHeld));
        held.Subgroup = "2B";
        g2.Underlying = new List<UnderlyingDealDto> { held };
        // Group 3 held the other half of the strip; group 2 now holds this half, so group 3 holds the AC class.
        r.Deal.UnifiedWaterfall.Groups!.Single(g => g.GroupNum == "3").Underlying![0].Holdings =
            new List<HoldingDto> { new() { Class = "IO", Fraction = 1 - IoHeld } };
        r.Deal.Tranches.RemoveAll(t => t.TrancheName is "VK" or "VL" or "ZC" or "VC" or "SB");
        r.Deal.ExchangeShares = null;
        var iq = Class("IQ", IoHeld * ChildPool, ParentFirstPay, IoCoupon, "IO", order: 8);
        iq.PayFrom = "Notional";
        iq.NotionalReference = "SUBGROUP_2B";
        var ip = Class("IP", 0.5 * Pool2A, ParentFirstPay, 1.0, "IO", order: 9);
        ip.PayFrom = "Notional";
        ip.NotionalReference = "SUBGROUP_2A";
        r.Deal.Tranches.AddRange(new[] { iq, ip });
        g2.Steps = Steps(new[] { "PA", "IQ", "IP" }, new[] { "PA" });
        r.Deal.UnifiedWaterfall.ExecutionOrder = Order; // no Z class is left
        r.Deal.Tranches.Single(t => t.TrancheName == "SI").OriginalBalance = (1 - IoHeld) * ChildPool;
        edit?.Invoke(r);
    });

    [Fact]
    public void An_interest_only_holding_as_a_subgroup_beside_the_groups_pools_is_a_notional_its_ios_follow()
    {
        var r = Ok(MixedIo());
        var minted = r.UnderlyingCashflows!.Single(u => u.GroupNum == "2").GroupCollateral;
        minted.Should().OnlyContain(row => row.Subgroup == "2B" && row.Notional == true &&
                                           row.ScheduledPrincipal == 0 && row.UnscheduledPrincipal == 0);
        var month = (DateTime d) => (d.Year, d.Month);
        var held = minted.ToDictionary(row => month(row.CashflowDate));
        var pools = MixedIo().CollateralCashflows.Where(row => row.GroupNum == "2")
            .ToDictionary(row => month(row.CashflowDate));
        var compared = 0;
        foreach (var iq in r.TrancheCashflows["IQ"].Where(c => held.ContainsKey(month(c.CashflowDate))))
        {
            // IQ's notional is the held notional, falling as the strip's does, with no principal behind it.
            iq.Balance.Should().BeApproximately(held[month(iq.CashflowDate)].Balance, 1e-4, $"{iq.CashflowDate:yyyy-MM}");
            compared++;
        }

        compared.Should().BeGreaterThan(100);
        foreach (var pa in r.TrancheCashflows["PA"].Where(c => pools.ContainsKey(month(c.CashflowDate))))
        {
            // The group's principal is its pools' alone: the held notional adds none.
            var pool = pools[month(pa.CashflowDate)];
            (pa.ScheduledPrincipal + pa.UnscheduledPrincipal).Should().BeApproximately(
                pool.ScheduledPrincipal + pool.UnscheduledPrincipal, 1e-4, $"{pa.CashflowDate:yyyy-MM}");
        }

        foreach (var ip in r.TrancheCashflows["IP"].Where(c => pools.ContainsKey(month(c.CashflowDate))))
            ip.Balance.Should().BeApproximately(0.5 * pools[month(ip.CashflowDate)].Balance, 1e-4);
    }

    [Fact]
    public void A_mixed_group_of_a_notional_subgroup_is_paid_exactly_as_if_its_rows_had_been_posted()
    {
        var nested = Ok(MixedIo());
        var posted = Ok(MixedIo(r =>
        {
            r.CollateralCashflows = r.CollateralCashflows.Where(row => row.GroupNum is "1" or "2")
                .Concat(nested.UnderlyingCashflows!.Single(u => u.GroupNum == "2").GroupCollateral)
                .Concat(nested.UnderlyingCashflows!.Single(u => u.GroupNum == "3").GroupCollateral).ToList();
            foreach (var g in r.Deal.UnifiedWaterfall!.Groups!)
                g.Underlying = null;
        }));
        JsonSerializer.Serialize(posted.TrancheCashflows, ApiJson.Options)
            .Should().Be(JsonSerializer.Serialize(nested.TrancheCashflows, ApiJson.Options));
    }

    [Fact]
    public void A_subgroup_split_naming_a_notional_subgroup_is_refused()
    {
        Refusal(MixedIo(r =>
        {
            var g2 = r.Deal.UnifiedWaterfall!.Groups!.Single(g => g.GroupNum == "2");
            var split = new PayableStructureDto
            {
                Type = "SUBGROUP_SPLIT",
                SubgroupShares = new List<Dictionary<string, double>> { new() { ["2A"] = 100, ["2B"] = 100 } },
                Children = new List<PayableStructureDto> { new() { Type = "SINGLE", Tranche = "PA" } }
            };
            foreach (var s in g2.Steps.Where(s => s.Type == "PRINCIPAL"))
                s.Default = split;
        })).Should().Contain("names subgroup 2B, which is interest-only classes held: it pays no principal to split");
    }

    [Fact]
    public void A_notional_row_stating_no_subgroup_or_principal_is_refused()
    {
        var row = (Action<PeriodCashflowDto> edit) => Refusal(MixedBySubgroup(r =>
        {
            r.Deal.UnifiedWaterfall!.Groups!.Single(g => g.GroupNum == "2").Underlying = null;
            var first = r.CollateralCashflows.First(c => c.GroupNum == "2");
            first.Notional = true;
            first.ScheduledPrincipal = first.UnscheduledPrincipal = 0;
            edit(first);
        }));
        row(c => c.Subgroup = null).Should().Contain("is a notional and states no subgroup");
        row(c => c.UnscheduledPrincipal = 5).Should().Contain("is a notional and states principal");
    }

    [Fact]
    public void A_subgroup_on_an_underlyingDeals_entry_is_refused()
    {
        Refusal(DiamondByName(r => r.UnderlyingDeals![0].Subgroup = "1B"))
            .Should().Contain("states a holding (dealName, holdings or subgroup)");
    }

    [Fact]
    public void A_holding_by_name_states_its_subgroup_on_the_holding()
    {
        // Held by name, the subgroup is the holding's, and its rows carry it as an inline holding's do. A group
        // of no rows of its own and no subgroup reference is paid as without it.
        var plain = Ok(DiamondByName());
        var r = Ok(DiamondByName(r => ASide(r).Subgroup = "1B"));
        var a = r.UnderlyingCashflows!.Single(u => u.Holder == "A");
        a.Subgroup.Should().Be("1B");
        a.GroupCollateral.Should().OnlyContain(row => row.Subgroup == "1B");
        JsonSerializer.Serialize(r.TrancheCashflows, ApiJson.Options)
            .Should().Be(JsonSerializer.Serialize(plain.TrancheCashflows, ApiJson.Options));
    }

    [Fact]
    public void An_underlyingDeals_entry_stating_a_holding_or_stated_twice_is_refused()
    {
        Refusal(DiamondByName(r => r.UnderlyingDeals![0].Holdings.Add(new HoldingDto { Class = "PC", Fraction = 1 })))
            .Should().Contain("underlyingDeals' entry C states a holding");
        Refusal(DiamondByName(r => r.UnderlyingDeals!.Add(r.UnderlyingDeals[0]))).Should().Contain("underlyingDeals states C twice");
    }

    [Fact]
    public void A_diamond_whose_shared_deal_returns_to_one_side_is_refused()
    {
        // C holds a deal named A: T -> A -> C -> A.
        Refusal(Diamond(c => Holding(c, Holds(Trust("A"), tag: "POOL")))).Should()
            .Contain("returns to A (T -> A -> C -> A)").And.Contain("A deal cannot hold itself");
    }

    [Fact]
    public void A_diamond_whose_shared_deal_is_stated_differently_on_each_side_is_refused()
    {
        var request = Diamond();
        var bSide = request.Deal.UnifiedWaterfall!.Groups![0].Underlying![0].Deal.UnifiedWaterfall!.Underlying![0];
        bSide.Deal = Trust("C", 0.9 * ChildPool);
        Refusal(request).Should().Contain("underlying C is held in two places and stated differently");
    }

    [Fact]
    public void Two_deals_whose_loans_carry_the_same_group_are_refused()
    {
        var a = Holding(Trust("A"), Holds(Trust("C"), tag: "POOL"));
        var t = Holding(Trust("T"), Holds(a));
        AddGroup(t, "2", ChildPool, Holds(Trust("D"), tag: "POOL"));
        Refusal(On(t)).Should().Contain("the collateral rows of group POOL are claimed by two different underlying deals (C and D)");
    }

    [Fact]
    public void Rows_of_a_trust_further_down_carrying_one_of_a_deals_own_groups_are_refused()
    {
        // L0 has a group 2 of its own; L2's loans are tagged "2", which L1 would hand up through L0 as L0's group 2.
        Refusal(Chain(2, deals =>
            {
                AddGroup(deals[0], "2", ChildPool, Holds(Trust("Z"), tag: "ZPOOL"));
                deals[1].UnifiedWaterfall!.Underlying![0].CollateralGroup = "2";
            }))
            .Should().Contain("Deal L0: rows of a trust below it carry group 2, which is one of L0's own groups");
    }

    [Fact]
    public void A_deal_held_shallow_and_deep_is_refused_where_its_deepest_path_passes_the_ceiling()
    {
        // T's group 1 holds X, on Y, on the loans (two trusts down). T's group 2 holds L1 -> ... -> L31 -> X:
        // the same X, whose loans are then 33 trusts below T.
        var x = Holding(Trust("X"), Holds(Trust("Y"), tag: "POOL"));
        var chain = Enumerable.Range(1, 31).Select(k => Trust($"L{k}")).ToList();
        for (var k = 0; k < chain.Count; k++)
            Holding(chain[k], Holds(k + 1 < chain.Count ? chain[k + 1] : x));
        var t = Holding(Trust("T"), Holds(x));
        AddGroup(t, "2", ChildPool, Holds(chain[0]));
        Refusal(On(t)).Should().Contain("-> L31 -> X runs at least 33 trusts deep");

        // One trust shallower, the same tree runs: X (and Y below it) is run once for both paths.
        chain[^2].UnifiedWaterfall!.Underlying![0] = Holds(x);
        chain.RemoveAt(chain.Count - 1);
        var response = Ok(On(t));
        PaysItsShareOfThePool(response.TrancheCashflows["PT"], 1.0);
        PaysItsShareOfThePool(response.TrancheCashflows["PT_2"], 1.0);
        response.UnderlyingCashflows!.Where(h => h.DealName == "X").Select(h => h.Holder).Should().Equal("T", "L30");
        response.UnderlyingDeals!.Keys.Should().HaveCount(32).And.OnlyHaveUniqueItems().And.Contain(new[] { "X", "Y" });
    }

    [Fact]
    public void A_chain_at_the_ceiling_reads_and_writes_as_json_in_either_key_case()
    {
        var json = JsonSerializer.Serialize(Chain(UnderlyingWaterfall.MaxDepth), ApiJson.Options);
        var snake = json.Replace("\"dealName\"", "\"deal_name\"").Replace("\"collateralGroup\"", "\"collateral_group\"");
        var normalized = ApiJson.NormalizeKeys(snake);
        normalized.Should().NotContain("deal_name", "a body nested this deep is still normalized, not passed over");
        var request = JsonSerializer.Deserialize<WaterfallRequest>(normalized, ApiJson.Options)!;
        var response = Ok(request);
        JsonSerializer.Serialize(response, ApiJson.Options).Should().Contain("\"L32\":{\"trancheCashflows\"");
    }

    // ----------------------------------------------------------------------------------- refusals

    [Fact]
    public void The_cli_refuses_a_deal_with_an_underlying_rather_than_build_it_without_one()
    {
        var build = typeof(GraamFlows.Cli.Services.WaterfallRunner)
            .GetMethod("BuildDeal", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var act = () => build.Invoke(null, new object?[] { Request().Deal, ChildFirstPay.AddMonths(-1), null });
        act.Should().Throw<System.Reflection.TargetInvocationException>()
            .WithInnerException<InvalidOperationException>().WithMessage("*POST /api/waterfall*");
    }


    private static UnderlyingDealDto G2(WaterfallRequest r) => r.Deal.UnifiedWaterfall!.Groups![0].Underlying![0];

    [Fact]
    public void A_held_class_the_child_does_not_state_is_refused()
    {
        Refusal(Request(r => G2(r).Holdings[0].Class = "BZ")).Should().Contain("class 'BZ'");
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.5)]
    [InlineData(-0.2)]
    [InlineData(double.NaN)]
    public void A_fraction_outside_zero_to_one_is_refused(double fraction)
    {
        Refusal(Request(r => G2(r).Holdings[0].Fraction = fraction)).Should().Contain("at most 1");
    }

    // ------------------------------------------------------------------------------- mixed groups

    /// <summary>
    ///     A mixed group: MIXED's one group has a pool of its own (group 1's loans, 50m) and holds 50% of the
    ///     child's BC. Its one class, M, bears the group's net WAC and pays it through.
    /// </summary>
    private static WaterfallRequest Mixed(Action<WaterfallRequest>? edit = null)
    {
        var request = new WaterfallRequest
        {
            ProjectionDate = ChildFirstPay.AddMonths(-1),
            CollateralCashflows = GroupOneCollateral().Concat(ChildCollateral()).ToList(),
            Deal = new DealDto
            {
                DealName = "MIXED", WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
                Tranches = new List<TrancheDto> { Class("M", Pool1 + 0.5 * Bc, ParentFirstPay) },
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    ExecutionOrder = Order, Steps = Steps(new[] { "M" }, new[] { "M" }),
                    Underlying = new List<UnderlyingDealDto> { Holding(ChildDeal(), ("BC", 0.5)) }
                }
            }
        };
        edit?.Invoke(request);
        return request;
    }

    [Fact]
    public void A_group_of_a_pool_and_half_a_child_class_is_paid_the_pools_cash_plus_half_the_classs_to_1e6()
    {
        var m = Ok(Mixed()).TrancheCashflows["M"];
        var pool = GroupOneCollateral();
        var bc = ChildReference().TakeWhile(c => c.BcBegin > 0).ToList();
        m.Should().HaveCount(Math.Max(pool.Count, bc.Count));
        for (var i = 0; i < m.Count; i++)
        {
            var label = $"period {i + 1}";
            var (poolPrin, poolInt, poolBal) = i < pool.Count
                ? (pool[i].ScheduledPrincipal + pool[i].UnscheduledPrincipal, pool[i].NetInterest, pool[i].Balance)
                : (0.0, 0.0, 0.0);
            var (bcPrin, bcInt, bcBal) = i < bc.Count ? (bc[i].BcPrincipal, bc[i].BcInterest, bc[i].BcEnd) : (0.0, 0.0, 0.0);
            (m[i].ScheduledPrincipal + m[i].UnscheduledPrincipal).Should().BeApproximately(poolPrin + 0.5 * bcPrin, Tol, label);
            m[i].Interest.Should().BeApproximately(poolInt + 0.5 * bcInt, Tol, label);
            m[i].Balance.Should().BeApproximately(poolBal + 0.5 * bcBal, Tol, label);
        }
    }

    [Fact]
    public void A_mixed_groups_collateral_is_its_own_rows_plus_its_holdings_reported_apart()
    {
        var response = Ok(Mixed(r => r.IncludeCollateralCashflows = true));
        var held = response.UnderlyingCashflows!.Single().GroupCollateral;
        var pool = GroupOneCollateral();
        var paid = response.CollateralCashflows!.Where(r => r.GroupNum == "1").OrderBy(r => r.CashflowDate).ToList();
        paid.Should().HaveCount(Math.Max(pool.Count, held.Count));
        for (var i = 0; i < paid.Count; i++)
        {
            var label = $"period {i + 1}";
            var own = i < pool.Count ? pool[i].BeginBalance : 0;
            var h = i < held.Count ? held[i].BeginBalance : 0;
            paid[i].BeginBalance.Should().BeApproximately(own + h, Tol, label);
        }

        held[0].BeginBalance.Should().BeApproximately(0.5 * Bc, Tol, "groupCollateral is the holdings' share alone");
    }

    [Fact]
    public void A_childs_mixed_group_is_tagged_and_paid_from_its_loans_and_its_holding()
    {
        // L1's one group has loans of its own (tagged POOLA, half the pool's size) and holds all of L2's class.
        var l2 = Trust("L2");
        var l1 = Holding(Trust("L1", 1.5 * ChildPool), Holds(l2, tag: "POOL"));
        var l0 = Holding(Trust("L0", 1.5 * ChildPool), Holds(l1, tag: "POOLA"));
        var response = Ok(On(l0, ("POOL", 1.0), ("POOLA", 0.5)));
        PaysItsShareOfThePool(response.TrancheCashflows["PL0"], 1.5);
        PaysItsShareOfThePool(response.UnderlyingDeals!["L1"].TrancheCashflows["PL1"], 1.5);
        PaysItsShareOfThePool(response.UnderlyingDeals!["L2"].TrancheCashflows["PL2"], 1.0);
    }

    [Fact]
    public void A_mixed_group_holding_an_interest_only_class_is_refused()
    {
        Refusal(Mixed(r => r.Deal.UnifiedWaterfall!.Underlying![0].Holdings[0].Class = "IO"))
            .Should().Contain("group 1 has loans of its own and holds interest-only classes");
    }

    [Fact]
    public void A_mixed_group_whose_loans_pay_on_another_day_of_the_month_is_refused()
    {
        Refusal(Mixed(r =>
            {
                foreach (var row in r.CollateralCashflows.Where(x => x.GroupNum == "1"))
                    row.CashflowDate = row.CashflowDate.AddDays(2);
            }))
            .Should().Contain("group 1's own loans pay on 2026-10-18 and its underlying certificates on 2026-10-16");
    }

    [Fact]
    public void A_tag_for_a_group_the_child_does_not_have_is_refused()
    {
        Refusal(Request(r =>
        {
            foreach (var g in r.Deal.UnifiedWaterfall!.Groups!)
            {
                g.Underlying![0].CollateralGroup = null;
                g.Underlying[0].CollateralGroups = new Dictionary<string, string> { ["1"] = ChildRows, ["7"] = "7:SYNTH_CHILD" };
            }
        })).Should().Contain("is modelled whole");
    }

    [Fact]
    public void A_group_holding_interest_only_and_principal_classes_has_the_principal_classes_balance_and_both_their_interest()
    {
        // Ginnie Mae 2014-034 holds 2013-155's Class AJ and its interest-only Class IB in one group.
        var response = Ok(Request(r => G2(r).Holdings.Add(new HoldingDto { Class = "IO", Fraction = 0.1 })));
        var group = response.UnderlyingCashflows!.Single(u => u.GroupNum == "2").GroupCollateral;
        var child = response.UnderlyingDeals!["SYNTH_CHILD"].TrancheCashflows;
        var (bc, io) = (child["BC"], child["IO"]);

        group.Count.Should().BeGreaterThan(100);
        for (var i = 0; i < group.Count; i++)
        {
            group[i].BeginBalance.Should().BeApproximately(bc[i].BeginBalance, 1e-6, "the notional is no balance");
            group[i].Balance.Should().BeApproximately(bc[i].Balance, 1e-6);
            group[i].Interest.Should().BeApproximately(bc[i].Interest + 0.1 * io[i].Interest, 1e-6);
            (group[i].ScheduledPrincipal + group[i].UnscheduledPrincipal).Should().BeApproximately(
                bc[i].ScheduledPrincipal + bc[i].UnscheduledPrincipal, 1e-6, "an interest-only class pays no principal");
        }

        group[0].NetWac.Should().BeApproximately(group[0].Interest * 1200 / group[0].BeginBalance, 1e-9);
    }

    [Fact]
    public void An_interest_only_class_paid_after_the_principal_class_beside_it_retires_is_refused()
    {
        // AC is the first class of the stack; the strip on the pool goes on after it.
        Refusal(Request(r =>
        {
            G2(r).Holdings[0].Class = "AC";
            G2(r).Holdings.Add(new HoldingDto { Class = "IO", Fraction = 0.1 });
        })).Should().Contain("after its principal classes have retired");
    }

    [Fact]
    public void Penalties_an_interest_only_class_collects_after_the_principal_class_beside_it_retires_are_paid_on()
    {
        // Ginnie Mae 2013-174: 2013-153's IB is paid 100% of the trust's penalties, those on its last class
        // among them, after the classes IB is a notional of, and AJ held beside it, have retired.
        var request = Penalized();
        foreach (var c in request.CollateralCashflows.Where(c => c.GroupNum == ChildRows && c.Period > 24))
            c.PrepaymentPenalty = 400;
        G2(request).Holdings[0].Class = "AC";
        G2(request).Holdings.Add(new HoldingDto { Class = "IO", Fraction = 0.1 });
        G2(request).Deal!.Tranches.Single(t => t.TrancheName == "IO").FixedCoupon = 0;
        request.Deal.UnifiedWaterfall!.Groups!.Single(g => g.GroupNum == "2").Steps!.Add(new WaterfallStepDto
            { Type = "PREPAYMENT_PENALTY", Shares = new() { new() { Tranche = "VK", Pct = 100 } } });
        var response = Ok(request);
        var held = response.UnderlyingCashflows!.Single(u => u.GroupNum == "2").GroupCollateral;
        var io = response.UnderlyingDeals!["SYNTH_CHILD"].TrancheCashflows["IO"];

        held.Where(r => r.BeginBalance < 0.01).Sum(r => r.PrepaymentPenalty).Should().BeGreaterThan(1, "the fixture has some");
        held.Sum(r => r.PrepaymentPenalty).Should().BeApproximately(0.1 * io.Sum(c => c.PrepaymentPenalty), Tol);
        response.TrancheCashflows["VK"].Sum(c => c.PrepaymentPenalty)
            .Should().BeApproximately(held.Sum(r => r.PrepaymentPenalty), Tol, "each is paid to the parent's class");
    }

    [Fact]
    public void A_child_whose_loans_are_not_in_the_collateral_is_refused()
    {
        Refusal(Request(r => r.CollateralCashflows = GroupOneCollateral())).Should().Contain("has no collateral rows");
    }

    [Fact]
    public void A_child_tagged_as_one_of_the_parents_groups_is_refused()
    {
        Refusal(Request(r =>
        {
            foreach (var g in r.Deal.UnifiedWaterfall!.Groups!)
                g.Underlying![0].CollateralGroup = "1";
        })).Should().Contain("one of SYNTH_PARENT's own groups");
    }

    [Fact]
    public void A_child_stated_differently_by_two_groups_is_refused()
    {
        Refusal(Request(r =>
        {
            var g3 = r.Deal.UnifiedWaterfall!.Groups![1].Underlying![0];
            g3.CurrentBalances = new Dictionary<string, double>(g3.CurrentBalances!) { ["AC"] = 40_000_000 };
        })).Should().Contain("stated differently");
    }

    [Fact]
    public void A_current_balance_for_a_class_the_child_does_not_state_is_refused()
    {
        Refusal(Request(r =>
        {
            foreach (var g in r.Deal.UnifiedWaterfall!.Groups!)
                g.Underlying![0].CurrentBalances!["XX"] = 1.0;
        })).Should().Contain("class 'XX'");
    }

    [Fact]
    public void A_childs_own_refusal_is_reported_under_the_parent()
    {
        Refusal(Request(r =>
        {
            var child = G2(r).Deal;
            child.UnifiedWaterfall!.Steps.RemoveAll(s => s.Type == "WRITEDOWN");
        })).Should().Contain("SYNTH_PARENT's underlying SYNTH_CHILD").And.Contain("WRITEDOWN");
    }
}

/// <summary>A deep chain as a caller meets it on /api/waterfall: JSON text in snake_case, through the whole app.</summary>
public class UnderlyingWaterfallHttpTests : IClassFixture<Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public UnderlyingWaterfallHttpTests(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory)
    {
        _client = factory.CreateClient();
    }

    private async Task<(System.Net.HttpStatusCode Status, string Body)> Post(int levels)
    {
        var json = JsonSerializer.Serialize(UnderlyingWaterfallTests.Chain(levels), ApiJson.Options)
            .Replace("\"dealName\"", "\"deal_name\"").Replace("\"collateralGroup\"", "\"collateral_group\"");
        var response = await _client.PostAsync("/api/waterfall", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_chain_at_the_ceiling_is_run()
    {
        var (status, body) = await Post(UnderlyingWaterfall.MaxDepth);
        status.Should().Be(System.Net.HttpStatusCode.OK, body.Length > 2000 ? body[..2000] : body);
        body.Should().Contain("\"L32\":{\"trancheCashflows\"");
    }

    [Fact]
    public async Task A_chain_past_the_ceiling_is_refused_by_name_not_by_the_json_reader()
    {
        var (status, body) = await Post(UnderlyingWaterfall.MaxDepth + 1);
        status.Should().Be(System.Net.HttpStatusCode.BadRequest);
        body.Should().Contain("runs at least 33 trusts deep, more than the 32 the engine runs");
    }
}

using System.Text.Json;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Json;
using GraamFlows.Api.Models;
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
    private static WaterfallRequest Request(Action<WaterfallRequest>? edit = null)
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
        var bc = response.UnderlyingCashflows!.Single(u => u.GroupNum == "2").TrancheCashflows["BC"];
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
        var bc = response.UnderlyingCashflows!.Single(u => u.GroupNum == "2").TrancheCashflows["BC"];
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
        response.UnderlyingCashflows!.Select(u => (u.GroupNum, u.DealName)).Should()
            .BeEquivalentTo(new[] { ("2", "SYNTH_CHILD"), ("3", "SYNTH_CHILD") });
        response.UnderlyingCashflows![0].TrancheCashflows.Should().BeSameAs(response.UnderlyingCashflows[1].TrancheCashflows);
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
        JsonSerializer.Serialize(response, ApiJson.Options).Should().NotContain("underlying");
    }

    // ------------------------------------------------------------------------------------- chains

    /// <summary>
    ///     A chain of pass-through trusts: L0 holds all of L1's class, which holds all of L2's, ... and the
    ///     last, L{levels}, holds the loans. Each class bears its group's rate.
    /// </summary>
    private static WaterfallRequest Chain(int levels, Action<List<DealDto>>? edit = null)
    {
        var deals = new List<DealDto>();
        for (var k = 0; k <= levels; k++)
            deals.Add(new DealDto
            {
                DealName = $"L{k}", WaterfallType = "ComposableStructure", InterestTreatment = "Guaranteed",
                Tranches = new List<TrancheDto> { Class($"P{k}", ChildPool, ChildFirstPay) },
                UnifiedWaterfall = new UnifiedWaterfallDto { ExecutionOrder = Order, Steps = Steps(new[] { $"P{k}" }, new[] { $"P{k}" }) }
            });
        for (var k = 0; k < levels; k++)
            deals[k].UnifiedWaterfall!.Underlying = new List<UnderlyingDealDto>
            {
                new()
                {
                    Deal = deals[k + 1], CollateralGroup = k + 1 == levels ? "POOL" : null,
                    Holdings = new List<HoldingDto> { new() { Class = $"P{k + 1}", Fraction = 1.0 } }
                }
            };
        edit?.Invoke(deals);
        return new WaterfallRequest
        {
            ProjectionDate = ChildFirstPay.AddMonths(-1), CollateralCashflows = ChildCollateral("POOL"), Deal = deals[0]
        };
    }

    [Fact]
    public void A_chain_four_trusts_deep_passes_the_loans_through_every_level()
    {
        var response = Ok(Chain(4));
        var top = response.TrancheCashflows["P0"];
        var pool = ChildCollateral();
        for (var i = 0; i < pool.Count; i++)
        {
            var label = $"period {i + 1}";
            (top[i].ScheduledPrincipal + top[i].UnscheduledPrincipal)
                .Should().BeApproximately(pool[i].ScheduledPrincipal + pool[i].UnscheduledPrincipal, Tol, label);
            top[i].Interest.Should().BeApproximately(pool[i].Interest, Tol, label);
        }

        var level = response.UnderlyingCashflows!;
        foreach (var name in new[] { "L1", "L2", "L3", "L4" })
        {
            level.Single().DealName.Should().Be(name);
            level = level.Single().UnderlyingCashflows ?? new List<UnderlyingCashflowsDto>();
        }

        level.Should().BeEmpty();
    }

    [Fact]
    public void A_chain_five_trusts_deep_is_refused()
    {
        Refusal(Chain(5)).Should().Contain("deeper than 4 trusts");
    }

    [Fact]
    public void A_chain_that_returns_to_a_deal_is_refused()
    {
        Refusal(Chain(3, deals => deals[3].DealName = "L1")).Should().Contain("returns to L1");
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

    [Fact]
    public void A_group_with_underlying_certificates_and_loans_of_its_own_is_refused()
    {
        Refusal(Request(r => r.CollateralCashflows.AddRange(GroupOneCollateral().Select(p => { p.GroupNum = "2"; return p; }))))
            .Should().Contain("group 2 states underlying certificates and also has collateral rows of its own");
    }

    [Fact]
    public void A_group_holding_interest_only_and_principal_classes_is_refused()
    {
        Refusal(Request(r => G2(r).Holdings.Add(new HoldingDto { Class = "IO", Fraction = 0.1 })))
            .Should().Contain("both interest-only and principal classes");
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
        Refusal(Request(r => G2(r).CurrentBalances!["XX"] = 1.0)).Should().Contain("class 'XX'");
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

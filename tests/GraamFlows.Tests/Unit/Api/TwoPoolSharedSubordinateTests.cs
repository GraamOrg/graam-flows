using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     A prime jumbo shifting-interest deal of two mortgage pools: each pool's senior classes are
///     paid from that pool's loans, and one subordinate stack is paid from both. Each pool has its
///     own Senior Percentage and Senior Prepayment Percentage, but several of the document's tests
///     are struck on BOTH pools:
///     <list type="bullet">
///         <item>the Aggregate Subordinate Percentage (all subordinates over both pools) below a floor
///             sends every dollar of principal to the seniors;</item>
///         <item>"if the Senior Percentage of EITHER pool exceeds its original", both pools' Senior
///             Prepayment Percentage is 100%;</item>
///         <item>the optional clean-up call is on the aggregate pool.</item>
///     </list>
///     Built as two engine groups (group 2 <see cref="GroupWaterfallDto.SharesClasses" />), each
///     group stating its own variables (<see cref="GroupWaterfallDto.ComputedVariables" />,
///     graam-flows#229) and reading the other pool's classes and loans
///     (<c>BEGIN_BALANCE</c>, <c>GROUP_BEGIN_BALANCE</c>, graam-flows#227), with a deal-wide
///     (group "0") clean-up call (graam-flows#228). Every expected balance below is simulated
///     independently, period by period, from the collateral rows.
/// </summary>
public class TwoPoolSharedSubordinateTests
{
    private static readonly DateTime FirstPayDate = new(2026, 10, 25);

    // Each pool's seniors are 92% of it; the subordinates are 8% of both together.
    private const double Pool1 = 100_000_000, Pool2 = 80_000_000;
    private const double Senior1 = 92_000_000, Senior2 = 73_600_000;
    private const double B1 = 10_800_000, B2 = 3_600_000;
    private const double OriginalSeniorPct = 0.92;
    private const double Wac = 4.5, Coupon = 3.5;

    // Pool 1 prepays at about 15% CPR, pool 2 at about 10%: the pools' Senior Percentages part.
    private const double Sched = 0.002, Prepay1 = 0.0134, Prepay2 = 0.0087;

    private static PayableStructureDto Single(string name) => new() { Type = "SINGLE", Tranche = name };

    private static PayableStructureDto Seq(params PayableStructureDto[] children) =>
        new() { Type = "SEQ", Children = children.ToList() };

    private static PayableStructureDto Prorata(params string[] names) =>
        new() { Type = "PRORATA", Children = names.Select(Single).ToList() };

    private static TrancheDto Class(string name, double balance, int order, string group) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = "PI",
        CouponType = "Fixed", FixedCoupon = Coupon, SubordinationOrder = order, GroupNum = group,
        FirstPayDate = FirstPayDate, PayFrequency = 12, PayDay = FirstPayDate.Day, DayCount = "30/360"
    };

    private static readonly List<string> Order = new()
        { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" };

    /// <summary>
    ///     A pool's steps: its seniors and the subordinates take the Senior (Prepayment) Percentage
    ///     and the rest of each kind of principal (SHIFTI); a leg that is retired passes the rest to
    ///     the other (the Senior Prepayment Percentage is limited to what retires the seniors).
    /// </summary>
    private static List<WaterfallStepDto> Steps(string seniors)
    {
        var seniorLeg = Seq(Single(seniors), Prorata("B1", "B2"));
        var subordinateLeg = Seq(Prorata("B1", "B2"), Single(seniors));
        WaterfallStepDto Principal(string source, string variable) => new()
        {
            Type = "PRINCIPAL", Source = source,
            Default = new PayableStructureDto
                { Type = "SHIFTI", ShiftVariable = variable, Seniors = seniorLeg, Subordinates = subordinateLeg }
        };
        return new List<WaterfallStepDto>
        {
            new() { Type = "INTEREST", Structure = Seq(Single(seniors), Single("B1"), Single("B2")) },
            Principal("scheduled", "SeniorPct"),
            Principal("unscheduled", "SeniorPrepayPct"),
            Principal("recovery", "SeniorPrepayPct"),
            new() { Type = "WRITEDOWN", Structure = Seq(Single("B2"), Single("B1"), Single(seniors)) }
        };
    }

    private static ComputedVariableDto Var(string name, string formula) =>
        new() { Name = name, Rules = new List<ComputedVariableRuleDto> { new() { Formula = formula } } };

    /// <summary>The pool's own Senior Percentage: its seniors over its own loans.</summary>
    private static string OwnSeniorPct(string seniors) => $"MIN(1, BEGIN_BALANCE('{seniors}') / begin_balance)";

    private static WaterfallRequest Request(
        Func<string, List<ComputedVariableDto>> variables,
        List<PeriodCashflowDto>? collateral = null,
        Action<WaterfallRequest>? edit = null)
    {
        var request = new WaterfallRequest
        {
            ProjectionDate = FirstPayDate.AddMonths(-1),
            CollateralCashflows = collateral ?? Collateral(),
            Deal = new DealDto
            {
                DealName = "TWO_POOL_SHARED_SUBORDINATE_TEST",
                WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed",
                BalanceAtIssuance = Pool1 + Pool2,
                Tranches = new List<TrancheDto>
                {
                    Class("1A", Senior1, 0, "1"), Class("2A", Senior2, 0, "2"),
                    Class("B1", B1, 1, "1"), Class("B2", B2, 2, "1")
                },
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    ExecutionOrder = Order,
                    Steps = Steps("1A"),
                    ComputedVariables = variables("1"),
                    Groups = new List<GroupWaterfallDto>
                    {
                        new()
                        {
                            GroupNum = "2", SharesClasses = true, Steps = Steps("2A"),
                            ComputedVariables = variables("2")
                        }
                    }
                }
            }
        };
        edit?.Invoke(request);
        return request;
    }

    private static List<PeriodCashflowDto> Collateral(int lossPeriod = 0, double loss = 0) =>
        Pool("1", Pool1, Prepay1).Concat(Pool("2", Pool2, Prepay2, lossPeriod, loss)).ToList();

    /// <summary>
    ///     A level pool: <see cref="Sched" /> of the balance scheduled and <paramref name="prepay" />
    ///     prepaid each month; on <paramref name="lossPeriod" />, <paramref name="loss" /> defaults
    ///     and is liquidated with nothing recovered.
    /// </summary>
    private static List<PeriodCashflowDto> Pool(string group, double pool, double prepay,
        int lossPeriod = 0, double loss = 0)
    {
        var periods = new List<PeriodCashflowDto>();
        var balance = pool;
        for (var i = 0; i < 360 && balance > 1.0; i++)
        {
            var interest = balance * Wac / 1200;
            var s = i == 359 ? balance : balance * Sched;
            var u = i == 359 ? 0.0 : balance * prepay;
            var d = i + 1 == lossPeriod ? loss : 0.0;
            periods.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = FirstPayDate.AddMonths(i), GroupNum = group,
                BeginBalance = balance, Balance = balance - s - u - d,
                ScheduledPrincipal = s, UnscheduledPrincipal = u,
                DefaultedPrincipal = d, CollateralLoss = d,
                Interest = interest, NetInterest = interest, Wac = Wac
            });
            balance -= s + u + d;
        }

        return periods;
    }

    private static ActionResult<WaterfallResponse> Run(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request);

    private static WaterfallResponse Ok(WaterfallRequest request)
    {
        var result = Run(request).Result;
        if (result is BadRequestObjectResult bad)
            throw new Xunit.Sdk.XunitException(bad.Value?.ToString());
        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeOfType<WaterfallResponse>().Subject;
    }

    private static string Refusal(WaterfallRequest request)
    {
        var result = Run(request).Result;
        var message = result switch
        {
            BadRequestObjectResult bad => bad.Value?.ToString(),
            ObjectResult other when other.StatusCode >= 400 => other.Value?.ToString(),
            _ => null
        };
        message.Should().NotBeNull("the request should be refused");
        return message!;
    }

    // ---- the independent simulation ------------------------------------------------------------

    /// <summary>The classes' balances after each period: 1A, 2A, and B1 + B2.</summary>
    private sealed record Balances(double A1, double A2, double Subs);

    /// <summary>
    ///     What each pool pays its seniors of a kind of principal, from the balances the period
    ///     opened with: (Senior Percentage, Senior Prepayment Percentage).
    /// </summary>
    private delegate (double Sp, double Spp) Percentages(int pool, Balances open, double pool1Open, double pool2Open);

    /// <summary>
    ///     The deal run by hand: each period group 1 then group 2 splits its scheduled principal by
    ///     the Senior Percentage and its prepayments by the Senior Prepayment Percentage, a retired
    ///     leg passing the rest to the other; a loss writes down the subordinates.
    /// </summary>
    private static List<Balances> Simulate(List<PeriodCashflowDto> collateral, Percentages percentages)
    {
        var one = collateral.Where(p => p.GroupNum == "1").ToList();
        var two = collateral.Where(p => p.GroupNum == "2").ToList();
        var (a1, a2, subs) = (Senior1, Senior2, B1 + B2);
        var rows = new List<Balances>();
        for (var i = 0; i < Math.Min(one.Count, two.Count); i++)
        {
            var open = new Balances(a1, a2, subs);
            foreach (var (pool, row) in new[] { (1, one[i]), (2, two[i]) })
            {
                var (sp, spp) = percentages(pool, open, one[i].BeginBalance, two[i].BeginBalance);
                var senior = pool == 1 ? a1 : a2;
                foreach (var (amount, pct) in new[] { (row.ScheduledPrincipal, sp), (row.UnscheduledPrincipal, spp) })
                {
                    var toSenior = Math.Min(amount * pct, senior);
                    var toSubs = Math.Min(amount - toSenior, subs);
                    toSenior = Math.Min(senior, amount - toSubs);
                    senior -= toSenior;
                    subs -= toSubs;
                }

                subs -= Math.Min(row.CollateralLoss, subs);
                if (pool == 1) a1 = senior;
                else a2 = senior;
            }

            rows.Add(new Balances(a1, a2, subs));
        }

        return rows;
    }

    private static void ShouldMatch(WaterfallResponse response, List<Balances> expected, int periods)
    {
        var cf = response.TrancheCashflows;
        for (var i = 0; i < periods; i++)
        {
            var label = $"period {i + 1}";
            cf["1A"][i].Balance.Should().BeApproximately(expected[i].A1, 1.0, label);
            cf["2A"][i].Balance.Should().BeApproximately(expected[i].A2, 1.0, label);
            (cf["B1"][i].Balance + cf["B2"][i].Balance).Should().BeApproximately(expected[i].Subs, 1.0, label);
        }
    }

    private static double SubordinatePrincipal(WaterfallResponse response, int i, bool prepay) =>
        new[] { "B1", "B2" }.Sum(c => prepay
            ? response.TrancheCashflows[c][i].UnscheduledPrincipal
            : response.TrancheCashflows[c][i].ScheduledPrincipal + response.TrancheCashflows[c][i].UnscheduledPrincipal);

    // ---- each pool's own Senior Percentage (#229) ----------------------------------------------

    /// <summary>
    ///     Before the step-down date: each pool's Senior Percentage is its seniors over its own loans,
    ///     and its Senior Prepayment Percentage is 100%. Both groups name the variables "SeniorPct"
    ///     and "SeniorPrepayPct"; pool 1 prepays faster, so its Senior Percentage falls faster and
    ///     the two part from the first period. Each group pays by its own.
    /// </summary>
    [Fact]
    public void Each_pool_pays_by_its_own_Senior_Percentage_stated_on_its_own_group()
    {
        var request = Request(g => new List<ComputedVariableDto>
        {
            Var("SeniorPct", OwnSeniorPct($"{g}A")),
            Var("SeniorPrepayPct", "1")
        });

        var expected = Simulate(request.CollateralCashflows, (pool, open, p1, p2) =>
            (Math.Min(1, (pool == 1 ? open.A1 / p1 : open.A2 / p2)), 1.0));

        ShouldMatch(Ok(request), expected, 120);
        // The two pools' percentages have parted: a group reading the other's would not match.
        (expected[59].A1 / Pool("1", Pool1, Prepay1)[60].BeginBalance)
            .Should().NotBeApproximately(expected[59].A2 / Pool("2", Pool2, Prepay2)[60].BeginBalance, 0.005);
    }

    /// <summary>
    ///     A group's conditional variable reads its own group's variables: pool 2 states a step-down
    ///     share the deal's group 1 does not have.
    /// </summary>
    [Fact]
    public void A_groups_conditional_variable_reads_its_own_groups_variables()
    {
        var request = Request(g => new List<ComputedVariableDto>
        {
            Var("SeniorPct", OwnSeniorPct($"{g}A")),
            Var("StepDownShare", g == "2" ? "0.5" : "0"),
            new()
            {
                Name = "SeniorPrepayPct",
                Rules = new List<ComputedVariableRuleDto>
                {
                    new()
                    {
                        When = new RuleConditionDto
                            { Vars = new List<VarConditionDto> { new() { Var = "StepDownShare", Op = ">", Value = 0 } } },
                        Formula = "VAR('SeniorPct') + VAR('StepDownShare') * (1 - VAR('SeniorPct'))"
                    },
                    new() { Formula = "1" }
                }
            }
        });

        var expected = Simulate(request.CollateralCashflows, (pool, open, p1, p2) =>
        {
            var sp = Math.Min(1, pool == 1 ? open.A1 / p1 : open.A2 / p2);
            return (sp, pool == 1 ? 1.0 : sp + 0.5 * (1 - sp));
        });

        ShouldMatch(Ok(request), expected, 120);
    }

    // ---- a test struck on both pools (#227) ----------------------------------------------------

    /// <summary>
    ///     While the Aggregate Subordinate Percentage — every subordinate over every class, both
    ///     pools — is below the floor, every dollar of each pool's principal goes to its seniors;
    ///     at or above it, each pool's seniors take their Senior Percentage of all principal. Group 1
    ///     holds no pool 2 class: before, it read 2A as 0, saw 13.5% instead of 8.0%, and paid the
    ///     subordinates from the first Payment Date.
    /// </summary>
    [Fact]
    public void The_aggregate_subordinate_floor_is_struck_on_both_pools_from_either_group()
    {
        const double floor = 0.085;
        var request = Request(g => new List<ComputedVariableDto>
        {
            Var("AggSubPct", "BEGIN_BALANCE('B1,B2') / BEGIN_BALANCE('1A,2A,B1,B2')"),
            Var("SeniorPct", $"IF(VAR('AggSubPct') < {floor}, 1, {OwnSeniorPct($"{g}A")})"),
            Var("SeniorPrepayPct", "VAR('SeniorPct')")
        });

        var expected = Simulate(request.CollateralCashflows, (pool, open, p1, p2) =>
        {
            var aggregate = open.Subs / (open.A1 + open.A2 + open.Subs);
            var sp = aggregate < floor ? 1 : Math.Min(1, pool == 1 ? open.A1 / p1 : open.A2 / p2);
            return (sp, sp);
        });

        var response = Ok(request);
        ShouldMatch(response, expected, 120);
        SubordinatePrincipal(response, 0, prepay: false).Should().Be(0, "the floor holds on the first Payment Date");
        Enumerable.Range(0, 120).Any(i => SubordinatePrincipal(response, i, prepay: false) > 0)
            .Should().BeTrue("the floor releases once the subordinates reach it");
    }

    /// <summary>
    ///     "If the Senior Percentage of either pool exceeds its original Senior Percentage, the Senior
    ///     Prepayment Percentage of both pools is 100%." A loss in pool 2 writes down the
    ///     subordinates, so pool 2's Senior Percentage — its seniors over its loans — rises above 92%,
    ///     and pool 1, from its own group, stops paying the subordinates its prepayments until it
    ///     falls back. Before, group 1 read 2A as 0 and kept paying them.
    /// </summary>
    [Fact]
    public void Either_pools_Senior_Percentage_above_its_original_sends_both_pools_prepayments_to_the_seniors()
    {
        const int lossPeriod = 13;
        var collateral = Collateral(lossPeriod, 2_000_000);
        var request = Request(g =>
        {
            var other = g == "1" ? "2" : "1";
            return new List<ComputedVariableDto>
            {
                Var("SeniorPct", OwnSeniorPct($"{g}A")),
                Var("OtherSeniorPct", $"BEGIN_BALANCE('{other}A') / GROUP_BEGIN_BALANCE('{other}')"),
                Var("SeniorPrepayPct",
                    $"IF(VAR('SeniorPct') > {OriginalSeniorPct} + 1e-6 || VAR('OtherSeniorPct') > {OriginalSeniorPct} + 1e-6, 1, VAR('SeniorPct'))")
            };
        }, collateral);

        var expected = Simulate(collateral, (pool, open, p1, p2) =>
        {
            var (sp1, sp2) = (Math.Min(1, open.A1 / p1), Math.Min(1, open.A2 / p2));
            var revert = sp1 > OriginalSeniorPct + 1e-6 || sp2 > OriginalSeniorPct + 1e-6;
            var sp = pool == 1 ? sp1 : sp2;
            return (sp, revert ? 1 : sp);
        });

        var response = Ok(request);
        ShouldMatch(response, expected, 120);
        for (var i = 0; i < lossPeriod; i++)
            SubordinatePrincipal(response, i, prepay: true).Should().BeGreaterThan(0, $"period {i + 1}, before the loss");
        // Until pool 2's seniors, paid all of both pools' prepayments, fall back to 92% of its loans
        // (period 62 here, which the simulation above matches): two years of it are checked.
        var pool1 = collateral.Where(p => p.GroupNum == "1").ToList();
        for (var i = lossPeriod; i < lossPeriod + 24; i++)
        {
            SubordinatePrincipal(response, i, prepay: true).Should().Be(0, $"period {i + 1}, after the loss");
            response.TrancheCashflows["1A"][i].UnscheduledPrincipal
                .Should().BeApproximately(pool1[i].UnscheduledPrincipal, 0.01, $"period {i + 1}: all of pool 1's prepayments");
        }
    }

    /// <summary>The deal's collateral, both pools, as either group reads it: <c>deal_begin_balance</c>.</summary>
    [Fact]
    public void The_aggregate_pool_reads_every_groups_loans()
    {
        // The Aggregate Subordinate Percentage on the loans rather than the classes: the same
        // number at no loss, so the same floor and the same payments.
        const double floor = 0.085;
        var request = Request(g => new List<ComputedVariableDto>
        {
            Var("SeniorPct",
                $"IF(BEGIN_BALANCE('B1,B2') / deal_begin_balance < {floor}, 1, {OwnSeniorPct($"{g}A")})"),
            Var("SeniorPrepayPct", "VAR('SeniorPct')")
        });

        var expected = Simulate(request.CollateralCashflows, (pool, open, p1, p2) =>
        {
            var sp = open.Subs / (p1 + p2) < floor ? 1 : Math.Min(1, pool == 1 ? open.A1 / p1 : open.A2 / p2);
            return (sp, sp);
        });

        ShouldMatch(Ok(request), expected, 120);
    }

    [Fact]
    public void A_name_no_group_holds_is_refused_not_read_as_zero()
    {
        Refusal(Request(g => new List<ComputedVariableDto>
        {
            Var("SeniorPct", $"BEGIN_BALANCE('{g}A,B9') / begin_balance"),
            Var("SeniorPrepayPct", "1")
        })).Should().Contain("'B9' is no class or class tag");
    }

    [Fact]
    public void A_group_the_deal_does_not_have_is_refused()
    {
        Refusal(Request(g => new List<ComputedVariableDto>
        {
            Var("SeniorPct", $"BEGIN_BALANCE('{g}A') / GROUP_BEGIN_BALANCE('9')"),
            Var("SeniorPrepayPct", "1")
        })).Should().Contain("has no collateral group 9");
    }

    // ---- the clean-up call on the aggregate pool (#228) ----------------------------------------

    private static List<ComputedVariableDto> LockedOut(string g) => new()
    {
        Var("SeniorPct", OwnSeniorPct($"{g}A")),
        Var("SeniorPrepayPct", "1")
    };

    private static TriggerDto CleanUpCall(string group) => new()
    {
        TriggerName = "CleanUpCall", TriggerType = "COLLATERAL_VALUE", TriggerParam = "10",
        IsMandatory = true, GroupNum = group
    };

    /// <summary>
    ///     "The aggregate Stated Principal Balance of the Mortgage Loans is less than 10% of the
    ///     aggregate as of the Cut-off Date": both pools are called on the first Payment Date the two
    ///     together are below 10% of their balance at issuance, and every class of both is paid off.
    /// </summary>
    [Fact]
    public void A_deal_wide_clean_up_call_is_struck_on_both_pools_and_calls_both()
    {
        var request = Request(LockedOut, edit: r => r.Deal.Triggers = new List<TriggerDto> { CleanUpCall("0") });
        var one = request.CollateralCashflows.Where(p => p.GroupNum == "1").ToList();
        var two = request.CollateralCashflows.Where(p => p.GroupNum == "2").ToList();
        var call = Enumerable.Range(0, one.Count).First(i => one[i].Balance + two[i].Balance < 0.10 * (Pool1 + Pool2));
        // Pool 1 alone falls below 10% of the deal earlier: the call is not struck on it.
        Enumerable.Range(0, one.Count).First(i => one[i].Balance < 0.10 * (Pool1 + Pool2)).Should().BeLessThan(call);

        var response = Ok(request);
        response.TerminationDate.Should().Be(one[call].CashflowDate);
        foreach (var name in new[] { "1A", "2A", "B1", "B2" })
        {
            var flows = response.TrancheCashflows[name];
            flows[call - 1].Balance.Should().BeGreaterThan(0, $"{name} is outstanding before the call");
            flows.Single(f => f.CashflowDate == one[call].CashflowDate).Balance
                .Should().BeApproximately(0, 0.01, $"{name} is paid off on the call date");
            flows.Should().NotContain(f => f.CashflowDate > one[call].CashflowDate && f.Balance > 0.01);
        }
    }

    [Fact]
    public void A_deal_wide_termination_date_ends_both_pools_on_that_date()
    {
        var date = FirstPayDate.AddMonths(47);
        var request = Request(LockedOut, edit: r => r.Deal.Triggers = new List<TriggerDto>
        {
            new()
            {
                TriggerName = "OptionalTermination", TriggerType = "DATE_TERMINATION",
                TriggerParam = date.ToString("yyyy-MM-dd"), IsMandatory = true, GroupNum = "0"
            }
        });

        var response = Ok(request);
        response.TerminationDate.Should().Be(date);
        foreach (var name in new[] { "1A", "2A", "B1", "B2" })
            response.TrancheCashflows[name].Single(f => f.CashflowDate == date).Balance
                .Should().BeApproximately(0, 0.01, $"{name} is paid off on the termination date");
    }

    /// <summary>A group's own clean-up call is tested as before: its collateral against the deal at issuance.</summary>
    [Fact]
    public void A_groups_own_clean_up_call_is_unchanged()
    {
        var request = Request(LockedOut, edit: r => r.Deal.Triggers = new List<TriggerDto> { CleanUpCall("1") });
        var one = request.CollateralCashflows.Where(p => p.GroupNum == "1").ToList();
        var call = Enumerable.Range(0, one.Count).First(i => one[i].Balance < 0.10 * (Pool1 + Pool2));

        Ok(request).TerminationDate.Should().Be(one[call].CashflowDate);
    }
}

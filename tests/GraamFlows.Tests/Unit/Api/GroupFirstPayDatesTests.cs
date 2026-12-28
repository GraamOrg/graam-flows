using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using GraamFlows.Api.Controllers;
using GraamFlows.Api.Json;
using GraamFlows.Api.Models;
using GraamFlows.Objects.DataObjects;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     Collateral groups that start in their own months (<see cref="DealDto.GroupFirstPayDates" />,
///     graam-flows#255). The deal is synthetic: group 1 (A, B and an IO on its pool) and group 2 (C, D),
///     closing 2026-05-29, both pools projected from the same month; group 2 first pays 2026-06-15 and,
///     where a test says so, group 1 a month later. Group 1's class is the deal's first, so nothing here
///     holds because the first tranche's date happens to be the deal's.
/// </summary>
public class GroupFirstPayDatesTests
{
    private static readonly DateTime June = new(2026, 6, 15), July = new(2026, 7, 15), Closing = new(2026, 5, 29);
    private const double A = 60_000_000, B = 40_000_000, C = 25_000_000, D = 15_000_000;
    private const double Coupon = 4.5, IoCoupon = 0.5, Wac1 = 5.5, Wac2 = 6.75;

    private static Dictionary<string, DateTime> Starts(DateTime one, DateTime two) => new() { ["1"] = one, ["2"] = two };

    private static PayableStructureDto Seq(params string[] tranches) => new() { Type = "SEQ", Tranches = tranches.ToList() };

    private static TrancheDto Class(string name, double balance, DateTime? firstPay, int order, string type = "PI",
        double coupon = Coupon) => new()
    {
        TrancheName = name, OriginalBalance = balance, TrancheType = "Offered", CashflowType = type,
        CouponType = "Fixed", FixedCoupon = coupon, SubordinationOrder = order,
        FirstPayDate = firstPay, FirstSettleDate = firstPay?.AddMonths(-1),
        PayFrequency = 12, PayDay = 15, DayCount = "30/360"
    };

    private static List<WaterfallStepDto> Steps(string[] interest, params string[] principal) => new()
    {
        new() { Type = "INTEREST", Structure = Seq(interest) },
        new() { Type = "PRINCIPAL", Source = "scheduled", Default = Seq(principal) },
        new() { Type = "PRINCIPAL", Source = "unscheduled", Default = Seq(principal) },
        new() { Type = "PRINCIPAL", Source = "recovery", Default = Seq(principal) },
        new() { Type = "WRITEDOWN", Structure = Seq(principal.Reverse().ToArray()) }
    };

    /// <summary>The deal with group 1's classes first paying <paramref name="one" />, and no group dates stated.</summary>
    private static WaterfallRequest Request(DateTime one, Action<WaterfallRequest>? edit = null, DateTime? firstRow = null)
    {
        var from = firstRow ?? June;
        var io = Class("IO", A + B, one, 2, "IO", IoCoupon);
        io.PayFrom = "Notional";
        io.NotionalReference = "GROUP_1";
        var request = new WaterfallRequest
        {
            ProjectionDate = Closing,
            SettleDate = Closing,
            CollateralCashflows = Pool("1", A + B, Wac1, 0.010, 0.010, from)
                .Concat(Pool("2", C + D, Wac2, 0.015, 0.025, from)).ToList(),
            Deal = new DealDto
            {
                DealName = "GROUP_STARTS_TEST",
                WaterfallType = "ComposableStructure",
                InterestTreatment = "Guaranteed",
                ClosingDate = Closing,
                Tranches = new List<TrancheDto>
                    { Class("A", A, one, 0), Class("B", B, one, 1), io, Class("C", C, June, 3), Class("D", D, June, 4) },
                UnifiedWaterfall = new UnifiedWaterfallDto
                {
                    ExecutionOrder = new List<string>
                        { "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN" },
                    Steps = Steps(new[] { "A", "B", "IO" }, "A", "B"),
                    Groups = new List<GroupWaterfallDto>
                        { new() { GroupNum = "2", Steps = Steps(new[] { "C", "D" }, "C", "D") } }
                }
            }
        };
        edit?.Invoke(request);
        return request;
    }

    /// <summary>Group 1 starts in July and group 2 in June.</summary>
    private static WaterfallRequest Late(Action<WaterfallRequest>? edit = null, DateTime? firstRow = null) =>
        Request(July, r =>
        {
            r.Deal.GroupFirstPayDates = Starts(July, June);
            edit?.Invoke(r);
        }, firstRow);

    private static List<PeriodCashflowDto> Pool(string group, double pool, double wac, double sched, double prepay, DateTime from)
    {
        var rows = new List<PeriodCashflowDto>();
        var balance = pool;
        for (var i = 0; i < 120; i++)
        {
            var last = i == 119;
            var s = last ? balance : balance * sched;
            var u = last ? 0.0 : balance * prepay;
            rows.Add(new PeriodCashflowDto
            {
                Period = i + 1, CashflowDate = from.AddMonths(i), GroupNum = group,
                BeginBalance = balance, Balance = balance - s - u, ScheduledPrincipal = s, UnscheduledPrincipal = u,
                Interest = balance * wac / 1200, NetInterest = balance * wac / 1200, Wac = wac
            });
            balance -= s + u;
        }

        return rows;
    }

    private static WaterfallResponse Ok(WaterfallRequest request)
    {
        var result = new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request).Result;
        if (result is BadRequestObjectResult bad)
            throw new Xunit.Sdk.XunitException(bad.Value?.ToString());
        return (WaterfallResponse)((OkObjectResult)result!).Value!;
    }

    private static string Refusal(WaterfallRequest request) =>
        new WaterfallController(NullLogger<WaterfallController>.Instance).Execute(request).Result
            .Should().BeOfType<BadRequestObjectResult>().Subject.Value!.ToString()!;

    private static string Json(object value) => JsonSerializer.Serialize(value, ApiJson.Options);

    // ----------------------------------------------------------------------------------- the default

    [Theory]
    [InlineData(0)] // collateral from the first pay month
    [InlineData(-1)] // a stub month, which Align moves
    public void Unstated_empty_and_stated_at_the_deals_own_month_are_byte_identical(int monthsFromJune)
    {
        var from = June.AddMonths(monthsFromJune);
        var asBefore = Json(Ok(Request(June, firstRow: from)));
        Json(Ok(Request(June, r => r.Deal.GroupFirstPayDates = new(), from))).Should().Be(asBefore);
        Json(Ok(Request(June, r => r.Deal.GroupFirstPayDates = Starts(June, June), from))).Should().Be(asBefore);
        Json(Request(June)).Should().NotContain("groupFirstPayDates", "an unstated field is not on the wire");
    }

    // -------------------------------------------------------------- dates, balances and interest

    [Theory]
    [InlineData(2026, 6, 15)] // projected from the deal's first pay month
    [InlineData(2026, 6, 1)] // rows on another day of the month than the classes pay
    [InlineData(2026, 5, 29)] // projected from closing: both groups have a stub month
    public void Each_group_pays_its_first_collateral_month_on_its_own_first_Payment_Date(int year, int month, int day)
    {
        var request = Late(firstRow: new DateTime(year, month, day));
        var cf = Ok(request).TrancheCashflows;

        foreach (var (group, first, senior, junior, seniorBalance) in new[]
                     { ("1", July, "A", "B", A), ("2", June, "C", "D", C) })
        {
            var rows = request.CollateralCashflows.Where(r => r.GroupNum == group).ToList();
            var (s, j) = (seniorBalance, rows[0].BeginBalance - seniorBalance);
            cf[senior].Should().HaveCount(rows.Count);
            for (var i = 0; i < rows.Count; i++)
            {
                var label = $"group {group}, payment {i + 1}";
                foreach (var name in new[] { senior, junior })
                    cf[name][i].CashflowDate.Should().Be(first.AddMonths(i), label);
                cf[senior][i].BeginBalance.Should().BeApproximately(s, 0.01, label);
                cf[junior][i].BeginBalance.Should().BeApproximately(j, 0.01, label);
                cf[senior][i].Interest.Should().BeApproximately(s * Coupon / 1200, 0.01, label + ": 30 days, the first included");
                cf[junior][i].Interest.Should().BeApproximately(j * Coupon / 1200, 0.01, label);
                var principal = rows[i].ScheduledPrincipal + rows[i].UnscheduledPrincipal;
                var toSenior = Math.Min(principal, s);
                s -= toSenior;
                j -= principal - toSenior;
                cf[senior][i].Balance.Should().BeApproximately(s, 0.01, label);
                cf[junior][i].Balance.Should().BeApproximately(j, 0.01, label);
            }
        }

        // The IO's notional is group 1's collateral.
        cf["IO"][0].CashflowDate.Should().Be(July);
        cf["IO"][0].Interest.Should().BeApproximately((A + B) * IoCoupon / 1200, 0.01);
        cf["IO"][1].Interest.Should().BeApproximately((A + B) * 0.98 * IoCoupon / 1200, 0.01);
    }

    [Fact]
    public void Each_group_is_paid_exactly_as_in_a_deal_that_starts_whole_in_its_month()
    {
        var late = Ok(Late()).TrancheCashflows;
        var allJune = Ok(Request(June)).TrancheCashflows;
        var allJuly = Ok(Request(July, r =>
        {
            foreach (var t in r.Deal.Tranches) (t.FirstPayDate, t.FirstSettleDate) = (July, June);
        }, July)).TrancheCashflows;

        foreach (var name in new[] { "C", "D" })
            Json(late[name]).Should().Be(Json(allJune[name]), name);
        foreach (var name in new[] { "A", "B", "IO" })
            Json(late[name]).Should().Be(Json(allJuly[name]), name);
    }

    [Fact]
    public void A_class_with_no_dates_of_its_own_takes_its_groups()
    {
        var stated = Ok(Late()).TrancheCashflows;
        var taken = Ok(Late(r =>
        {
            foreach (var t in r.Deal.Tranches.Take(3)) t.FirstPayDate = null;
        })).TrancheCashflows;
        Json(taken).Should().Be(Json(stated));
    }

    [Fact]
    public void A_class_that_states_no_accrual_start_accrues_from_closing_to_its_groups_first_Payment_Date()
    {
        var a = Ok(Late(r => r.Deal.Tranches[0].FirstSettleDate = null)).TrancheCashflows["A"];

        a[0].CashflowDate.Should().Be(July);
        a[0].AccrualDays.Should().Be(Days30360(Closing, July)).And.BeGreaterThan(30);
    }

    private static int Days30360(DateTime from, DateTime to) =>
        (to.Year - from.Year) * 360 + (to.Month - from.Month) * 30 + to.Day - Math.Min(from.Day, 30);

    [Fact]
    public void An_actual_day_count_accrues_between_the_groups_own_Payment_Dates()
    {
        var a = Ok(Late(r => r.Deal.Tranches[0].DayCount = "Actual/360")).TrancheCashflows["A"];
        a[0].Interest.Should().BeApproximately(A * Coupon / 100 * 30 / 360, 0.01, "June 15 to July 15");
        a[1].CashflowDate.Should().Be(new DateTime(2026, 8, 17), "August 15 is a Saturday");
        a[1].Interest.Should().BeApproximately(a[1].BeginBalance * Coupon / 100 * 33 / 360, 0.01);
    }

    [Fact]
    public void Fold_and_Drop_apply_up_to_the_groups_own_first_month()
    {
        WaterfallResponse Under(string policy) => Ok(Late(r => r.Deal.FirstPeriodCollateralPolicy = policy));
        double Principal(TrancheCashflowDto r) => r.ScheduledPrincipal + r.UnscheduledPrincipal;
        var (first, second) = ((A + B) * 0.02, (A + B) * 0.98 * 0.02);

        var fold = Under("Fold").TrancheCashflows;
        fold["A"][0].CashflowDate.Should().Be(July);
        Principal(fold["A"][0]).Should().BeApproximately(first + second, 0.01);
        fold["IO"].Select(r => r.CashflowDate).Should().OnlyHaveUniqueItems().And.StartWith(July);

        var drop = Under("Drop").TrancheCashflows;
        drop["A"][0].CashflowDate.Should().Be(July);
        Principal(drop["A"][0]).Should().BeApproximately(second, 0.01);
        foreach (var run in new[] { fold, drop })
            Principal(run["C"][0]).Should().BeApproximately((C + D) * 0.04, 0.01, "group 2 has nothing before June");
    }

    // ------------------------------------------------------------------------- yield, price, WAL

    [Fact]
    public void Price_yield_and_WAL_read_the_groups_own_dates()
    {
        const double yield = 7.0;
        WaterfallPricingDto Ask(string name, string type, double value) => new()
        {
            Class = name, InputType = type, InputValue = value, DayCount = "30/360", Compounding = "Monthly",
            PayDay = 15, PayDelay = 44, IsIo = name == "IO"
        };
        var r = Ok(Late(q => q.Pricing = new() { Ask("IO", "yield", yield), Ask("A", "yield", yield) }));

        foreach (var priced in r.Pricing!)
        {
            priced.Error.Should().BeNull();
            var rows = r.TrancheCashflows[priced.Class];
            // 46 days from settlement (May 29) to the first payment (July 15), then a month at a time.
            var paid = rows.Select((c, i) => (c.Interest + (priced.Class == "IO" ? 0 : c.ScheduledPrincipal + c.UnscheduledPrincipal))
                                              * Math.Pow(1 + yield / 1200, -(46.0 / 30 + i))).Sum();
            // Accruing for the second preceding month: May 1 to June 1, 30 days on 30/360, 28 of them by May 29.
            var accrued = rows[0].Interest * 28 / 30;
            priced.StartAccrualPeriod.Should().Be(June);
            priced.AccruedInterest.Should().BeApproximately(100 * accrued / rows[0].BeginBalance, 1e-9);
            priced.Price.Should().BeApproximately(100 * paid / rows[0].BeginBalance, 1e-6, "the price of the class's cash");
        }

        var price = r.Pricing![1].Price!.Value;
        Ok(Late(q => q.Pricing = new() { Ask("A", "price", price) })).Pricing![0].Yield
            .Should().BeApproximately(yield, 1e-6, "and back");

        var june = Ok(Request(June));
        (r.Summary!.TranchesSummary["A"].Wal - june.Summary!.TranchesSummary["A"].Wal)
            .Should().BeApproximately(1.0 / 12, 0.002, "every payment is a month later");
        r.Summary.TranchesSummary["C"].Wal.Should().Be(june.Summary.TranchesSummary["C"].Wal);
    }

    // -------------------------------------------------------- triggers, variables, expenses

    [Fact]
    public void A_deal_wide_call_counts_a_group_that_has_not_started()
    {
        // In June group 2's 38.4M is 27% of the deal at issuance: read alone, it would call the deal at once.
        var request = Late(r =>
        {
            r.Deal.BalanceAtIssuance = A + B + C + D;
            r.Deal.Triggers = new()
            {
                new()
                {
                    TriggerName = "CLEAN_UP", TriggerType = "COLLATERAL_VALUE", TriggerParam = "45", IsMandatory = true,
                    GroupNum = "0"
                }
            };
        });
        var cf = Ok(request).TrancheCashflows;
        double Balance(string group, int month) =>
            request.CollateralCashflows.Where(p => p.GroupNum == group).ElementAt(month).Balance;
        // Payment Date i (June = 0) carries group 2's month i and group 1's month i - 1.
        var called = Enumerable.Range(1, 100).First(i => Balance("2", i) + Balance("1", i - 1) < 0.45 * (A + B + C + D));
        called.Should().BeGreaterThan(1);
        foreach (var name in new[] { "A", "B", "C", "D" })
        {
            cf[name][^1].CashflowDate.Should().Be(June.AddMonths(called), name);
            cf[name][^1].Balance.Should().BeApproximately(0, 0.01, name);
        }
    }

    [Fact]
    public void A_deal_terminated_before_a_group_starts_is_refused()
    {
        Refusal(Late(r => r.Deal.Triggers = new()
        {
            new()
            {
                TriggerName = "CALL", TriggerType = "DATE_TERMINATION", TriggerParam = "2026-06-15", IsMandatory = true, GroupNum = "0"
            }
        })).Should().Contain("terminated before group(s) 1");
    }

    [Fact]
    public void A_rule_reads_another_group_that_has_not_started_at_the_balance_it_opens_with()
    {
        // D's coupon reads group 1's collateral, in units of 25M: 4% while it is whole.
        var cf = Ok(Late(r =>
        {
            var d = r.Deal.Tranches.Single(t => t.TrancheName == "D");
            (d.CouponType, d.FixedCoupon, d.CouponFormula) = ("Formula", null, "GROUP_BEGIN_BALANCE('1') / 25000000");
        })).TrancheCashflows["D"];
        cf[0].Coupon.Should().BeApproximately(4.0, 1e-9, "June: group 1 has not started");
        cf[1].Coupon.Should().BeApproximately(4.0, 1e-9, "July: its first distribution");
        cf[2].Coupon.Should().BeApproximately(4.0 * 0.98, 1e-9);
    }

    [Fact]
    public void A_scheduled_variable_is_read_on_the_groups_own_Payment_Dates()
    {
        var cf = Ok(Late(r =>
        {
            foreach (var t in r.Deal.Tranches.Where(t => t.TrancheName is "A" or "C"))
                (t.CouponType, t.FixedCoupon, t.CouponFormula) = ("Formula", null, "VAR('CPN')");
            r.Deal.ScheduledVariables = Enumerable.Range(0, 6).Select(i => new ScheduledVariableDto
            {
                VariableName = "CPN", Value = i + 1,
                BeginDate = new DateTime(2026, 6, 1).AddMonths(i), EndDate = new DateTime(2026, 6, 1).AddMonths(i + 1).AddDays(-1)
            }).ToList();
        })).TrancheCashflows;
        cf["C"].Take(3).Select(c => c.Coupon).Should().Equal(1, 2, 3);
        cf["A"].Take(3).Select(c => c.Coupon).Should().Equal(2, 3, 4);
    }

    [Fact]
    public void An_expense_is_paid_from_its_own_groups_first_month()
    {
        var cf = Ok(Late(r =>
        {
            r.Deal.Expenses = new()
            {
                new() { ExpenseName = "FEE1", Formula = "100", GroupNum = 1 },
                new() { ExpenseName = "FEE2", Formula = "200", GroupNum = 2 }
            };
            r.Deal.UnifiedWaterfall!.ExecutionOrder!.Insert(0, "EXPENSE");
        })).TrancheCashflows;
        cf["FEE1"].Take(2).Select(c => (c.CashflowDate, c.Expense)).Should().Equal((July, 100), (July.AddMonths(1), 100));
        cf["FEE2"].Take(2).Select(c => (c.CashflowDate, c.Expense)).Should().Equal((June, 200), (July, 200));
    }

    // -------------------------------------------------------------------- classes across groups

    /// <summary>An exchange class of two classes, 100% of each.</summary>
    private static void AddExchange(WaterfallRequest r, string name, DateTime? firstPay, string one, string two)
    {
        double Original(string n) => r.Deal.Tranches.Single(t => t.TrancheName == n).OriginalBalance;
        var mx = Class(name, Original(one) + Original(two), firstPay, 9);
        (mx.TrancheType, mx.CouponType, mx.FixedCoupon, mx.CouponFormula) = ("Exchanged", "TrancheWac", null, $"{one},{two}");
        r.Deal.Tranches.Add(mx);
        r.Deal.ExchangeShares = new()
        {
            new()
            {
                ExchangeTranche = name,
                Shares = new[] { one, two }.Select(n => new ExShareDto { TrancheName = n, ShareAmount = Original(n) }).ToList()
            }
        };
    }

    [Fact]
    public void An_exchange_class_of_a_later_groups_classes_starts_with_them()
    {
        var cf = Ok(Late(r => AddExchange(r, "AB", null, "A", "B"))).TrancheCashflows;
        cf["AB"][0].CashflowDate.Should().Be(July);
        for (var i = 0; i < 60; i++)
        {
            cf["AB"][i].Balance.Should().BeApproximately(cf["A"][i].Balance + cf["B"][i].Balance, 0.01);
            cf["AB"][i].Interest.Should().BeApproximately(cf["A"][i].Interest + cf["B"][i].Interest, 0.01);
        }
    }

    [Fact]
    public void An_exchange_class_across_groups_runs_when_they_start_together_and_is_refused_when_they_do_not()
    {
        var together = Request(July, r =>
        {
            foreach (var t in r.Deal.Tranches) (t.FirstPayDate, t.FirstSettleDate) = (July, June);
            r.Deal.GroupFirstPayDates = Starts(July, July);
            AddExchange(r, "AC", July, "A", "C");
        });
        var cf = Ok(together).TrancheCashflows;
        cf["AC"][0].CashflowDate.Should().Be(July);
        cf["AC"][0].Balance.Should().BeApproximately(cf["A"][0].Balance + cf["C"][0].Balance, 0.01);

        Refusal(Late(r => AddExchange(r, "AC", July, "A", "C"))).Should().Contain("class AC in different months");
    }

    [Fact]
    public void A_class_two_groups_pay_runs_when_they_start_together_and_is_refused_when_they_do_not()
    {
        void Share(WaterfallRequest r)
        {
            // Group 2 pays C, then B with group 1; D is left out.
            r.Deal.Tranches.RemoveAll(t => t.TrancheName == "D");
            r.Deal.UnifiedWaterfall!.Groups = new()
                { new() { GroupNum = "2", SharesClasses = true, Steps = Steps(new[] { "C", "B" }, "C", "B") } };
        }

        var together = Request(June, r =>
        {
            Share(r);
            r.Deal.GroupFirstPayDates = Starts(June, June);
        });
        Json(Ok(together)).Should().Be(Json(Ok(Request(June, Share))));
        Refusal(Late(Share)).Should().Contain("class B in different months");
    }

    [Fact]
    public void A_notional_on_a_group_that_starts_in_another_month_is_refused()
    {
        Refusal(Late(r => r.Deal.Tranches.Single(t => t.TrancheName == "IO").NotionalReference = "GROUP_2"))
            .Should().Contain("Class IO first pays in 2026-07 and follows GROUP_2");
        Refusal(Late(r => r.Deal.Tranches.Single(t => t.TrancheName == "IO").NotionalReference = "A,C"))
            .Should().Contain("Class IO first pays in 2026-07 and follows C");
    }

    // ------------------------------------------------------------------------------- refusals

    public static TheoryData<string, Action<WaterfallRequest>> Misuse => new()
    {
        { "states no date for group 2", r => r.Deal.GroupFirstPayDates!.Remove("2") },
        { "group(s) 3, which the collateral does not carry", r => r.Deal.GroupFirstPayDates!["3"] = June },
        { "states no date for group 1", r => r.Deal.GroupFirstPayDates!["1"] = default },
        { "Class C states a firstPayDate of 2026-07-15", r => r.Deal.Tranches[3].FirstPayDate = July },
        { "collateralAccrualStartDate", r => r.Deal.CollateralAccrualStartDate = June },
        {
            "monthly-pay deals only", r =>
            {
                foreach (var t in r.Deal.Tranches) t.PayFrequency = 4;
            }
        },
        {
            "not supported on a deal with reinvestment", r => r.Deal.Reinvestment = new ReinvestmentDto
            {
                ReinvestEndDate = July.AddYears(1), Target = A + B,
                Templates = new() { new() { AllocationPct = 100, CouponRate = 5, TermMonths = 60 } }
            }
        },
        {
            "class C in different months", r => // pooled interest is paid by shared classes
            {
                r.Deal.UnifiedWaterfall!.Steps = Steps(new[] { "A", "B", "IO", "C", "D" }, "A", "B");
                r.Deal.UnifiedWaterfall.Groups![0].Interest = "pooled";
                r.Deal.UnifiedWaterfall.Groups[0].SharesClasses = true;
            }
        }
    };

    [Theory]
    [MemberData(nameof(Misuse))]
    public void What_it_cannot_honour_is_refused_by_name(string why, Action<WaterfallRequest> edit) =>
        Refusal(Late(edit)).Should().Contain(why);

    // ------------------------------------------------------------------- the wire and the readers

    [Fact]
    public void It_is_read_off_the_wire_in_either_case_and_by_both_readers()
    {
        var body = JsonSerializer.SerializeToNode(Late().Deal, ApiJson.Options)!.AsObject();
        body["groupFirstPayDates"]!.ToJsonString().Should().Contain("\"1\"");
        var dto = body.Deserialize<DealDto>(ApiJson.Options)!;
        dto.GroupFirstPayDates.Should().Equal(Starts(July, June));

        foreach (var reader in new[] { typeof(WaterfallController), typeof(GraamFlows.Cli.Services.WaterfallRunner) })
        {
            var build = reader.GetMethod("BuildDeal", BindingFlags.NonPublic | BindingFlags.Static)!;
            ((IDeal)build.Invoke(null, new object?[] { dto, Closing, null })!).GroupFirstPayDates
                .Should().Equal(Starts(July, June), reader.Name);
        }
    }

    // ----------------------------------------------------- groups backed by other deals, pass-throughs

    [Fact]
    public void A_group_backed_by_another_deal_may_start_later_and_the_deal_it_holds_may_not_state_group_dates()
    {
        var asBefore = UnderlyingWaterfallTests.Ok(UnderlyingWaterfallTests.Request());
        var groups = UnderlyingWaterfallTests.Request().Deal.UnifiedWaterfall!.Groups!.Select(g => g.GroupNum).Append("1").ToList();
        var october = new DateTime(2026, 10, 20);
        var late = UnderlyingWaterfallTests.Ok(UnderlyingWaterfallTests.Request(r =>
        {
            r.Deal.GroupFirstPayDates = groups.ToDictionary(g => g, g => g == "2" ? october.AddMonths(1) : october);
            foreach (var t in r.Deal.Tranches.Where(t => t.TrancheName is "VK" or "VL" or "ZC" or "VC"))
                t.FirstPayDate = october.AddMonths(1);
        }));
        foreach (var name in new[] { "VK", "VL", "ZC", "VC" })
        {
            late.TrancheCashflows[name][0].CashflowDate.Should().Be(october.AddMonths(1));
            late.TrancheCashflows[name].Zip(asBefore.TrancheCashflows[name]).Take(60)
                .Should().OnlyContain(p => p.First.CashflowDate == p.Second.CashflowDate.AddMonths(1) &&
                                           Math.Abs(p.First.Balance - p.Second.Balance) < 0.01, name);
        }
        Json(late.TrancheCashflows["A"]).Should().Be(Json(asBefore.TrancheCashflows["A"]));

        UnderlyingWaterfallTests.Refusal(UnderlyingWaterfallTests.Request(r =>
                r.Deal.UnifiedWaterfall!.Groups![0].Underlying![0].Deal!.GroupFirstPayDates = new() { ["1"] = october }))
            .Should().Contain("states groupFirstPayDates");
    }
}

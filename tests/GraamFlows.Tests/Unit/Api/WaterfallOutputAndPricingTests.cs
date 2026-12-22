using System.Text.Json;
using System.Text.Json.Nodes;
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
///     A waterfall request that says what its response carries (<see cref="WaterfallRequest.Output" />) and
///     prices classes off its own run (<see cref="WaterfallRequest.Pricing" />). The run is the synthetic
///     re-REMIC of <see cref="UnderlyingWaterfallTests" />: its own classes, an exchange class, a Z, an IO, and
///     an underlying deal. Each price is checked against <c>/api/Pricing</c> on the same rows, read off the
///     response the way a caller reads them to post them, so the two paths are one answer.
/// </summary>
public class WaterfallOutputAndPricingTests
{
    private static readonly string[] Classes = { "A", "VK", "VL", "ZC", "VC", "SI" };

    private static WaterfallRequest Request(Action<WaterfallRequest>? edit = null) => UnderlyingWaterfallTests.Request(edit);
    private static WaterfallResponse Ok(WaterfallRequest request) => UnderlyingWaterfallTests.Ok(request);
    private static JsonObject Node(WaterfallResponse response) => JsonSerializer.SerializeToNode(response, ApiJson.Options)!.AsObject();

    // ------------------------------------------------------------------------------------------- output

    [Fact]
    public void A_request_that_names_no_part_is_answered_as_before()
    {
        var asBefore = JsonSerializer.Serialize(Ok(Request()), ApiJson.Options);
        JsonSerializer.Serialize(Ok(Request(r => r.Output = new WaterfallOutputDto())), ApiJson.Options).Should().Be(asBefore);
        JsonSerializer.Serialize(Ok(Request(r => r.Output = new WaterfallOutputDto
            {
                Summary = true, UnderlyingDeals = true, UnderlyingCashflows = true
            })), ApiJson.Options)
            .Should().Be(asBefore);
        asBefore.Should().NotContain("\"pricing\"");
    }

    [Fact]
    public void Each_part_left_off_leaves_the_rest_byte_for_byte()
    {
        var whole = Node(Ok(Request()));
        var trimmed = Node(Ok(Request(r => r.Output = new WaterfallOutputDto
        {
            TrancheCashflows = new List<string> { "A", "ZC", "NOT_A_CLASS" },
            Summary = false, UnderlyingDeals = false, UnderlyingCashflows = false
        })));

        var counts = trimmed["trancheRowCounts"]!.AsObject();
        counts.Select(kv => kv.Key).Should().Equal(whole["trancheCashflows"]!.AsObject().Select(kv => kv.Key), "every class, in run order");
        counts.Select(kv => (int)kv.Value!).Should().Equal(whole["trancheCashflows"]!.AsObject().Select(kv => kv.Value!.AsArray().Count));
        trimmed.Remove("trancheRowCounts");
        trimmed.ContainsKey("summary").Should().BeFalse();
        trimmed.ContainsKey("underlyingDeals").Should().BeFalse();
        trimmed.ContainsKey("underlyingCashflows").Should().BeFalse();
        trimmed["trancheCashflows"]!.AsObject().Select(kv => kv.Key).Should().Equal("A", "ZC");

        whole.Remove("summary");
        whole.Remove("underlyingDeals");
        whole.Remove("underlyingCashflows");
        var rows = whole["trancheCashflows"]!.AsObject();
        foreach (var name in rows.Select(kv => kv.Key).Where(k => k != "A" && k != "ZC").ToList())
            rows.Remove(name);
        trimmed.ToJsonString().Should().Be(whole.ToJsonString());
    }

    [Fact]
    public void No_classes_named_carries_no_rows_and_still_every_classs_summary()
    {
        var whole = Ok(Request());
        var none = Ok(Request(r => r.Output = new WaterfallOutputDto { TrancheCashflows = new List<string>() }));
        none.TrancheCashflows.Should().BeEmpty();
        none.TrancheRowCounts.Should().Equal(whole.TrancheCashflows.ToDictionary(kv => kv.Key, kv => kv.Value.Count));
        JsonSerializer.Serialize(none.Summary, ApiJson.Options).Should().Be(JsonSerializer.Serialize(whole.Summary, ApiJson.Options));
    }

    [Fact]
    public void The_output_and_pricing_are_read_off_the_wire_by_their_names()
    {
        var request = JsonSerializer.Deserialize<WaterfallRequest>(
            "{\"pricing\":[{\"class\":\"A\",\"inputType\":\"yield\",\"inputValue\":5.5,\"dayCount\":\"30/360\"," +
            "\"compounding\":\"Monthly\",\"payDelay\":19,\"payDay\":20,\"isIo\":true,\"settleDate\":\"2026-10-01\"}]," +
            "\"output\":{\"trancheCashflows\":[],\"summary\":false,\"underlyingDeals\":false,\"underlyingCashflows\":false}}",
            ApiJson.Options)!;
        var p = request.Pricing!.Single();
        (p.Class, p.InputType, p.InputValue, p.DayCount, p.Compounding, p.PayDelay, p.PayDay, p.IsIo, p.SettleDate)
            .Should().Be(("A", "yield", 5.5, "30/360", "Monthly", 19, 20, true, new DateTime(2026, 10, 1)));
        request.Output!.TrancheCashflows.Should().BeEmpty();
        (request.Output.Summary, request.Output.UnderlyingDeals, request.Output.UnderlyingCashflows)
            .Should().Be((false, false, false));
    }

    // ------------------------------------------------------------------------------------------ pricing

    /// <summary>The <c>/api/Pricing</c> request a caller builds from a class's rows on the response.</summary>
    private static PricingRequest Posted(List<TrancheCashflowDto> rows, WaterfallPricingDto ask, DateTime settle)
    {
        var balance = rows.FirstOrDefault(r => r.CashflowDate.Date >= settle)?.BeginBalance ?? 0;
        if (balance == 0) balance = rows[0].BeginBalance;
        var prior = rows.Where(r => r.CashflowDate.Date < settle).Select(r => r.CashflowDate.Date).ToList();
        DateTime start;
        if (prior.Count > 0)
            start = prior.Max();
        else
        {
            var m = rows[0].CashflowDate.AddMonths(-1);
            start = new DateTime(m.Year, m.Month, Math.Min(ask.PayDay ?? rows[0].CashflowDate.Day, DateTime.DaysInMonth(m.Year, m.Month)));
        }

        return new PricingRequest
        {
            Cashflows = rows.Select(r => new CashflowEntryDto
            {
                Date = r.CashflowDate, Interest = r.Interest, Principal = r.ScheduledPrincipal + r.UnscheduledPrincipal,
                Balance = r.Balance, IndexValue = r.IndexValue, PrepaymentPenalty = r.PrepaymentPenalty
            }).ToList(),
            Params = new PricingParamsDto
            {
                InputType = ask.InputType, InputValue = ask.InputValue, SettleDate = settle, Balance = balance,
                DayCount = ask.DayCount, Compounding = ask.Compounding, PayDelay = ask.PayDelay, IsIo = ask.IsIo,
                StartAccrualPeriod = start
            },
            Rates = ask.Rates
        };
    }

    public static IEnumerable<object[]> Asks()
    {
        foreach (var cls in Classes)
        {
            yield return new object[] { cls, "price", 99.5, null! };
            yield return new object[] { cls, "price", 101.25, new List<double[]> { new[] { 1.0, 4.0 }, new[] { 10.0, 4.5 } } };
            yield return new object[] { cls, "yield", 4.75, null! };
        }
    }

    [Theory]
    [MemberData(nameof(Asks))]
    public void A_class_is_priced_off_the_run_exactly_as_posting_its_rows_to_Pricing(
        string cls, string inputType, double inputValue, List<double[]>? rates)
    {
        var ask = new WaterfallPricingDto
        {
            Class = cls, InputType = inputType, InputValue = inputValue, DayCount = "30/360", Compounding = "SemiAnnual",
            PayDelay = 19, PayDay = 20, IsIo = cls == "SI", Rates = rates
        };
        var request = Request(r => r.Pricing = new List<WaterfallPricingDto> { ask });
        var response = Ok(request);
        var got = response.Pricing!.Single();
        got.Error.Should().BeNull();

        var settle = (request.SettleDate ?? request.ProjectionDate).Date;
        var posted = Posted(response.TrancheCashflows[cls], ask, settle);
        var result = new PricingController(NullLogger<PricingController>.Instance).Stats(posted).Result;
        var expected = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PricingResponse>().Subject;

        (got.Price, got.Yield, got.Spread, got.Dm, got.ModifiedDuration, got.Wal, got.AccruedInterest, got.DirtyPrice)
            .Should().Be((expected.Price, expected.Yield, expected.Spread, expected.Dm, expected.ModifiedDuration,
                expected.Wal, expected.AccruedInterest, expected.DirtyPrice));
        (got.Class, got.InputType, got.InputValue, got.Balance, got.StartAccrualPeriod)
            .Should().Be((cls, inputType, inputValue, posted.Params.Balance, posted.Params.StartAccrualPeriod));
    }

    [Theory]
    [InlineData("A", 99.5)]
    [InlineData("VK", 100.0)]
    [InlineData("ZC", 101.25)]
    [InlineData("SI", 3.5)]
    public void A_clean_price_plus_accrued_is_the_price_a_caller_adds_the_accrued_to(string cls, double clean)
    {
        var first = Ok(Request()).TrancheCashflows[cls][0].CashflowDate.Date;
        var settle = first.AddDays(-12); // inside the first accrual period: an accrued to add
        WaterfallPricingDto Ask(double px, bool add) => new()
        {
            Class = cls, InputValue = px, SettleDate = settle, DayCount = "30/360", PayDelay = 19, PayDay = 20,
            IsIo = cls == "SI", AddAccrued = add
        };
        var response = Ok(Request(r => r.Pricing = new List<WaterfallPricingDto> { Ask(clean, true) }));
        var got = response.Pricing!.Single();
        got.Error.Should().BeNull();

        // The caller's two steps: the accrued at par, then the yield at clean + (dirty par - par).
        PricingResponse Post(double px)
        {
            var result = new PricingController(NullLogger<PricingController>.Instance)
                .Stats(Posted(response.TrancheCashflows[cls], Ask(px, false), settle)).Result;
            return (PricingResponse)((OkObjectResult)result).Value!;
        }

        var accrued = Post(100.0).AccruedInterest!.Value;
        accrued.Should().BeGreaterThan(0);
        var dirtyPar = 100.0 + accrued;
        var expected = Post(clean + (dirtyPar - 100.0));
        (got.Price, got.Yield, got.Wal, got.AccruedInterest, got.DirtyPrice)
            .Should().Be((expected.Price, expected.Yield, expected.Wal, expected.AccruedInterest, expected.DirtyPrice));
        got.InputValue.Should().Be(clean, "the answer names the clean price asked");
    }

    [Fact]
    public void Accrued_is_added_to_a_price_only()
    {
        var response = Ok(Request(r => r.Pricing = new List<WaterfallPricingDto>
            { new() { Class = "A", InputType = "yield", InputValue = 4.5, DayCount = "30/360", AddAccrued = true } }));
        response.Pricing!.Single().Error.Should().Be("addAccrued applies to a price, not to input_type 'yield'");
    }

    [Fact]
    public void A_price_plus_accrued_no_yield_solves_at_still_says_the_price_paid()
    {
        var first = Ok(Request()).TrancheCashflows["SI"][0].CashflowDate.Date;
        var response = Ok(Request(r => r.Pricing = new List<WaterfallPricingDto>
        {
            new() { Class = "SI", InputValue = -1000, SettleDate = first.AddDays(-12), DayCount = "30/360", PayDelay = 19,
                PayDay = 20, IsIo = true, AddAccrued = true }
        }));
        var p = response.Pricing!.Single();
        p.Error.Should().NotBeNull();
        p.Yield.Should().BeNull();
        p.Price.Should().BeGreaterThan(-1000, "the clean price plus the accrued");
    }

    [Fact]
    public void Pricing_does_not_need_the_rows_on_the_response()
    {
        var asks = Classes.Select(c => new WaterfallPricingDto
            { Class = c, InputValue = 100, DayCount = "30/360", PayDelay = 19, PayDay = 20, IsIo = c == "SI" }).ToList();
        var withRows = Ok(Request(r => r.Pricing = asks));
        var without = Ok(Request(r =>
        {
            r.Pricing = asks;
            r.Output = new WaterfallOutputDto { TrancheCashflows = new List<string>(), UnderlyingDeals = false };
        }));
        without.TrancheCashflows.Should().BeEmpty();
        JsonSerializer.Serialize(without.Pricing, ApiJson.Options).Should().Be(JsonSerializer.Serialize(withRows.Pricing, ApiJson.Options));
        withRows.Pricing!.Select(p => p.Class).Should().Equal(Classes, "answers come back in the order asked");
    }

    [Fact]
    public void A_class_with_nothing_to_price_is_answered_with_why_and_the_rest_are_priced()
    {
        var response = Ok(Request(r => r.Pricing = new List<WaterfallPricingDto>
        {
            new() { Class = "NOT_A_CLASS", InputValue = 100, DayCount = "30/360" },
            new() { Class = "A", InputValue = 100, DayCount = "30/360", SettleDate = new DateTime(2099, 1, 1) },
            new() { Class = "A", InputValue = 100, DayCount = "30/360", Compounding = "Fortnightly" },
            new() { Class = "A", InputValue = 100, DayCount = "30/360" }
        }));
        var p = response.Pricing!;
        p[0].Error.Should().Be("Class NOT_A_CLASS is not a class of this run, so there is nothing to price.");
        p[1].Error.Should().StartWith("Class A makes its last payment on ").And.Contain("before the settle date 2099-01-01");
        p[2].Error.Should().StartWith("Unknown compounding 'Fortnightly'");
        p[3].Error.Should().BeNull();
        p[3].Yield.Should().NotBeNull();
        p.Take(3).Should().OnlyContain(x => x.Yield == null && x.Price == null);
    }

    // --------------------------------------------------------------------------- the stream's own terms

    private static List<TrancheCashflowDto> Rows(params (DateTime Date, double Interest, double Principal)[] rows) =>
        rows.Select(r => new TrancheCashflowDto { CashflowDate = r.Date, Interest = r.Interest, ScheduledPrincipal = r.Principal }).ToList();

    [Fact]
    public void The_accrual_start_is_the_last_payment_before_settlement()
    {
        var rows = Rows((new DateTime(2026, 1, 20), 1, 1), (new DateTime(2026, 2, 20), 1, 1), (new DateTime(2026, 3, 20), 1, 1));
        WaterfallPricing.AccrualStart(rows, new DateTime(2026, 3, 1), 20).Should().Be(new DateTime(2026, 2, 20));
        WaterfallPricing.AccrualStart(rows, new DateTime(2026, 2, 20), 20).Should().Be(new DateTime(2026, 1, 20), "a payment ON the settle date is not before it");
    }

    [Fact]
    public void A_settlement_before_the_first_payment_accrues_from_a_month_before_it_on_the_pay_day()
    {
        var rows = Rows((new DateTime(2026, 3, 31), 1, 1), (new DateTime(2026, 4, 30), 1, 1));
        var settle = new DateTime(2026, 3, 15);
        WaterfallPricing.AccrualStart(rows, settle, 31).Should().Be(new DateTime(2026, 2, 28), "clamped to the month");
        WaterfallPricing.AccrualStart(rows, settle, 15).Should().Be(new DateTime(2026, 2, 15));
        WaterfallPricing.AccrualStart(rows, settle, null).Should().Be(new DateTime(2026, 2, 28), "the first row's day, clamped");
        WaterfallPricing.AccrualStart(Rows((new DateTime(2026, 1, 25), 1, 1)), new DateTime(2026, 1, 2), 25)
            .Should().Be(new DateTime(2025, 12, 25), "January steps back into December");
        WaterfallPricing.AccrualStart(new List<TrancheCashflowDto>(), settle, 20).Should().BeNull();
    }

    [Fact]
    public void Nothing_to_price_says_whether_the_class_paid_off_before_settlement_or_never_paid()
    {
        var settle = new DateTime(2026, 6, 1);
        WaterfallPricing.NothingToPrice(Rows((new DateTime(2026, 7, 20), 1, 0)), settle, "A").Should().BeNull();
        WaterfallPricing.NothingToPrice(Rows((new DateTime(2026, 4, 20), 1, 0), (new DateTime(2026, 7, 20), 0, 0)), settle, "A")
            .Should().Be("Class A makes its last payment on 2026-04-20, before the settle date 2026-06-01 — there is nothing " +
                         "left to price. Settle on or before 2026-04-20 to price it.");
        WaterfallPricing.NothingToPrice(Rows((new DateTime(2026, 7, 20), 0, 0)), settle, "A")
            .Should().Be("Class A is paid off — it pays nothing for the whole projection from 2026-07-20, so there is nothing to price.");
        WaterfallPricing.NothingToPrice(new List<TrancheCashflowDto>(), settle, "A")
            .Should().Be("Class A has no cashflows — there is nothing to price.");
    }

    [Fact]
    public void Pricing_still_answers_400s_as_before()
    {
        var bad = new PricingController(NullLogger<PricingController>.Instance).Stats(new PricingRequest
        {
            Cashflows = new List<CashflowEntryDto> { new() { Date = new DateTime(2026, 2, 1), Interest = 1, Principal = 100 } },
            Params = new PricingParamsDto { InputType = "spread", InputValue = 100, SettleDate = new DateTime(2026, 1, 1), Balance = 100 }
        }).Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        var body = JsonDocument.Parse(JsonSerializer.Serialize(bad.Value)).RootElement;
        body.EnumerateObject().Select(p => p.Name).Should().Equal("error");
        body.GetProperty("error").GetString().Should().Be("Rates must be provided when input_type is 'spread'");
    }
}

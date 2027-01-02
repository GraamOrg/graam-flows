using System.Text.Json;
using System.Text.Json.Serialization;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.Api.Models;

/// <summary>
/// Deserializes JSON null as 0.0 for non-nullable double fields.
/// </summary>
public class NullableDoubleAsZeroConverter : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return 0.0;
        return reader.GetDouble();
    }

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value);
    }
}

// ============== Request Models ==============

public class WaterfallRequest
{
    public List<PeriodCashflowDto> CollateralCashflows { get; set; } = new();
    public DealDto Deal { get; set; } = new();

    public Dictionary<string, List<double[]>>?
        MarketRates { get; set; } // e.g., {"SOFR30Avg": [[0.25, 5.0], [1.0, 4.8]]}

    public DateTime ProjectionDate { get; set; }

    /// <summary>
    ///     Settlement date the caller is measuring from. Optional; falls back to
    ///     <see cref="ProjectionDate" />, which is what this endpoint used unconditionally
    ///     before — so an omitted value keeps the previous behaviour exactly.
    ///
    ///     They are NOT the same thing and callers already distinguish them: harmony's
    ///     sensitivity tie-out projects from 2025-03-02 on an NQM deal and settles on the
    ///     closing date 2025-04-14, and its pricing path settles on TODAY by design
    ///     ("an IC analysis run today should price as of today, not the deal's historical
    ///     closing date"). The projection start is where cashflows begin; settlement is where
    ///     the holder's clock starts.
    ///
    ///     It has been sent on the wire as "settleDate" for some time and silently DROPPED,
    ///     because no property bound it and System.Text.Json ignores unmapped members. Nothing
    ///     broke only because nothing here consumed a settle date the caller chose — the
    ///     moment this endpoint returns anything settle-anchored (a WAL), that silence becomes
    ///     a wrong number.
    /// </summary>
    public DateTime? SettleDate { get; set; }

    /// <summary>
    ///     Underlying deals stated once and held by name (<see cref="UnderlyingDealDto.DealName" />) from any
    ///     group at any depth of the deal's tree: each entry is a deal with its collateral group(s) and current
    ///     balances, and no holdings. A deal held through several paths (a diamond) is then stated, read and
    ///     checked once, where stated inline it is repeated under every holder. Absent, every underlying deal
    ///     is stated inline.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UnderlyingDealDto>? UnderlyingDeals { get; set; }

    /// <summary>
    ///     Ask for <see cref="WaterfallResponse.CashLedger" />: for every step, what it took off the
    ///     waterfall's running totals against the cash the classes were paid, and what was left at
    ///     the end of a period with no class to take it. The cashflows are the same with it on or
    ///     off. Off unless stated.
    /// </summary>
    public bool? ReportCashLedger { get; set; }

    /// <summary>
    ///     The collateral assumptions the posted cashflows were projected under
    ///     (graam-harmony#5577). Used ONLY to project collateral the reinvestment loop BUYS.
    ///
    ///     This endpoint takes collateral cashflows that are already projected, so it never
    ///     needed prepayment or default assumptions for the posted pool — and did not have
    ///     them. When graam-flows#62 added reinvestment over HTTP, the cohorts it buys were
    ///     projected with the zeroed placeholder this controller builds for trigger forecasts,
    ///     so every reinvested asset ran at CPR 0 / CDR 0 / severity 0: a pool that never
    ///     prepays and never defaults, silently, inside an otherwise correct run.
    ///
    ///     Optional, and omitting it keeps the previous behaviour exactly — but the response's
    ///     <see cref="WaterfallResponse.ReinvestmentAssumptionResolution" /> then says the
    ///     cohorts ran on zeros, so a consumer is never left to assume otherwise.
    /// </summary>
    public AssumptionsDto? Assumptions { get; set; }

    public List<TriggerForecastDto>? TriggerForecasts { get; set; }

    /// <summary>
    /// Current tranche factors/balances. Keys are tranche names.
    /// Values can be:
    ///   - A number (factor, e.g., 0.5 means 50% of original balance remaining)
    ///   - An object with "balance" property (explicit current balance, used for OC tranches)
    /// Example: { "A-1": 0.0, "C": 0.028, "CERTIFICATES": { "balance": 45000000 } }
    /// </summary>
    public Dictionary<string, FactorEntry>? Factors { get; set; }

    /// <summary>
    ///     Return the collateral cashflows the waterfall distributed, and the asset-reinvestment
    ///     purchases, on the response. Off by default so existing responses are unchanged.
    /// </summary>
    public bool IncludeCollateralCashflows { get; set; }

    /// <summary>
    ///     Classes to price off this run's own cashflows, as <c>/api/Pricing</c> prices a stream: each entry is
    ///     answered on <see cref="WaterfallResponse.Pricing" />, in order. The stream is the class's rows as
    ///     <see cref="WaterfallResponse.TrancheCashflows" /> carries them (principal = scheduled + unscheduled),
    ///     the balance bought is the class's begin balance on its first row on or after the settle date, and
    ///     the accrual start is the last row before it (see <see cref="WaterfallPricingDto" />). A caller that
    ///     wants only yields need not be sent, and send back, the cashflows. Absent, nothing is priced.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WaterfallPricingDto>? Pricing { get; set; }

    /// <summary>
    ///     What the response carries (<see cref="WaterfallOutputDto" />). Absent, it carries everything it
    ///     always has.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WaterfallOutputDto? Output { get; set; }
}

/// <summary>
///     One class to price off the run (<see cref="WaterfallRequest.Pricing" />). The conventions are the class's
///     own and the caller's to state, as on <c>/api/Pricing</c>; the stream, the balance and the accrual start
///     are read off the run.
/// </summary>
public class WaterfallPricingDto
{
    /// <summary>The class, by its name in <see cref="WaterfallResponse.TrancheCashflows" />.</summary>
    public string Class { get; set; } = "";

    /// <summary>"price" | "yield" | "spread", as on <c>/api/Pricing</c>.</summary>
    public string InputType { get; set; } = "price";

    public double InputValue { get; set; }

    /// <summary>The date bought. Absent, the request's settle date.</summary>
    public DateTime? SettleDate { get; set; }

    public string DayCount { get; set; } = "Actual360";
    public string Compounding { get; set; } = "SemiAnnual";
    public int PayDelay { get; set; }

    /// <summary>
    ///     The class's payment day of the month: places the accrual start of a settlement before the first
    ///     row (one month before the first row, on this day). Absent, the first row's day.
    /// </summary>
    public int? PayDay { get; set; }

    /// <summary>Interest-only: the WAL is read off the notional's decline.</summary>
    public bool IsIo { get; set; }

    /// <summary>
    ///     With <see cref="InputType" /> "price": <see cref="InputValue" /> is the CLEAN price, and the class is
    ///     bought at it plus the accrued interest its own rows carry at settlement (the result's
    ///     <see cref="WaterfallPricingResultDto.Price" /> is the price paid), as a document whose notes accrue
    ///     before settlement strikes its yields. The accrued is the one <c>/api/Pricing</c> reports for the class.
    /// </summary>
    public bool AddAccrued { get; set; }

    /// <summary>A rate curve, [[term, rate], ...], for spread, DM and duration.</summary>
    public List<double[]>? Rates { get; set; }
}

/// <summary>
///     What a waterfall response carries (<see cref="WaterfallRequest.Output" />). Every part left unsaid is
///     carried as before, so <c>{}</c> is the whole response.
/// </summary>
public class WaterfallOutputDto
{
    /// <summary>
    ///     The classes whose rows <see cref="WaterfallResponse.TrancheCashflows" /> carries. Absent, every class's;
    ///     empty, none. A class the run has no rows for is simply not there. Named, the response also carries
    ///     <see cref="WaterfallResponse.TrancheRowCounts" />: every class of the run, and how many rows it has.
    /// </summary>
    public List<string>? TrancheCashflows { get; set; }

    /// <summary><see cref="WaterfallResponse.Summary" />. Absent or true, carried.</summary>
    public bool? Summary { get; set; }

    /// <summary>
    ///     <see cref="WaterfallResponse.UnderlyingDeals" />: every class of every underlying deal, as its own
    ///     waterfall paid it. Absent or true, carried. It can be half a re-REMIC's response.
    /// </summary>
    public bool? UnderlyingDeals { get; set; }

    /// <summary><see cref="WaterfallResponse.UnderlyingCashflows" />. Absent or true, carried.</summary>
    public bool? UnderlyingCashflows { get; set; }
}

/// <summary>A <see cref="WaterfallPricingDto" />'s answer: <c>/api/Pricing</c>'s, or why there is none.</summary>
public class WaterfallPricingResultDto
{
    public string Class { get; set; } = "";
    public string InputType { get; set; } = "";
    public double InputValue { get; set; }
    public double? Price { get; set; }
    public double? Yield { get; set; }
    public double? Spread { get; set; }
    public double? Dm { get; set; }
    public double? ModifiedDuration { get; set; }
    public double? Wal { get; set; }
    public double? AccruedInterest { get; set; }
    public double? DirtyPrice { get; set; }

    /// <summary>The balance bought: the class's begin balance on its first row on or after the settle date.</summary>
    public double? Balance { get; set; }

    /// <summary>The accrual start the accrued interest was struck from.</summary>
    public DateTime? StartAccrualPeriod { get; set; }

    /// <summary>Why the class has no price: absent from the run, nothing left to price, or the solver's refusal.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }
}

/// <summary>
/// Factor entry that can represent either a factor (0-1) or an explicit balance.
/// For regular tranches: currentBalance = originalBalance * factor
/// For OC tranches: use balance directly (originalBalance is typically 0)
/// </summary>
[JsonConverter(typeof(FactorEntryConverter))]
public class FactorEntry
{
    /// <summary>
    /// Factor value (0-1). If set, currentBalance = originalBalance * factor
    /// </summary>
    public double? Factor { get; set; }

    /// <summary>
    /// Explicit current balance. Used for OC/Modeling tranches where factor doesn't apply.
    /// </summary>
    public double? Balance { get; set; }

    /// <summary>
    /// Allows implicit conversion from double for simple factor values
    /// </summary>
    public static implicit operator FactorEntry(double factor) => new() { Factor = factor };
}

public class DealDto
{
    public string DealName { get; set; } = "";
    public List<TrancheDto> Tranches { get; set; } = new();
    public string WaterfallType { get; set; } = "Sequential"; // Sequential, Passthrough, Agency
    public List<DealStructureDto>? DealStructures { get; set; }
    public List<DealStructureDto>? ClassGroups { get; set; } // Alias for DealStructures (JSON schema naming)
    public List<TriggerDto>? Triggers { get; set; }
    public List<PayRuleDto>? PayRules { get; set; }
    public List<DealVariableDto>? DealVariables { get; set; }
    public List<DealVariableDto>? Variables { get; set; } // Alias for DealVariables (JSON schema naming)
    public List<ScheduledVariableDto>? ScheduledVariables { get; set; }
    public List<ExpenseDto>? Expenses { get; set; }
    public List<ExchangeShareDto>? ExchangeShares { get; set; }

    /// <summary>
    ///     Structured waterfall definition (alternative to PayRules DSL).
    ///     If provided, the transformer generates PayRules from this structure.
    /// </summary>
    public WaterfallStructureDto? Waterfall { get; set; }

    /// <summary>
    ///     Unified waterfall with steps-based format.
    ///     Eliminates classGroups - all cashflow distribution (interest, principal, writedown)
    ///     is explicit in the steps array.
    /// </summary>
    public UnifiedWaterfallDto? UnifiedWaterfall { get; set; }

    // Deal metadata
    public string? DealType { get; set; }
    public string? Trustee { get; set; }
    public string? Issuer { get; set; }
    public string? InterestTreatment { get; set; } = "Collateral";
    public double? BalanceAtIssuance { get; set; }

    /// <summary>
    /// Closing/settlement date of the deal. Used to set FirstSettleDate on tranches
    /// for accurate first-period interest accrual. If not set, FirstSettleDate defaults
    /// to FirstPayDate minus one month.
    /// </summary>
    public DateTime? ClosingDate { get; set; }

    /// <summary>
    /// Date from which collateral cashflows participate in distributions.
    ///
    /// The BOND side of this already has a knob — <see cref="ClosingDate"/> sets each
    /// tranche's FirstSettleDate and so its first accrual. The collateral side had none:
    /// the boundary was derived from whichever tranche happened to be FIRST in the list,
    /// snapped to the 1st of its month. That asymmetry is why callers moved the projection
    /// date to express a collateral intent.
    ///
    /// Null keeps the derived boundary, so existing requests are unaffected.
    /// </summary>
    public DateTime? CollateralAccrualStartDate { get; set; }

    /// <summary>
    ///     Each collateral group's own first Payment Date, for a deal whose groups start in different
    ///     months ("beginning in June 2026 or, solely with respect to a Group 1 Class, July 2026"):
    ///     <c>{"1": "2026-07-15", "2": "2026-06-15"}</c>. Every group the collateral carries is stated.
    ///     Absent or empty, every group starts on the deal's, as before.
    ///
    ///     The groups' rows are posted as they are projected, all from one month. Under the default
    ///     <see cref="FirstPeriodCollateralPolicy" /> (Align) a group's first month of collateral funds its
    ///     own first Payment Date, its second the next, so a group that starts a month later pays each
    ///     month's collections a month later; its classes' first accrual is held to one month before
    ///     their first Payment Date. Fold and Drop apply up to the group's own first month. A class
    ///     states a <see cref="TrancheDto.FirstPayDate" /> in its group's month, or none and takes the
    ///     group's date. The payment delay a class is priced at is still the caller's
    ///     (<see cref="WaterfallPricingDto.PayDelay" />): 44 days, not 14, for a class paid on the 15th
    ///     that accrues over the second preceding month.
    ///
    ///     Refused: a class paid by, or following, groups that start in different months; a deal that
    ///     does not pay monthly; <see cref="CollateralAccrualStartDate" /> or <see cref="Reinvestment" />
    ///     beside it; and an underlying deal (<see cref="UnderlyingDealDto" />) that states it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, DateTime>? GroupFirstPayDates { get; set; }

    /// <summary>
    /// What to do with collateral periods dated before the first distribution:
    /// "Align" (re-date them onto the pay schedule, folding whatever that cannot reach —
    /// the historical behaviour, and THE DEFAULT when omitted), "Fold" (accumulate them
    /// into the first distribution), or "Drop" (exclude them, paying that principal to
    /// nobody and writing it down nowhere).
    ///
    /// Anything else is rejected rather than defaulted, and the rejection happens when the
    /// deal is built rather than when the branch is first reached, so a typo fails on every
    /// deal and not only on one that happens to have a pre-boundary period.
    /// </summary>
    public string? FirstPeriodCollateralPolicy { get; set; }

    /// <summary>
    ///     Revolving / reinvesting collateral-pool configuration (optional).
    ///     Bound but not yet consumed by the engine (graam-flows#48); the
    ///     reinvestment loop is graam-flows#49.
    /// </summary>
    public ReinvestmentDto? Reinvestment { get; set; }
}

/// <summary>
///     Deal-level revolving / reinvesting collateral-pool configuration. During
///     the reinvestment window, eligible principal proceeds buy new collateral
///     (Templates) up to Target, less Holdback.
/// </summary>
public class ReinvestmentDto
{
    /// <summary>End of the reinvestment window (required).</summary>
    public DateTime ReinvestEndDate { get; set; }

    /// <summary>Optional start of the window; defaults to the projection start.</summary>
    public DateTime? ReinvestStartDate { get; set; }

    /// <summary>Plain balance target the pool is reinvested up to. Used when TargetSchedule is empty.</summary>
    public double Target { get; set; }

    /// <summary>Optional per-period balance target (index 0 = first projection period); clamps at the end.</summary>
    public double[]? TargetSchedule { get; set; }

    /// <summary>
    ///     Reinvest every eligible proceed with no balance target (default false). Wins over
    ///     Target / TargetSchedule, which a caller may still send as the fallback an engine
    ///     predating this field applies; purchases then report targetBalance null.
    /// </summary>
    public bool? ReinvestAllEligibleProceeds { get; set; }

    /// <summary>
    ///     During the reinvestment period, buy only on Payment Dates with the proceeds collected
    ///     since the last one (no intra-period reinvestment). Default false: buy monthly.
    /// </summary>
    public bool? ReinvestOnPaymentDatesOnly { get; set; }

    /// <summary>Fraction of eligible proceeds released instead of reinvested (default 0).</summary>
    public double Holdback { get; set; }

    /// <summary>Reinvest scheduled principal (default true).</summary>
    public bool? ReinvestScheduledPrincipal { get; set; }

    /// <summary>Reinvest prepayments / unscheduled principal (default true).</summary>
    public bool? ReinvestPrepayments { get; set; }

    /// <summary>Reinvest recoveries (default false).</summary>
    public bool? ReinvestRecoveries { get; set; }

    /// <summary>
    ///     Optional end of a second, narrower reinvestment window running on from
    ///     <see cref="ReinvestEndDate" />. Omit for the pre-existing behaviour (reinvestment
    ///     stops at the reinvestment end date).
    /// </summary>
    public DateTime? PostReinvestmentEndDate { get; set; }

    /// <summary>Reinvest scheduled principal in the post-reinvestment window (default false).</summary>
    public bool? PostReinvestScheduledPrincipal { get; set; }

    /// <summary>Reinvest prepayments in the post-reinvestment window (default true).</summary>
    public bool? PostReinvestPrepayments { get; set; }

    /// <summary>Reinvest recoveries in the post-reinvestment window (default true).</summary>
    public bool? PostReinvestRecoveries { get; set; }

    /// <summary>Reinvestment asset templates; allocations sum to 100.</summary>
    public List<ReinvestTemplateDto> Templates { get; set; } = new();
}

/// <summary>
///     One reinvestment asset template. Reuses the asset parameter set plus a
///     purchase price and a synthetic flag.
/// </summary>
public class ReinvestTemplateDto
{
    /// <summary>Share of eligible proceeds for this template, in percent.</summary>
    public double AllocationPct { get; set; }

    /// <summary>Purchase price (percent of par). Ignored for synthetic templates (priced at par).</summary>
    public double Price { get; set; } = 100.0;

    /// <summary>Synthetic (TBA) collateral, priced at par.</summary>
    public bool IsSynthetic { get; set; }

    /// <summary>Coupon style (FRM / ARM / STEP).</summary>
    public InterestRateType InterestRateType { get; set; } = InterestRateType.FRM;

    /// <summary>Principal-repayment style (typically Bullet for reinvested collateral).</summary>
    public AmortizationType AmortizationType { get; set; } = AmortizationType.Bullet;

    /// <summary>
    ///     The reinvested asset's day count: "30/360" (the default when absent) or "Actual/360".
    ///     Any other spelling is rejected.
    /// </summary>
    public string? DayCount { get; set; }

    /// <summary>Payments a year of the bought collateral: 12 (default), 6, 4, 3, 2 or 1.</summary>
    public int? PaymentFrequency { get; set; }

    /// <summary>Fixed coupon rate (annual %).</summary>
    public double CouponRate { get; set; }

    /// <summary>Forward-curve index for a floating coupon (None for fixed).</summary>
    public MarketDataInstEnum IndexName { get; set; } = MarketDataInstEnum.None;

    /// <summary>Spread over the index for a floating coupon (annual %).</summary>
    public double IndexMargin { get; set; }

    /// <summary>Floor on the index of a floating coupon (annual %); null applies none.</summary>
    public double? IndexFloor { get; set; }

    /// <summary>All-in coupon floor (annual %); null applies none.</summary>
    public double? LifeFloor { get; set; }

    /// <summary>Term to maturity in months.</summary>
    public int TermMonths { get; set; }

    /// <summary>Months the bought collateral has already run when bought (default 0: new).</summary>
    public int AgeMonths { get; set; }

    /// <summary>Servicing fee (annual %).</summary>
    public double ServiceFee { get; set; }
}

/// <summary>
/// OC target configuration for auto ABS turbo paydown.
/// Target OC calculation depends on FormulaType:
/// - "max" (default): MAX(TargetPct * PoolBalance, FloorAmt)
/// - "sum_of": TargetPct * PoolBalance + FloorAmt
/// </summary>
public class OcTargetDto
{
    /// <summary>Target OC as percentage of pool balance (e.g., 0.2335 = 23.35%)</summary>
    public double TargetPct { get; set; }

    /// <summary>Floor OC amount in dollars (e.g., 9058854)</summary>
    public double FloorAmt { get; set; }

    /// <summary>Optional: Floor as percentage of cutoff balance (e.g., 0.015 = 1.5%)</summary>
    public double? FloorPct { get; set; }

    /// <summary>Optional: Cutoff pool balance for floor calculation</summary>
    public double? CutoffBalance { get; set; }

    /// <summary>
    /// Formula type for OC target calculation:
    /// - "max" (default): Target OC = MAX(TargetPct * PoolBalance, FloorAmt)
    /// - "sum_of": Target OC = TargetPct * PoolBalance + FloorAmt
    /// </summary>
    public string? FormulaType { get; set; }

    /// <summary>
    /// If true, OC target is based on cutoff/initial pool balance (static target).
    /// If false (default), OC target is based on current pool balance (dynamic target).
    /// Most auto ABS deals use current pool balance: "X% of aggregate Collateral Balance
    /// as of the end of the related collection period."
    /// </summary>
    public bool UseInitialBalance { get; set; }

    /// <summary>
    /// Optional: at or below this share of <see cref="CutoffBalance"/> (0.10 = 10%) the target OC
    /// is the whole pool — the turbo pays the notes with all the excess.
    /// </summary>
    public double? FullTurboPoolPct { get; set; }

    /// <summary>
    /// Optional: the yield supplement overcollateralization schedule. With it the OC is measured on
    /// the Adjusted Pool Balance (the pool less each Payment Date's YSOC), and <see cref="TargetPct"/>
    /// is a share of the Adjusted Pool Balance.
    /// </summary>
    public YsocDto? Ysoc { get; set; }

    /// <summary>
    /// Optional: dollars taken off the formula's target, e.g. the reserve account's required amount
    /// ("14.75% of the Pool Balance; minus the amount required to be on deposit in the reserve
    /// account"). Zero or more.
    /// </summary>
    public double? SubtractAmt { get; set; }

    /// <summary>
    /// Optional: the least the target ever is, in dollars, after <see cref="SubtractAmt" /> ("the
    /// greater of (a) the sum of 16.00% of the Pool Balance and 1.00% of the cutoff Pool Balance and
    /// (b) 1.50% of the cutoff Pool Balance"). Zero or more.
    /// </summary>
    public double? MinimumAmt { get; set; }

    /// <summary>
    /// Optional: the most the formula's target is, in dollars, before <see cref="SubtractAmt" /> ("the
    /// lesser of (i) 8.00% of the pool balance and (ii) 4.50% of the initial pool balance"). Zero or more.
    /// </summary>
    public double? CapAmt { get; set; }

    /// <summary>
    /// Optional: the <see cref="TargetPct" /> in force on every Payment Date after each of
    /// <c>classes</c> is paid in full (a class is paid in full on an earlier Payment Date when it
    /// opens the period with no balance), as the YSOC's own switch reads it.
    /// </summary>
    public OcTargetStepDownDto? AfterPaidInFull { get; set; }

    /// <summary>
    /// Optional: the <see cref="TargetPct" /> in force for every period whose collateral is dated
    /// after <c>date</c> ("X% of the initial pool balance during the revolving period ... Y% during
    /// the amortization period"). Not with <see cref="AfterPaidInFull" />.
    /// </summary>
    public OcTargetDateStepDto? AfterDate { get; set; }

    /// <summary>
    /// Optional: true when <see cref="TargetPct" /> is a share of the pool, not of the Adjusted Pool
    /// Balance, on a YSOC deal ("the excess of 1.50% of the current pool balance over ..."). Absent
    /// or false: the share is of the balance the OC is measured on, as before.
    /// </summary>
    public bool? TargetPctOfPool { get; set; }
}

/// <summary>The OC target share once every one of <c>classes</c> has been paid in full.</summary>
public class OcTargetStepDownDto
{
    public List<string> Classes { get; set; } = new();
    public double TargetPct { get; set; }
}

/// <summary>The OC target share for every period whose collateral is dated after <c>date</c>.</summary>
public class OcTargetDateStepDto
{
    public DateTime? Date { get; set; }
    public double TargetPct { get; set; }
}

/// <summary>
/// A yield supplement overcollateralization schedule, as the prospectus prints it: the amount for
/// each Payment Date, by month.
/// </summary>
public class YsocDto
{
    /// <summary>The YSOC for each Payment Date.</summary>
    public List<YsocAmountDto> Schedule { get; set; } = new();

    /// <summary>Optional: the schedule for Payment Dates after named classes are paid in full.</summary>
    public YsocSwitchDto? AfterPaidInFull { get; set; }
}

/// <summary>One Payment Date's YSOC: <c>month</c> is "YYYY-MM".</summary>
public class YsocAmountDto
{
    public string Month { get; set; } = "";
    public double Amount { get; set; }
}

/// <summary>The schedule in force once every one of <c>classes</c> has been paid in full.</summary>
public class YsocSwitchDto
{
    public List<string> Classes { get; set; } = new();
    public List<YsocAmountDto> Schedule { get; set; } = new();
}

public class DealVariableDto
{
    public string VariableName { get; set; } = "";
    public string VariableValue { get; set; } = "";
    public string? VariableValue2 { get; set; }
    public string GroupNum { get; set; } = "1";
    public bool IsForecastable { get; set; } = false;
}

public class ScheduledVariableDto
{
    public string VariableName { get; set; } = "";
    public DateTime BeginDate { get; set; }
    public DateTime EndDate { get; set; }
    public double Value { get; set; }
    public int GroupNum { get; set; } = 1;
    public string? Description { get; set; }
}

public class ExpenseDto
{
    public string ExpenseName { get; set; } = "";
    public string? Description { get; set; }
    public string Formula { get; set; } = "";
    public int GroupNum { get; set; } = 1;
}

public class ExchangeShareDto
{
    public string ExchangeTranche { get; set; } = "";
    public List<ExShareDto> Shares { get; set; } = new();

    /// <summary>
    ///     How the class shares in the prepayment penalties its component is paid, for a class exchanged
    ///     for one other: "byBalance", all of them on the part exchanged ("allocated concurrently to MX
    ///     Classes ..., pro rata based on their then current outstanding Class Principal Balance"), whatever
    ///     its coupon; or "none", for a class the document leaves out, such as the interest-only strip.
    ///     Absent: they are shared as the component's interest is, by coupon when the class states one.
    /// </summary>
    public string? PrepaymentPenalties { get; set; }
}

public class ExShareDto
{
    public string TrancheName { get; set; } = "";
    public double ShareAmount { get; set; }
}

public class TrancheDto
{
    public string TrancheName { get; set; } = "";

    [System.Text.Json.Serialization.JsonConverter(typeof(NullableDoubleAsZeroConverter))]
    public double OriginalBalance { get; set; }
    public double Factor { get; set; } = 1.0;

    /// <summary>
    /// What the class had been written down by, and not yet written back up, at the projection
    /// date: the class's unreimbursed Applied Realized Loss Amount on the trustee report. Only a
    /// deal that names WRITEUP reads it (graam-harmony#6199 Q13).
    /// </summary>
    public double? WrittenDown { get; set; }
    public string CouponType { get; set; } = "Fixed"; // Fixed, Floating, TrancheWac, None, ResidualInterest
    public double? FixedCoupon { get; set; }
    public double? FloaterSpread { get; set; }
    public string? FloaterIndex { get; set; } // Libor1M, Sofr30Avg, TermSofr1M, etc.
    /// <summary>
    /// A Floating coupon's multiplier on its index: the coupon is
    /// <c>FloaterSpread + index × ResetSlope</c>, then held within <see cref="Floor"/> and
    /// <see cref="Cap"/>. An inverse floater states a negative one: "12.10% − (30-day Average
    /// SOFR × 2)" is a <see cref="FloaterSpread"/> of 1210 (basis points) and a slope of −2.
    /// Null or 0 is 1, a plain floater.
    /// </summary>
    public double? ResetSlope { get; set; }
    public double Cap { get; set; } = 100.0;
    public double Floor { get; set; } = 0.0;
    /// <summary>
    /// Payments per year (12 = monthly, 4 = quarterly, 2 = semi-annual, 1 = annual).
    /// This is NOT months between payments. Must match the cadence of the collateral
    /// cashflows — <c>/api/calccollateral</c> emits monthly cashflows, so tranches
    /// settled from that output should use 12.
    /// </summary>
    public int PayFrequency { get; set; } = 12;
    public int PayDelay { get; set; } = 0;
    public int PayDay { get; set; } = 25;
    /// <summary>
    /// The note's day count: "30/360" (Bond Basis, the default), "30/360 SIA" (US securities: the
    /// last day of February is day 30 — a first period from a February 28 closing to March 15
    /// is 15 days, not Bond Basis's 17), "Actual/360", "Actual/365", "Actual/Actual", "30/360E".
    /// </summary>
    public string DayCount { get; set; } = "30/360";
    public string BusinessDayConvention { get; set; } = "Following";
    public string CashflowType { get; set; } = "PI"; // PI, IO, PO
    public string TrancheType { get; set; } = "Offered"; // Offered, Residual, Notional
    public string? ClassReference { get; set; }

    /// <summary>A CMBS vertical interest, as the stored deal marks it (see ProrataStructure).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("_verticalInterest")]
    public bool VerticalInterest { get; set; }

    // #3691: for a class-cut IO strip (TrancheType="Notional"), the funded bond whose
    // amortization its notional tracks (e.g. A-1AX -> A-1A). Distinct from ClassReference
    // (class-GROUP membership); this becomes the DealStructure's ExchangableTranche.
    public string? NotionalReference { get; set; }

    /// <summary>
    ///     A notional that follows its references at different shares of each: the share of each class
    ///     or collateral reference ("GROUP_9", "SUBGROUP_1B") named in <see cref="NotionalReference" />, a
    ///     fraction (0.611520076876 for 61.152%). The notional is paid down by the sum, over those
    ///     references, of its share times the reference's principal (a class's, a group's collateral's, a
    ///     subgroup's), and written down the same way. Classes and collateral together ("60% of the Group 9
    ///     Trust Assets and 10% of Class HA": "GROUP_9,HA" with {GROUP_9: 0.6, HA: 0.1}) are followed only
    ///     with a weight for each. Absent: the notional follows its classes at one share, its original over
    ///     theirs, or one group's or subgroups' collateral from the share it began the period at. Every
    ///     reference named must have one; none is taken as 1.
    /// </summary>
    public Dictionary<string, double>? NotionalWeights { get; set; }

    /// <summary>
    ///     A notional that ends: "62.5% of KC for the first six Accrual Periods and 0% thereafter"
    ///     (GNMA 2010-029's IK). The notional is paid off, whole, at the first cash-flow date on or after
    ///     this date, so it accrues interest through the period that date pays and none after. The
    ///     caller dates it between the last period's Distribution Date and the one before. Null: the
    ///     notional runs for the life of the classes it follows, as before. An interest-only exchange class
    ///     received for notionals that end states the same date.
    /// </summary>
    public DateTime? NotionalEndDate { get; set; }

    /// <summary>
    ///     A notional on a dollar band of what its <see cref="NotionalReference" /> names: one group's or
    ///     subgroup's collateral ("GROUP_2", "SUBGROUP_5A"), or one or more classes with principal, their
    ///     balances together ("GA,GB,GZ": "the last $283,338,000 of GA, GB and GZ (in the aggregate)"). The
    ///     bounds are dollars of that balance: "the first $X" of a balance B is {from: B - X, to: B}, "the last $X" {from: 0, to: X}, "the
    ///     second $X" after a first $Y {from: B - Y - X, to: B - Y}. After each period the notional is its weight
    ///     (<see cref="NotionalWeights" />, "9.9777776% of the first $49,554,562.13 of the Group 2 Trust Assets";
    ///     1 when none is stated; classes share one) times clamp(balance - from, 0, to - from), so it is paid down as the
    ///     balance falls through the band. Its original balance must be weight × (to - from),
    ///     to the whole dollar a document prints, and is what it starts at.
    /// </summary>
    public NotionalSliceDto? NotionalSlice { get; set; }

    /// <summary>
    ///     How the class is paid, in the engine's own terms: "Sequential" (on its own balance),
    ///     "Notional" (on a notional that follows the classes or collateral groups named in
    ///     <see cref="NotionalReference" />, comma-separated, e.g. "A1,A2" or "GROUP_1"),
    ///     "ExcessServicing" (out of the servicing fee) or "Exchange" (mirrors the components its
    ///     exchange shares name).
    ///
    ///     Optional. When it is absent the engine derives the pay source from the class's other
    ///     fields exactly as before, including the "IOS" name test for a servicing strip. When it
    ///     is stated it is used as stated, and a statement the class cannot be paid by is refused.
    /// </summary>
    public string? PayFrom { get; set; }

    public DateTime? FirstPayDate { get; set; }

    /// <summary>
    ///     The date this class's first accrual period begins, as its document states it, which is not
    ///     always the deal's closing date. The period ends <see cref="PayDelay" /> days before the first
    ///     Payment Date: a class paid on July 25 for the calendar month before states June 1 and a delay
    ///     of 24, and accrues 30 days. Not the date one month before the first payment (June 25), which
    ///     would accrue 6.
    ///
    ///     Optional and null by default: when absent, FirstSettleDate is derived exactly as
    ///     before (deal ClosingDate, else FirstPayDate - 1 month, else the factor date), so every
    ///     existing caller is byte-identical.
    /// </summary>
    public DateTime? FirstSettleDate { get; set; }
    public DateTime? StatedMaturityDate { get; set; }
    public DateTime? LegalMaturityDate { get; set; }
    public string? CouponFormula { get; set; }

    /// <summary>
    ///     True when a Formula coupon is the class's own stated coupon (e.g. an exchangeable floater's
    ///     printed first-period rate wrapped around its formula: <c>IF(VAR('X') &gt; 0, 5.3, ...)</c>), so
    ///     an exchange class splits its components' interest by it. Absent or false, a Formula coupon is
    ///     read as derived (a WAC of the components) and an exchange class is passed its components'
    ///     interest whole, as before. Read only on a Formula coupon.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? StatedCoupon { get; set; }

    /// <summary>
    ///     A Guaranteed Maturity Class's guaranteed maturity date (Freddie Mac's "GMC Mandatory
    ///     Redemption", Fannie Mae's "Guaranteed Maturity Date"). The class is an exchange class
    ///     (<c>payFrom: "Exchange"</c>) paid what its underlying class is paid ("principal payments
    ///     allocated to GX ... will be distributed to GB, while outstanding"); on the Payment Date in
    ///     this date's month, after that Payment Date's principal, the guarantor pays the class's
    ///     remaining balance and it retires. The underlying class goes on paying, and a notional or
    ///     exchange class that follows the redeemed class ends with it.
    ///
    ///     The redemption is reported as unscheduled principal, as a call's payoff is, and the class
    ///     earns that Payment Date's interest on its balance before it. Optional: absent, nothing
    ///     changes. Stated on a class the waterfall pays (not an exchange class) it is refused: the
    ///     guarantor's payment does not come out of the trust's cash.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? GuaranteedMaturityDate { get; set; }

    /// <summary>
    ///     A note paid outside the overcollateralization: Exeter's Class N, whose "Note Balance
    ///     (excluding Class N)" is what the Overcollateralization Amount is measured against, and
    ///     which is paid its interest and then its principal only after the Principal Payment Amount,
    ///     from what is left. Such a class is not counted in the note balance the OC target, the OC
    ///     release, the certificate's balance or a write-down to the pool reads, and it is not named
    ///     in the INTEREST or PRINCIPAL steps: the EXCESS_TURBO step pays it, after the turbo or out
    ///     of the OC release, ahead of the release to the certificate, from the interest left and the
    ///     released principal. It needs an EXCESS_TURBO step with an OC target. Optional: absent,
    ///     nothing changes.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? OutsideOvercollateralization { get; set; }

    public int SubordinationOrder { get; set; } // 0 = most senior
    public string GroupNum { get; set; } = "0";
    public int InterestPriority { get; set; } = 0;
    public ReserveAccountConfigDto? ReserveConfig { get; set; }
}

/// <summary>
/// Reserve account configuration DTO for JSON deserialization.
/// </summary>
public class ReserveAccountConfigDto
{
    /// <summary>Target reserve as percentage of base balance (e.g., 0.01 = 1.00%)</summary>
    public double? TargetPct { get; set; }

    /// <summary>Base for target calculation: "CutoffPoolBalance" or "CurrentPoolBalance"</summary>
    public string? TargetBase { get; set; }

    /// <summary>Pool balance as of cutoff date</summary>
    public double? CutoffPoolBalance { get; set; }

    /// <summary>If true, reserve balance cannot exceed aggregate note principal</summary>
    public bool? CapAtNoteBalance { get; set; }

    /// <summary>
    ///     Optional: the least the target is, in dollars, before the cap at the notes ("the greater
    ///     of 1.50% of the pool balance ... and 0.50% of the initial pool balance"). Zero or more.
    /// </summary>
    public double? FloorAmt { get; set; }

    /// <summary>
    ///     Optional: a second share in force on a Payment Date when the balance the
    ///     overcollateralization is measured on (the Adjusted Pool Balance on a YSOC deal, else the
    ///     pool) is at or below a share of <see cref="CutoffPoolBalance" /> ("if the Adjusted Pool
    ///     Balance ... is (i) greater than 50% of the Adjusted Pool Balance with respect to the
    ///     Closing Date, 1.00% of [it], or (ii) less than or equal to 50% ..., 0.50%").
    /// </summary>
    public ReserveStepDownDto? StepDown { get; set; }

    /// <summary>
    ///     The domain config, or null when this one states no target. One mapping because
    ///     `BuildDeal` exists twice, in `WaterfallController` and the CLI's `WaterfallRunner`,
    ///     and this field once reached only the CLI: the HTTP path ran every reserve on the
    ///     no-config default while the request looked obeyed.
    ///
    ///     A percentage with no balance to take it of, or no percentage, is not a target of
    ///     zero: read as one, it would release the whole reserve in the first period. The
    ///     engine's default, the funded balance, is what such a request has always run on.
    /// </summary>
    public ReserveAccountConfig? ToConfig(double? balanceAtIssuance)
    {
        if (TargetPct is not { } targetPct)
            return null;

        // "PoolBalance" is accepted as another name for the current pool balance.
        var targetBase = TargetBase is "PoolBalance" ? "CurrentPoolBalance" : TargetBase ?? "CutoffPoolBalance";
        var cutoff = CutoffPoolBalance is > 0 ? CutoffPoolBalance.Value : balanceAtIssuance ?? 0;
        if (targetBase == "CutoffPoolBalance" && cutoff <= 0)
            return null;

        if (FloorAmt is { } floor && (double.IsNaN(floor) || floor < 0))
            throw new InvalidOperationException(
                $"reserveConfig.floorAmt is {floor}. It is the least the reserve's target is, in dollars: zero or more.");

        ReserveStepDown? stepDown = null;
        if (StepDown != null)
        {
            if (cutoff <= 0)
                throw new InvalidOperationException(
                    "reserveConfig.stepDown needs a cutoffPoolBalance: its test is a share of it.");
            if (StepDown.PoolPctAtOrBelow is not { } at || double.IsNaN(at) || at <= 0 || at > 1)
                throw new InvalidOperationException(
                    $"reserveConfig.stepDown.poolPctAtOrBelow is {StepDown.PoolPctAtOrBelow}. It is the share of " +
                    "the cutoff balance (0.5 = 50%) at or below which the second share is in force: above 0, at most 1.");
            if (StepDown.TargetPct is not { } pct || double.IsNaN(pct) || pct < 0 || pct > 1)
                throw new InvalidOperationException(
                    $"reserveConfig.stepDown.targetPct is {StepDown.TargetPct}. A share is a fraction from 0 to 1 " +
                    "(0.005 = 0.50%).");
            stepDown = new ReserveStepDown { PoolPctAtOrBelow = at, TargetPct = pct };
        }

        return new ReserveAccountConfig
        {
            TargetPct = targetPct,
            TargetBase = targetBase,
            CutoffPoolBalance = cutoff,
            CapAtNoteBalance = CapAtNoteBalance ?? true,
            FloorAmt = FloorAmt,
            StepDown = stepDown
        };
    }
}

/// <summary>The reserve's second share and the pool level that brings it in.</summary>
public class ReserveStepDownDto
{
    /// <summary>The share of the cutoff balance (0.5 = 50%) at or below which <see cref="TargetPct" /> applies.</summary>
    public double? PoolPctAtOrBelow { get; set; }

    /// <summary>The target share in force then (0.005 = 0.50%).</summary>
    public double? TargetPct { get; set; }
}

public class DealStructureDto
{
    public string ClassGroupName { get; set; } = "";
    public int SubordinationOrder { get; set; }
    public string PayFrom { get; set; } = "Sequential"; // Sequential, ProRata, Rule, Accrual, Notional
    public string GroupNum { get; set; } = "0";
    public string? ExchangableTranche { get; set; }
    public string? ClassTags { get; set; }

    /// <summary>The share of each reference a notional follows (<see cref="TrancheDto.NotionalWeights" />).</summary>
    public Dictionary<string, double>? NotionalWeights { get; set; }

    /// <summary>When a notional ends (<see cref="TrancheDto.NotionalEndDate" />).</summary>
    public DateTime? NotionalEndDate { get; set; }

    /// <summary>The band a notional follows (<see cref="TrancheDto.NotionalSlice" />).</summary>
    public NotionalSliceDto? NotionalSlice { get; set; }

    /// <summary>
    ///     An interest-only EXCHANGE class's notional, when the document states it apart from its
    ///     components: the classes it follows, comma-separated (the tranche's
    ///     <see cref="TrancheDto.NotionalReference" />). Its interest is still its components'.
    /// </summary>
    public string? NotionalReference { get; set; }
}

/// <summary>A dollar band of a balance (<see cref="TrancheDto.NotionalSlice" />).</summary>
public class NotionalSliceDto
{
    public double From { get; set; }
    public double To { get; set; }

    public NotionalSlice ToSlice() => new(From, To);
}

public class TriggerDto
{
    public string TriggerName { get; set; } = "";
    public string? Description { get; set; }

    public string TriggerType { get; set; } =
        "FORMULA_CONDITION"; // FORMULA_CONDITION, FORMULA_VALUE, FORMULA_VOID, FORMULA_CONDITION_STICKY, DATE_TERMINATION, COLLATERAL_VALUE, CREDIT_ENHANCEMENT, DELINQ_TRIGGER_SUB_6

    public string? TriggerFormula { get; set; }
    public string? TriggerParam { get; set; }
    public string? TriggerParam2 { get; set; }
    public bool IsMandatory { get; set; } = false;
    public string? PossibleValues { get; set; }
    public string GroupNum { get; set; } = "1";

    /// <summary>
    ///     A termination trigger only (DATE_TERMINATION, COLLATERAL_VALUE): whether the Redemption
    ///     Price also pays interest for the month of redemption — <c>None</c> (default, null) or
    ///     <c>ToPaymentDate</c>. See <c>GraamFlows.Triggers.RedemptionInterest</c>.
    /// </summary>
    public string? RedemptionInterest { get; set; }

    /// <summary>
    ///     A clean-up call only (COLLATERAL_VALUE): what its threshold measures — <c>Collateral</c>
    ///     (default, null), the pool against the pool at issuance, or <c>Notes</c>, the notes after the
    ///     Payment Date's principal against the notes at issuance ("the aggregate principal amount of
    ///     the notes is 10% or less of the initial principal amount of the notes"). See
    ///     <c>GraamFlows.Triggers.CallBasis</c>.
    /// </summary>
    public string? CallBasis { get; set; }
}

public class PayRuleDto
{
    public string RuleName { get; set; } = "";
    public string ClassGroupName { get; set; } = "";
    public string Formula { get; set; } = "";
    public int Priority { get; set; }
    public int GroupNum { get; set; } = 0;
}

public class TriggerForecastDto
{
    public string TriggerName { get; set; } = "";
    public int GroupNum { get; set; } = 0;
    public bool AlwaysTrigger { get; set; }
}

// ============== Structured Waterfall Models ==============
// These provide an LLM-friendly alternative to DSL-based PayRules

/// <summary>
///     Structured waterfall definition that transforms to PayRules DSL
/// </summary>
public class WaterfallStructureDto
{
    public WaterfallPrincipalDto? ScheduledPrincipal { get; set; }
    public object? UnscheduledPrincipal { get; set; } // Can be WaterfallPrincipalDto or "same"
    public object? RecoveryPrincipal { get; set; } // Can be WaterfallPrincipalDto or "same"
    public PayableStructureDto? ReservePrincipal { get; set; }
}

/// <summary>
///     Principal waterfall with optional trigger-dependent structures
/// </summary>
public class WaterfallPrincipalDto
{
    public PayableStructureDto? Default { get; set; }
    public TriggerConditionDto? OnTriggerFail { get; set; }
}

/// <summary>
///     Trigger condition for alternative waterfall structure
/// </summary>
public class TriggerConditionDto
{
    public List<string> Triggers { get; set; } = new();
    public string Condition { get; set; } = "ANY"; // ANY or ALL
    public PayableStructureDto? Structure { get; set; }
}

/// <summary>
///     Payment structure node (mirrors IPayable XML format).
///     Supported types: SEQ, PRORATA, SINGLE, SHIFTI, ACCRETE, CSCAP, TARGET, FIXED, FORCE_PAYDOWN, PAC
/// </summary>
public class PayableStructureDto
{
    public string Type { get; set; } = "";
    public List<PayableStructureDto>? Children { get; set; }
    public List<string>? Tranches { get; set; } // Shorthand for PRORATA with SINGLE children
    public string? Tranche { get; set; } // For SINGLE type
    public double? ShiftPercent { get; set; } // For SHIFTI (0-1)
    public string? ShiftVariable { get; set; } // Variable name for dynamic shift %
    public PayableStructureDto? Seniors { get; set; } // For SHIFTI
    public PayableStructureDto? Subordinates { get; set; } // For SHIFTI

    // CSCAP (Credit Support Cap / Enhancement Cap) fields
    public string? CapVariable { get; set; } // Variable name for cap percentage
    public double? CapPercent { get; set; } // Constant cap percentage
    public PayableStructureDto? Primary { get; set; } // Primary payable (seniors)
    public PayableStructureDto? Cap { get; set; } // Cap payable (subordinates that receive excess)

    // TARGET (pay the primary leg down to a target balance) — uses Primary + Cap above
    public string? TargetVariable { get; set; } // Variable holding the primary leg's target balance ($)

    // FIXED (Fixed Amount) fields
    public string? FixedVariable { get; set; } // Variable name for fixed dollar amount
    public double? FixedAmount { get; set; } // Constant fixed dollar amount
    // Primary = tranche receiving fixed amount, Overflow = remainder destination
    public PayableStructureDto? Overflow { get; set; }

    // FORCE_PAYDOWN fields
    public PayableStructureDto? Forced { get; set; } // Tranche forced to pay down
    public PayableStructureDto? Support { get; set; } // Receives remainder (FORCE_PAYDOWN, PAC)

    // PAC (planned amortization) fields. The Senior class is paid down to the balance the
    // ScheduleVariable states for the period, the rest goes to Support, and once Support is
    // retired the remainder returns to Senior without regard to its schedule — a CMBS A-AB /
    // A-SB class, or a classic PAC/companion pair.
    public string? ScheduleVariable { get; set; } // Scheduled variable holding the planned balance
    public PayableStructureDto? Senior { get; set; } // The scheduled class

    /// <summary>
    ///     For SPLIT: each child's share of the amount, in percent, in the order of
    ///     <see cref="Children" /> (totalling 100). Principal split by fixed shares, not by balance.
    /// </summary>
    public List<double>? Shares { get; set; }

    /// <summary>
    ///     A SUBGROUP_SPLIT's shares: per child, its share in percent of each subgroup's principal
    ///     (<c>{"12A": 75.0, "12B": 75.0}</c>).
    /// </summary>
    public List<Dictionary<string, double>>? SubgroupShares { get; set; }

    /// <summary>
    ///     A SEGMENT's name ("Segment 1"): a part of some classes' principal that the order pays by name, down
    ///     from <see cref="SegmentBalance" />, and passes on by the one structure in <see cref="Children" />.
    /// </summary>
    public string? Segment { get; set; }

    /// <summary>The segment's principal balance on the projection date, in dollars.</summary>
    public double? SegmentBalance { get; set; }
}

// ============== Unified Waterfall Models ==============
// Steps-based waterfall that eliminates classGroups dependency

/// <summary>
///     Unified waterfall with ordered steps.
///     Step order defines execution order - fully configurable.
/// </summary>
public class UnifiedWaterfallDto
{
    public List<WaterfallStepDto> Steps { get; set; } = new();

    /// <summary>
    ///     The deal's other collateral groups, each with its own steps: a deal whose classes are
    ///     paid only from their own group's collateral (an agency REMIC's Security Groups: "payments
    ///     on each Group will be based solely on payments on the Trust Asset Group with the same
    ///     numerical designation"). <see cref="Steps" /> are group "1"'s. A class is in the group
    ///     whose steps name it, and is paid only from that group's collateral rows (their
    ///     <c>groupNum</c>); a class named by two groups' steps is refused. Each group states the
    ///     steps a waterfall requires (INTEREST, PRINCIPAL scheduled, WRITEDOWN), and may state
    ///     ACCRUAL and PREPAYMENT_PENALTY; any other step type is refused in a group. The
    ///     collateral must carry exactly the groups stated. Absent, every class is group "1"'s, as
    ///     before.
    /// </summary>
    public List<GroupWaterfallDto>? Groups { get; set; }

    /// <summary>
    ///     Group "1"'s underlying certificates, when its Trust Assets are classes of other deals (see
    ///     <see cref="GroupWaterfallDto.Underlying" />). Absent, group 1 is paid from its own collateral rows.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UnderlyingDealDto>? Underlying { get; set; }

    /// <summary>
    /// Explicit execution order for ComposableStructure.
    /// If not provided, the engine runs its default order; it does not read one from Steps,
    /// except that RESERVE_DEPOSIT is in it only when Steps declares one.
    /// A name the engine has no step for is refused.
    /// Example: ["EXPENSE", "INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED",
    ///           "PRINCIPAL_RECOVERY", "WRITEDOWN", "RESERVE_DEPOSIT", "EXCESS"]
    /// </summary>
    public List<string>? ExecutionOrder { get; set; }

    /// <summary>
    /// Controls interleaving of INTEREST and PRINCIPAL steps by seniority level.
    /// "standard" (default): all interest then all principal.
    /// "interestFirst": per seniority level, pay interest then principal.
    /// "principalFirst": per seniority level, pay principal then interest.
    /// </summary>
    public string? WaterfallOrder { get; set; }

    /// <summary>
    /// Variables computed dynamically each period before waterfall execution.
    /// Each computed variable has conditional rules (first match wins).
    /// Used for STACR-style deals where variables like SenRedu depend on trigger state.
    /// </summary>
    public List<ComputedVariableDto>? ComputedVariables { get; set; }

    /// <summary>
    ///     CLO per-level OC/IC coverage tests, ordered senior→junior. Each failing
    ///     level diverts available interest to sequential (senior-first) principal
    ///     paydown of the note stack before any junior level's interest is paid.
    ///     Distinct from the single-level RMBS-style OC turbo (EXCESS_TURBO/ocTarget).
    /// </summary>
    public List<CoverageLevelDto>? CoverageCascade { get; set; }

    /// <summary>
    ///     A fee on the residual class's distributions above a hurdle IRR (a CLO's incentive
    ///     management fee). Absent, the residual keeps everything.
    /// </summary>
    public IncentiveFeeDto? IncentiveFee { get; set; }

    /// <summary>
    ///     A reinvestment-period interest diversion test: while a class set's OC ratio is below the
    ///     trigger, up to a share of the remaining interest buys collateral instead of reaching the
    ///     residual. Requires <c>reinvestment</c>.
    /// </summary>
    public InterestDiversionDto? InterestDiversion { get; set; }

    /// <summary>
    ///     Expenses the Priority of Payments pays AFTER the notes' interest and coverage tests (and
    ///     the interest diversion test) — a CLO's Subordinated Collateral Management Fee — instead of
    ///     at the head of the waterfall with the others. Paid from the interest left; what is not
    ///     paid is carried and paid, ahead of the period's own, on later Payment Dates. Each name
    ///     must be one of the deal's expenses.
    /// </summary>
    public List<string>? ExpensesAfterInterest { get; set; }

    /// <summary>
    ///     Expenses whose amount the interest waterfall leaves unpaid is paid from principal proceeds,
    ///     ahead of the notes' principal — a CLO's Principal Priority of Payments clause (A) (taxes,
    ///     Administrative Expenses up to the cap, the Senior Collateral Management Fee). In the order
    ///     named; each must be one of the deal's expenses paid at the head of the waterfall.
    /// </summary>
    public List<string>? ExpensesFromPrincipal { get; set; }

    /// <summary>
    ///     After each period's payments, write the notes down by any amount their aggregate balance
    ///     stands above the pool's, in the WRITEDOWN step's order — an RMBS indenture's Applied
    ///     Realized Loss Amount ("if the aggregate Note Amount exceeds the aggregate Stated
    ///     Principal Balance of the Mortgage Loans, the excess is allocated to the Class B-3 ...").
    ///     It is what makes a fee paid from principal a loss to the last class: without it the class
    ///     is paid less principal than its balance and is never retired. Off unless stated.
    /// </summary>
    public bool? WriteNotesDownToPool { get; set; }

    /// <summary>
    ///     A loss is realized when the defaulted loan is liquidated (the period its lagged recovery
    ///     arrives), not when it defaults: a mortgage trust's Realized Loss ("the excess of the
    ///     Stated Principal Balance of a Liquidated Loan over the Liquidation Proceeds"). Read off
    ///     the collateral's <c>liquidatedPrincipal</c>. Until then the loan is awaiting liquidation
    ///     and still counts in the pool the notes are measured against. Off unless stated: a
    ///     period's loss is then what defaulted in it less what was recovered in it, the
    ///     charge-off convention of a consumer trust, whose later recoveries are collections. With
    ///     no recovery lag the two are the same.
    /// </summary>
    public bool? LossesRealizedOnLiquidation { get; set; }

    /// <summary>
    ///     Classes whose interest the interest waterfall leaves unpaid is paid from principal proceeds
    ///     after <see cref="ExpensesFromPrincipal" />, ahead of the notes' principal — a CLO's
    ///     Principal Priority of Payments paying the senior notes' unpaid interest (and a junior
    ///     class's once it is the Controlling Class). Senior first.
    /// </summary>
    public List<string>? InterestFromPrincipal { get; set; }

    /// <summary>
    ///     After-interest expenses whose carried unpaid amount is paid from principal proceeds after
    ///     the named notes and before the residual (a CLO's Principal Priority of Payments clause
    ///     paying an unpaid Subordinated Collateral Management Fee after the Reinvestment Period).
    /// </summary>
    public PrincipalAfterNotesDto? PrincipalAfterNotes { get; set; }

    /// <summary>
    ///     Deferrable classes: interest left unpaid while one of a class's Priority Classes is
    ///     outstanding is added to its principal balance rather than carried as a shortfall (a CLO
    ///     indenture's Secured Note Deferred Interest).
    /// </summary>
    public List<DeferrableNoteDto>? DeferrableNotes { get; set; }
}

public class DeferrableNoteDto
{
    public string Class { get; set; } = "";

    /// <summary>Every class ranking senior to it.</summary>
    public List<string> PriorityClasses { get; set; } = new();
}

public class PrincipalAfterNotesDto
{
    public List<string> Expenses { get; set; } = new();
    public List<string> Notes { get; set; } = new();

    /// <summary>First Payment Date it applies on; null: every Payment Date.</summary>
    public DateTime? FromDate { get; set; }
}

public class InterestDiversionDto
{
    /// <summary>The note classes whose balance is the ratio's denominator, e.g. ["A","B","C","D","E"].</summary>
    public List<string> Tranches { get; set; } = new();

    /// <summary>Trigger, percent.</summary>
    public double TriggerPct { get; set; }

    /// <summary>Most that can be diverted, percent of the interest remaining at the test. Default 100.</summary>
    public double? MaxPctOfInterest { get; set; }

    /// <summary>Last Payment Date the test applies on. Default: the reinvestment period's end.</summary>
    public DateTime? EndDate { get; set; }

    /// <summary>
    ///     Price the cure is sized at, percent of par (cure = par shortfall × price). Default 100: the
    ///     cure is a deposit of Principal Proceeds, which the ratio counts at face.
    /// </summary>
    public double? PurchasePricePct { get; set; }
}

/// <summary>
///     The residual class keeps its distributions until it has earned <see cref="HurdleIrrPct" />
///     (XIRR: actual/365, annual) on <see cref="Investment" /> from <see cref="InvestmentDate" />;
///     <see cref="SharePct" /> of what it receives beyond that is booked to <see cref="FeeExpense" />.
/// </summary>
public class IncentiveFeeDto
{
    /// <summary>The residual (equity) class, e.g. "Subordinated".</summary>
    public string ResidualTranche { get; set; } = "";

    /// <summary>The expense the fee is booked to; it must be declared in the deal's expenses.</summary>
    public string FeeExpense { get; set; } = "";

    /// <summary>Hurdle IRR, percent per annum.</summary>
    public double HurdleIrrPct { get; set; }

    /// <summary>Share above the hurdle, percent.</summary>
    public double SharePct { get; set; }

    /// <summary>The residual's deemed purchase amount.</summary>
    public double Investment { get; set; }

    /// <summary>The purchase date — the IRR's time zero.</summary>
    public DateTime InvestmentDate { get; set; }

    /// <summary>Distributions before the projection (a seasoned deal). Optional.</summary>
    public List<IncentiveFeeDistributionDto>? PriorDistributions { get; set; }
}

public class IncentiveFeeDistributionDto
{
    public DateTime Date { get; set; }
    public double Amount { get; set; }
}

/// <summary>
///     One level of the CLO coverage cascade. The OC numerator is the deal's "ACPA"
///     scheduled/deal variable when present (harmony computes/discloses any CCC
///     haircut), else the current collateral balance.
/// </summary>
public class CoverageLevelDto
{
    /// <summary>Level name, e.g. "A/B", "C", "D", "E".</summary>
    public string Level { get; set; } = "";

    /// <summary>Note classes AT OR ABOVE this level (the OC denominator set), senior-first.</summary>
    public List<string> Tranches { get; set; } = new();

    /// <summary>OC trigger in percent (121.58 means 121.58%); null = no OC test at this level.</summary>
    public double? OcTriggerPct { get; set; }

    /// <summary>IC trigger in percent; null = no IC test at this level.</summary>
    public double? IcTriggerPct { get; set; }
}

/// <summary>
/// A variable computed dynamically each period using conditional rules.
/// </summary>
public class ComputedVariableDto
{
    public string Name { get; set; } = "";
    public List<ComputedVariableRuleDto> Rules { get; set; } = new();
}

/// <summary>
/// A conditional rule for computing a variable value.
/// If "when" is null/absent, this is the unconditional fallback (must be last).
/// </summary>
public class ComputedVariableRuleDto
{
    public RuleConditionDto? When { get; set; }
    public string Formula { get; set; } = "";
}

/// <summary>One collateral group's steps (<see cref="UnifiedWaterfallDto.Groups" />).</summary>
public class GroupWaterfallDto
{
    /// <summary>The group's number, as its collateral rows carry it ("2", "3", ...).</summary>
    public string GroupNum { get; set; } = "";

    public List<WaterfallStepDto> Steps { get; set; } = new();

    /// <summary>
    ///     The group's own computed variables, built into its rules as
    ///     <see cref="UnifiedWaterfallDto.ComputedVariables" /> are built into group 1's
    ///     (graam-flows#229): a deal of two mortgage pools computes a Senior Percentage and a Senior
    ///     Prepayment Percentage for each pool, from that pool's collateral, under the same name.
    ///     A variable is its group's, so two groups may each state one of a name. A rule's
    ///     <c>when</c> reads this group's triggers (a trigger's <see cref="TriggerDto.GroupNum" />).
    /// </summary>
    public List<ComputedVariableDto>? ComputedVariables { get; set; }

    /// <summary>
    ///     The group's steps may name classes another group's steps name (a CMBS asset group, whose
    ///     loan's principal pays its own classes first and then the pooled cascade). A class two
    ///     groups name is SHARED: it is in every group, and each group naming it pays it from its
    ///     own collateral. Every group past the first that names a shared class states this. Off,
    ///     a group's classes are paid solely from its own collateral, and a class two groups name is
    ///     refused.
    /// </summary>
    public bool SharesClasses { get; set; }

    /// <summary>
    ///     "own" (the default): the group's collateral interest is paid by its own INTEREST step.
    ///     "pooled": it is paid with group 1's: each period the group's interest (and net interest)
    ///     is posted in group 1's collateral row, so group 1's INTEREST step pays it (a CMBS asset
    ///     group's loan, whose interest is the pool's). Its own INTEREST step then pays only classes
    ///     group 1's INTEREST step also pays. A period with no group-1 row keeps the group's interest.
    /// </summary>
    public string? Interest { get; set; }

    /// <summary>
    ///     The group's Trust Assets are classes of other deals (an agency re-REMIC's Underlying
    ///     Certificates): each child deal is run whole, by this same waterfall, on its own loans' rows in
    ///     the request's collateral, and the group is paid from the held fraction of each held class's
    ///     cashflows, which become the group's collateral rows. A group may have loans of its own as well
    ///     (pools and Underlying Certificates in one Trust Asset Group): each month its own row and the held
    ///     classes' cash are summed. Absent, the group is paid from its own rows, as before.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UnderlyingDealDto>? Underlying { get; set; }
}

/// <summary>
///     A deal whose classes a collateral group holds (<see cref="GroupWaterfallDto.Underlying" />). The
///     child is a whole deal: its own tranches, unified waterfall (whose groups may hold underlying deals
///     in turn, to <see cref="Transformers.UnderlyingWaterfall.MaxDepth" /> trusts down) and exchange
///     shares. Its loans are rows of the request's collateral, projected in the same collateral call
///     and on the same assumptions as the parent's, tagged with a group number of their own. The child is
///     stated here inline (<see cref="Deal" />), or once in <see cref="WaterfallRequest.UnderlyingDeals" />
///     and held here by name (<see cref="DealName" /> and <see cref="Holdings" /> alone).
/// </summary>
public class UnderlyingDealDto
{
    /// <summary>The child deal, whole. Its name identifies it in the tree (a deal that holds itself through any path is refused).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DealDto? Deal { get; set; }

    /// <summary>
    ///     The child held by name: a deal stated once in <see cref="WaterfallRequest.UnderlyingDeals" />, with
    ///     its collateral group(s) and current balances there. A holding by name states only this and
    ///     <see cref="Holdings" />.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DealName { get; set; }

    /// <summary>
    ///     For a child of one group: the group number its loans' rows carry in the request's collateral
    ///     (e.g. "2:CHILD"). Never one of the parent's own groups.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CollateralGroup { get; set; }

    /// <summary>
    ///     For a child of several groups: each of the child's group numbers ("1", "2", ...) -> the group
    ///     number its rows carry in the request's collateral. Every group of the child's with loans of its
    ///     own is stated: each group that holds no underlying deal, and each that holds one and has loans too.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? CollateralGroups { get; set; }

    /// <summary>
    ///     Each child class's balance at the projection date, in dollars (the trustee's current class
    ///     factor x its original balance). A class not named keeps its tranche's own factor.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, double>? CurrentBalances { get; set; }

    /// <summary>The child classes the group holds, each with the fraction of it held.</summary>
    public List<HoldingDto> Holdings { get; set; } = new();

    /// <summary>
    ///     The subgroup of the holding group these certificates are, in a group of pools and Underlying Certificates
    ///     (Subgroup 6A pools, Subgroup 6B Underlying Certificates). The rows minted from the held classes carry it
    ///     (<see cref="PeriodCashflowDto.Subgroup" />), so a notional on SUBGROUP_6B or a SUBGROUP_SPLIT naming it reads
    ///     them. The group's own rows then each state their subgroup. Stated on the holding, never on an
    ///     <see cref="WaterfallRequest.UnderlyingDeals" /> entry.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subgroup { get; set; }
}

/// <summary>A class of a child deal a group holds, and the fraction of it.</summary>
public class HoldingDto
{
    /// <summary>The child's class (a tranche or an exchange class) the group holds.</summary>
    public string Class { get; set; } = "";

    /// <summary>
    ///     The fraction of the class's balance held: above 0, at most 1 (0.634697375525 for
    ///     63.4697375525%). An interest-only class is held for that fraction of its interest, on that
    ///     fraction of its notional.
    /// </summary>
    public double Fraction { get; set; }
}

/// <summary>
///     One holding in the deal's tree: a holder's group, the child it holds classes of, and the collateral
///     rows the group was paid from (<see cref="WaterfallResponse.UnderlyingCashflows" />). What the child's
///     classes paid is in <see cref="WaterfallResponse.UnderlyingDeals" />, under its name.
/// </summary>
public class UnderlyingCashflowsDto
{
    /// <summary>The deal whose group holds the child's classes: the request's deal, or a deal below it.</summary>
    public string Holder { get; set; } = "";

    /// <summary>The holder's group that holds the child's classes.</summary>
    public string GroupNum { get; set; } = "";

    /// <summary>The subgroup of the holder's group the held classes are, when the holding states one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subgroup { get; set; }

    public string DealName { get; set; } = "";

    /// <summary>The child's group number -> the group its rows carried in the request's collateral.</summary>
    public Dictionary<string, string> CollateralGroups { get; set; } = new();

    public List<HoldingDto> Holdings { get; set; } = new();

    /// <summary>
    ///     The holder group's collateral rows, minted from the held fraction of the held classes (summed
    ///     over every child the group holds). The same list is on each of the group's entries.
    /// </summary>
    public List<PeriodCashflowDto> GroupCollateral { get; set; } = new();
}

/// <summary>What an underlying deal's classes paid: its one run, however many groups hold it (<see cref="WaterfallResponse.UnderlyingDeals" />).</summary>
public class UnderlyingDealCashflowsDto
{
    /// <summary>Every class of the deal, as its own waterfall paid it.</summary>
    public Dictionary<string, List<TrancheCashflowDto>> TrancheCashflows { get; set; } = new();

    public WaterfallSummaryDto Summary { get; set; } = new();
}

/// <summary>One entry of an ACCRETING_PASS_THROUGH's <see cref="WaterfallStepDto.PayOrder" />.</summary>
public class AccretingPayDto
{
    /// <summary>INTEREST (its classes' Interest Accrual Amounts, pro rata on them) or PRINCIPAL (their balances, pro rata, until retired).</summary>
    public string Pays { get; set; } = "";

    /// <summary>The principal-bearing classes it pays.</summary>
    public List<string> Classes { get; set; } = new();
}

/// <summary>
///     A single step in the waterfall execution order.
///     Step types: INTEREST, PRINCIPAL, WRITEDOWN, EXCESS
/// </summary>
public class WaterfallStepDto
{
    /// <summary>
    ///     Step type: INTEREST, PRINCIPAL, WRITEDOWN, EXCESS, ... or ACCRETING_PASS_THROUGH, a group paid as
    ///     an accreting pass-through (graam-flows#208; <see cref="PrincipalClasses" />, <see cref="IoClass" />).
    /// </summary>
    public string Type { get; set; } = "";

    /// <summary>ACCRETING_PASS_THROUGH: the principal-bearing classes it pays.</summary>
    public List<string>? PrincipalClasses { get; set; }

    /// <summary>
    ///     ACCRETING_PASS_THROUGH: how its principal is shared among them. PRO_RATA (the default), or PAY_ORDER
    ///     with a <see cref="PayOrder" /> (stated beside it so an engine that predates PayOrder refuses the step).
    /// </summary>
    public string? PrincipalOrder { get; set; }

    /// <summary>
    ///     ACCRETING_PASS_THROUGH with no IO: the order its document pays its principal-bearing classes'
    ///     interest and principal, when it is not one pro rata payment of each (a Ginnie Mae HECM REMIC's
    ///     "Other Principal Bearing Classes": "1. Concurrently, to BA and BC, pro rata … 2. To BA, in reduction
    ///     of its Class Principal Balance, until retired 3. To BC, …"). Each class is named once in an INTEREST
    ///     entry and once in a later PRINCIPAL entry; principalOrder is PAY_ORDER.
    /// </summary>
    public List<AccretingPayDto>? PayOrder { get; set; }

    /// <summary>
    ///     ACCRETING_PASS_THROUGH: principal-bearing classes paid only after the principalClasses and the IO's
    ///     Deferred Interest Amount, in this order, each its interest and then its principal (a Ginnie Mae HECM
    ///     REMIC's "3. To JS, until the Class JS Deferred Interest Amount is reduced to zero 4. To JZ, up to the
    ///     Class JZ Interest Accrual Amount … 5. To JZ, in reduction of its Class Principal Balance, until
    ///     retired"). The IO's notional is then the principalClasses' balance plus its Deferred Interest Amount.
    /// </summary>
    public List<string>? SubordinateClasses { get; set; }

    /// <summary>
    ///     ACCRETING_PASS_THROUGH with subordinateClasses: AFTER (the default), each is paid its interest just before
    ///     its principal; WITH_SENIOR, their interest is paid first, pro rata with the principalClasses' and the IO's.
    /// </summary>
    public string? SubordinateInterest { get; set; }

    /// <summary>
    ///     ACCRETING_PASS_THROUGH: the interest-only class, its notional the group's collateral balance (less the
    ///     subordinateClasses).
    /// </summary>
    public string? IoClass { get; set; }

    /// <summary>ACCRETING_PASS_THROUGH: the IO's Deferred Interest Amount at closing; stated whenever an IO is.</summary>
    public double? IoDeferredInterestAtClosing { get; set; }

    /// <summary>
    ///     Payable structure for INTEREST, WRITEDOWN, EXCESS steps
    /// </summary>
    public PayableStructureDto? Structure { get; set; }

    /// <summary>
    ///     For PRINCIPAL steps: scheduled, unscheduled, recovery
    /// </summary>
    public string? Source { get; set; }

    /// <summary>
    ///     Default structure for PRINCIPAL steps (when triggers pass)
    /// </summary>
    public PayableStructureDto? Default { get; set; }

    /// <summary>
    ///     Alternative structure when triggers fail (simple two-branch model)
    /// </summary>
    public TriggerConditionDto? OnTriggerFail { get; set; }

    /// <summary>
    ///     Multi-branch conditional rules (replaces Default/OnTriggerFail for complex deals).
    ///     First matching rule wins. A rule with no "when" is the unconditional fallback (must be last).
    ///     Used for STACR-style deals with multiple trigger/variable combinations.
    /// </summary>
    public List<WaterfallRuleDto>? Rules { get; set; }

    /// <summary>
    ///     Reference to use another source's structure (e.g., "scheduled")
    /// </summary>
    public string? UseStructure { get; set; }

    /// <summary>
    ///     For ACCRUAL: the accrual (Z) class. Its interest is not paid to it in cash: each period
    ///     the amount accrued on it is added to its balance (the Accrual Amount) and paid as principal
    ///     through <see cref="Structure" />, the classes the document directs that amount to, in their
    ///     order (e.g. SEQ VA, ZA: to the accretion-directed class until retired, then to the Z
    ///     itself). The class stays in the INTEREST step, where its coupon accrues; the ACCRUAL step
    ///     turns that coupon into balance, so the class's cash in a period is the principal it is paid
    ///     and no more. Name the step in executionOrder after the PRINCIPAL steps.
    ///     An order that depends on a trigger is stated in <see cref="Rules" /> in place of the structure:
    ///     every rule but the last with its condition (graam-flows#259).
    /// </summary>
    public string? Tranche { get; set; }

    /// <summary>
    ///     OC target for EXCESS_TURBO step.
    ///     Target OC = MAX(TargetPct * PoolBalance, FloorAmt)
    /// </summary>
    public OcTargetDto? OcTarget { get; set; }

    /// <summary>
    ///     For EXCESS_TURBO: a target of zero. The step pays the notes principal out of the interest
    ///     the steps ahead of it left, until the funded classes are down to the pool: excess spread
    ///     covering the period's losses ("to pay principal in an amount up to the Realized Losses").
    ///     It pays as recovery principal through the recovery structure as each period's rules leave
    ///     it, and states no structure of its own (one stated is refused). Zero is the only value:
    ///     an overcollateralization target is stated in <see cref="OcTarget" />, and a step states
    ///     one or the other. Absent, a turbo step with no OC target pays nothing, as before.
    /// </summary>
    public double? Target { get; set; }

    /// <summary>
    ///     For WRITEDOWN: how the step sizes its amount. "periodLoss" (the default) is the period's
    ///     defaulted principal less recoveries. "overPool" is what the funded classes still stand
    ///     above the pool by after every step ahead of it (an indenture's Applied Realized Loss
    ///     Amount), in place of the period-loss amount. "overPool" is refused when a step that can
    ///     still pay the notes runs after WRITEDOWN (only EXPENSE, RESERVE_DEPOSIT, EXCESS,
    ///     EXCESS_RELEASE and CAP_CARRYOVER may follow it) and on a deal with a MODIFICATION_LOSS
    ///     step (it runs ahead of the payments this size depends on).
    /// </summary>
    public string? Size { get; set; }

    /// <summary>
    ///     For SUPPLEMENTAL_REDUCTION: variable name for the cap percentage.
    /// </summary>
    public string? CapVariable { get; set; }

    /// <summary>
    ///     For SUPPLEMENTAL_REDUCTION: sub tranche names (cap overflow recipients, e.g. M1/M1H, M2A/M2AH).
    /// </summary>
    public List<string>? OfferedTranches { get; set; }

    /// <summary>
    ///     For SUPPLEMENTAL_REDUCTION: senior-only tranche names (exclusive to primary, e.g. AH, B1H, B2H, B3H).
    /// </summary>
    public List<string>? SeniorTranches { get; set; }

    /// <summary>
    ///     For MODIFICATION_LOSS: the priorities, in document order.
    /// </summary>
    public List<ModificationLossRungDto>? Rungs { get; set; }

    /// <summary>
    ///     For MODIFICATION_LOSS: the class whose Class Notional Amount is INCREASED by the sum of
    ///     the notional priorities (agency CRT's senior reference tranche). Absent leaves the
    ///     notional bites as pure reductions.
    /// </summary>
    public string? WriteUpTranche { get; set; }

    /// <summary>
    ///     For PREPAYMENT_PENALTY: the classes the collateral's prepayment penalties are paid to,
    ///     each its percent, totalling 100 ("pay 100% of any Prepayment Penalties ... to Class IO"),
    ///     or with one class taking what the others leave (<see cref="PrepaymentPenaltyShareDto.Remaining" />).
    ///     Paid as interest, after INTEREST in the execution order.
    /// </summary>
    public List<PrepaymentPenaltyShareDto>? Shares { get; set; }
}

/// <summary>
///     One class's share of the prepayment penalties (<see cref="WaterfallStepDto.Shares" />): one of
///     <see cref="Pct" />, <see cref="Ratio" /> and <see cref="Remaining" />.
/// </summary>
public class PrepaymentPenaltyShareDto
{
    public string Tranche { get; set; } = "";

    /// <summary>
    ///     A fixed share, in percent: 100 pays the class every penalty. Beside a <see cref="Remaining" />
    ///     class, a class with a principal balance of its own is paid it only while outstanding: on dates
    ///     it opens with a balance, the one it retires on included. Its part then goes to the remainder.
    /// </summary>
    public double? Pct { get; set; }

    /// <summary>A share that follows class balances (graam-flows#248).</summary>
    public PrepaymentPenaltyRatioDto? Ratio { get; set; }

    /// <summary>
    ///     The share is paid on the class's first this many Distribution Dates and is 0 after ("for the
    ///     first 60 Distribution Dates and $0 thereafter"), counted from its firstPayDate. Absent: no limit.
    /// </summary>
    public int? ThroughPeriod { get; set; }

    /// <summary>
    ///     The class takes what the other shares leave ("any remaining Prepayment Penalties to Class IO").
    ///     The other shares then need not total 100, and are paid in the order stated until the penalties
    ///     run out (an engine rule: documents do not say what happens then). Needed by any share with a ratio or a last
    ///     period, unless every share is a ratio at 100% on balances before payments and their numerators are,
    ///     between them, each class of one denominator once: those always total 100%.
    /// </summary>
    public bool Remaining { get; set; }

    /// <summary>
    ///     The subgroup of the group's collateral whose penalties the share is of ("in respect of Subgroup 1A to
    ///     Class AI and in respect of Subgroup 1B to Class BI"). Stated on every share of the step or on none:
    ///     each subgroup's shares pay out all its penalties. Absent: the whole group's.
    /// </summary>
    public string? Subgroup { get; set; }
}

/// <summary>
///     A penalty share of multiplierPct percent x the class's balance (or <see cref="Of" />'s) / the sum of
///     the named classes' balances. A field it does not know is refused: a misspelt one would change the share.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class PrepaymentPenaltyRatioDto
{
    /// <summary>The percent the ratio is multiplied by; it may be over 100.</summary>
    public double? MultiplierPct { get; set; }

    /// <summary>The classes of the denominator, the paid class (or every class of <see cref="Of" />) among them.</summary>
    public List<string>? Classes { get; set; }

    /// <summary>
    ///     The classes of the numerator, when they are not the paid class: an interest-only class paid by the
    ///     balance of the classes it is a strip of. Absent: the paid class.
    /// </summary>
    public List<string>? Of { get; set; }

    /// <summary>
    ///     "before" or "after": whether the balances are taken before or after the date's payments. "principal":
    ///     not balances but the principal the date pays the classes ("the numerator of which is the Group 2
    ///     Principal Distribution Amount allocated to Class AJ"). Documents differ, so it is required.
    /// </summary>
    public string? Balances { get; set; }
}

/// <summary>
///     One priority of a Modification Loss Priority.
/// </summary>
public class ModificationLossRungDto
{
    /// <summary>
    ///     "NOTIONAL" — reduce the Class Notional Amount, capped at the Preliminary Class Notional
    ///     Amount; or "INTEREST" — reduce the Interest Accrual Amount, capped at it.
    /// </summary>
    public string Effect { get; set; } = "";

    /// <summary>
    ///     The class this rung names, for a single-class priority.
    /// </summary>
    public string? Tranche { get; set; }

    /// <summary>
    ///     The classes this rung names pro rata, for a pro-rata priority. Exclusive with
    ///     <see cref="Tranche" />.
    /// </summary>
    public List<string>? Tranches { get; set; }

    /// <summary>
    ///     For an INTEREST priority over a pro-rata pair, the ONE class whose Interest Accrual
    ///     Amount states the cap — the document caps on a member, not on the group. Absent on a
    ///     single-class priority, where the named class IS the capped one.
    /// </summary>
    public string? CapTranche { get; set; }

    /// <summary>
    ///     For a pro-rata INTEREST priority, what its classes share it by. Absent or "NOTIONAL": their
    ///     Class Notional Amounts, capped on <see cref="CapTranche" />. "INTEREST_ACCRUAL": their
    ///     Interest Accrual Amounts, capped at the aggregate of them (STACR 2017-HRP1), so no
    ///     capTranche.
    /// </summary>
    public string? ShareBy { get; set; }
}

/// <summary>
/// A conditional waterfall rule: if "when" matches, use "structure".
/// Rules are evaluated in order - first match wins.
/// </summary>
public class WaterfallRuleDto
{
    /// <summary>
    /// Condition for this rule. If null/absent, this is the unconditional fallback.
    /// </summary>
    public RuleConditionDto? When { get; set; }

    /// <summary>
    /// Payable structure to use when this rule matches.
    /// </summary>
    public PayableStructureDto Structure { get; set; } = new();
}

/// <summary>
/// Condition combining trigger pass/fail checks and variable comparisons.
/// All conditions within a single RuleConditionDto are ANDed together.
/// </summary>
public class RuleConditionDto
{
    /// <summary>All listed triggers must be passing</summary>
    public List<string>? Pass { get; set; }

    /// <summary>All listed triggers must be failing</summary>
    public List<string>? Fail { get; set; }

    /// <summary>All variable conditions must be true</summary>
    public List<VarConditionDto>? Vars { get; set; }
}

/// <summary>
/// A variable comparison condition (e.g., VAR('A1TurboFlag') > 0.999)
/// </summary>
public class VarConditionDto
{
    public string Var { get; set; } = "";
    public string Op { get; set; } = ">"; // >, <, >=, <=, ==, !=
    public double Value { get; set; }
}

// ============== Response Models ==============

/// <summary>
///     Whether the reinvestment loop had the run's collateral assumptions to project bought
///     cohorts with (graam-harmony#5577).
/// </summary>
public class ReinvestmentAssumptionResolutionDto
{
    /// <summary>"supplied" when the request carried assumptions; "zeroed" when it did not.</summary>
    public string Source { get; set; } = "";

    /// <summary>Human-readable, for a run that has to disclose what it rests on.</summary>
    public string Detail { get; set; } = "";
}

public class WaterfallResponse
{
    public Dictionary<string, List<TrancheCashflowDto>> TrancheCashflows { get; set; } = new();
    public List<TriggerResultDto>? TriggerResults { get; set; }
    public DateTime? TerminationDate { get; set; }

    /// <summary>Every class's WAL and totals. Left off only when <see cref="WaterfallOutputDto.Summary" /> says so.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WaterfallSummaryDto? Summary { get; set; } = new();

    /// <summary>Present when the request set <see cref="WaterfallRequest.ReportCashLedger" />.</summary>
    public CashLedgerDto? CashLedger { get; set; }

    /// <summary>
    ///     What the run priced its floating indices on (graam-flows#102). Present on every
    ///     successful response: a consumer that needs to know whether a number rests on a supplied
    ///     index or an assumed one reads <see cref="MarketRateResolutionDto.IndexSource" />.
    /// </summary>
    public MarketRateResolutionDto? MarketRateResolution { get; set; }

    /// <summary>
    ///     What the reinvestment loop projected the collateral it BOUGHT on
    ///     (graam-harmony#5577). Present only on a run that actually reinvests. Same contract
    ///     as <see cref="MarketRateResolution" />: a consumer that needs to know whether a
    ///     number rests on supplied assumptions or on zeros reads it rather than assuming.
    /// </summary>
    public ReinvestmentAssumptionResolutionDto? ReinvestmentAssumptionResolution { get; set; }

    /// <summary>
    ///     The collateral cashflows the waterfall distributed, returned only when the request sets
    ///     <see cref="WaterfallRequest.IncludeCollateralCashflows" />.
    ///
    ///     Without reinvestment this is the posted pool. With reinvestment it is the posted pool
    ///     merged with the collateral the loop bought: principal is reported AFTER purchases, and
    ///     the bought assets' later interest, principal, defaults and recoveries are included.
    ///     There is no separate reinvested-collateral stream. Rows are per (date, group), ordered by
    ///     date.
    ///
    ///     These are the rows HANDED to the waterfall, before the deal's first-period collateral
    ///     policy: under Align they carry their projected dates rather than the re-dated ones,
    ///     under Fold the pre-first-pay rows are shown separately from the distribution they fold
    ///     into, and under Drop rows the waterfall excluded still appear.
    ///
    ///     Bought collateral joins the pool's primary group, and the principal that paid for it is
    ///     drawn from the whole pool, so on a multi-group deal a group's row can show negative
    ///     principal while the deal-level totals reconcile. On merged rows WAM/WALA are the bought
    ///     collateral's, and the cumulative loss / rate fields are recomputed over the merged pool.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PeriodCashflowDto>? CollateralCashflows { get; set; }

    /// <summary>
    ///     Asset reinvestment — collateral bought with principal proceeds — one row per period that
    ///     bought anything. Returned only with <see cref="CollateralCashflows" />; empty when the
    ///     deal does not reinvest. Cash reinvestment (interest earned on idle cash) is a distinct
    ///     mechanism, not modelled, and never reported here.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ReinvestmentPurchaseDto>? AssetReinvestment { get; set; }

    /// <summary>
    ///     The Payment Dates on which the deal's interest diversion test failed, and what each
    ///     diverted to buy collateral. Present (possibly empty) whenever the deal carries the test.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<InterestDiversionResultDto>? InterestDiversions { get; set; }

    /// <summary>
    ///     Every holding in the deal's tree of underlying deals (<see cref="GroupWaterfallDto.Underlying" />),
    ///     top down: which holder's group holds which child's classes, and the rows the group was paid from.
    ///     Present only when the deal states an underlying deal.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UnderlyingCashflowsDto>? UnderlyingCashflows { get; set; }

    /// <summary>
    ///     Each underlying deal in the tree, by name, once: every class as its waterfall paid it. A deal held
    ///     by several groups, at any depth, is run once and reported once, so the response grows with the
    ///     distinct deals, not with the paths to them. Present only when the deal states an underlying deal.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, UnderlyingDealCashflowsDto>? UnderlyingDeals { get; set; }

    /// <summary>
    ///     Every class of the run and how many rows it has, in the order <see cref="TrancheCashflows" /> would
    ///     carry them: present when <see cref="WaterfallOutputDto.TrancheCashflows" /> named the classes whose rows
    ///     come back, so a caller still knows which classes ran, and which paid nothing at all.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int>? TrancheRowCounts { get; set; }

    /// <summary>The answers to <see cref="WaterfallRequest.Pricing" />, in its order. Present only when it was asked.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WaterfallPricingResultDto>? Pricing { get; set; }
}

public class InterestDiversionResultDto
{
    public DateTime Date { get; set; }

    /// <summary>The ratio before the cure, percent.</summary>
    public double RatioPct { get; set; }

    /// <summary>The cash that would have restored the trigger.</summary>
    public double CureCash { get; set; }

    /// <summary>What was diverted to buy collateral: the lesser of the cure and the cap.</summary>
    public double Diverted { get; set; }
}

/// <summary>One period's collateral purchase: cash leaving principal, and the face it bought.</summary>
public class ReinvestmentPurchaseDto
{
    /// <summary>
    ///     Zero-based projection period of the purchase. NOT the collateral rows' 1-based
    ///     <c>period</c> (a row number, repeated per group): join the two on <see cref="CashflowDate" />.
    /// </summary>
    public int ProjectionPeriod { get; set; }

    /// <summary>Date of the collateral period the purchase is drawn from.</summary>
    public DateTime CashflowDate { get; set; }

    /// <summary>Cash spent buying collateral. Equals the four From* amounts summed.</summary>
    public double CashSpent { get; set; }

    public double FromScheduledPrincipal { get; set; }
    public double FromUnscheduledPrincipal { get; set; }
    public double FromRecoveryPrincipal { get; set; }

    /// <summary>Cash diverted from interest by an interest diversion test's cure. Zero otherwise.</summary>
    public double FromAdditionalCash { get; set; }

    /// <summary>Face bought; exceeds <see cref="CashSpent" /> by the discount when bought below par.</summary>
    public double FaceBought { get; set; }

    /// <summary>Eligible principal proceeds available to reinvest this period, after holdback.</summary>
    public double ProceedsAvailable { get; set; }

    /// <summary>Collateral balance at period end before this purchase.</summary>
    public double PoolBalanceBefore { get; set; }

    /// <summary>Balance target in force this period; null when purchases are uncapped.</summary>
    public double? TargetBalance { get; set; }

    /// <summary>The purchase split by reinvestment template, in template order.</summary>
    public List<ReinvestmentTemplatePurchaseDto> ByTemplate { get; set; } = new();

    public static ReinvestmentPurchaseDto From(GraamFlows.Objects.DataObjects.ReinvestmentPurchase p) => new()
    {
        ProjectionPeriod = p.ProjectionPeriod,
        CashflowDate = p.CashflowDate,
        CashSpent = p.CashSpent,
        FromScheduledPrincipal = p.FromScheduledPrincipal,
        FromUnscheduledPrincipal = p.FromUnscheduledPrincipal,
        FromRecoveryPrincipal = p.FromRecoveryPrincipal,
        FromAdditionalCash = p.FromAdditionalCash,
        FaceBought = p.FaceBought,
        ProceedsAvailable = p.ProceedsAvailable,
        PoolBalanceBefore = p.PoolBalanceBefore,
        TargetBalance = p.TargetBalance,
        ByTemplate = p.ByTemplate.Select(t => new ReinvestmentTemplatePurchaseDto
        {
            TemplateIndex = t.TemplateIndex, CashSpent = t.CashSpent, FaceBought = t.FaceBought, Price = t.Price
        }).ToList()
    };
}

/// <summary>One template's share of a period's purchase.</summary>
public class ReinvestmentTemplatePurchaseDto
{
    /// <summary>Zero-based index into the request's reinvestment templates.</summary>
    public int TemplateIndex { get; set; }

    public double CashSpent { get; set; }
    public double FaceBought { get; set; }

    /// <summary>Effective purchase price, percent of par (par for a synthetic template).</summary>
    public double Price { get; set; }
}

public class TrancheCashflowDto
{
    public int Period { get; set; }
    public DateTime CashflowDate { get; set; }
    public double BeginBalance { get; set; }
    public double Balance { get; set; }
    public double ScheduledPrincipal { get; set; }
    public double UnscheduledPrincipal { get; set; }
    public double Interest { get; set; }
    public double Coupon { get; set; }
    public double EffectiveCoupon { get; set; }
    public double Expense { get; set; } // Expense amount for expense tranches
    public double ExpenseShortfall { get; set; }
    public double Writedown { get; set; }
    public double CumWritedown { get; set; }

    /// <summary>
    ///     Modification Loss Amount allocated against this class's Interest Accrual Amount for the
    ///     period — interest it was not paid. Not an interest shortfall: it is never repaid out of
    ///     ordinary interest.
    /// </summary>
    public double ModificationLoss { get; set; }

    /// <summary>
    ///     The part of <see cref="Writedown" /> that came from a Modification Loss Amount rather
    ///     than a credit event. NEGATIVE on the class the notional bites are transferred to.
    /// </summary>
    public double ModificationWritedown { get; set; }

    /// <summary>
    ///     A Deferrable Note's unpaid interest added to its balance this period: the balance ends at
    ///     begin + capitalized − principal − writedown.
    /// </summary>
    public double CapitalizedInterest { get; set; }

    /// <summary>
    ///     Interest for the month of redemption a call paid (a <c>redemptionInterest: ToPaymentDate</c>
    ///     trigger). Already in <c>Interest</c>; 0 on every other row.
    /// </summary>
    public double RedemptionInterest { get; set; }

    /// <summary>
    ///     Prepayment penalties a PREPAYMENT_PENALTY step paid this class this period. Already in
    ///     <c>Interest</c>; 0 on every other row.
    /// </summary>
    public double PrepaymentPenalty { get; set; }
    public double Factor { get; set; }
    public double CreditSupport { get; set; }
    public double BeginCreditSupport { get; set; }
    public double InterestShortfall { get; set; }
    public double AccumInterestShortfall { get; set; }
    public double InterestShortfallPayback { get; set; }
    public double ExcessInterest { get; set; }
    public double? IndexValue { get; set; }
    public double FloaterMargin { get; set; }
    public int AccrualDays { get; set; }
    public bool IsLockedOut { get; set; }

    /// <summary>
    ///     Revolving: what a class that is collateral, not a note, went back to the transferor once its
    ///     series' notes were paid. No cash moves. Absent where nothing was released.
    /// </summary>
    public double? Released { get; set; }
}

public class TriggerResultDto
{
    /// <summary>1-based cashflow period — the index of <see cref="CashflowDate"/>
    /// in the projection schedule. All triggers tested on the same date
    /// share the same period number.</summary>
    public int Period { get; set; }
    public DateTime CashflowDate { get; set; }
    public string TriggerName { get; set; } = "";
    /// <summary>True when the trigger test PASSED this period — the
    /// engine's <see cref="DataObjects.TriggerResult.Passed"/>.</summary>
    public bool Triggered { get; set; }
    /// <summary>The actual numeric value the trigger test produced this
    /// period (e.g. realized delinquency, cumulative net loss).</summary>
    public double? Value { get; set; }
    /// <summary>The threshold the trigger compared against (e.g. the
    /// configured delinquency cutoff, the schedule's loss cap).</summary>
    public double? RequiredValue { get; set; }
}

/// <summary>
///     The waterfall's cash, checked against itself. A run whose every step has
///     <see cref="CashLedgerStepDto.TakenNotPaid" /> and <see cref="CashLedgerStepDto.PaidNotTaken" />
///     at zero, and nothing left, paid out exactly what it collected.
/// </summary>
public class CashLedgerDto
{
    /// <summary>Interest and principal that entered the waterfall (and any servicing fee paid to a strip).</summary>
    public double Collected { get; set; }

    /// <summary>Interest left after the last step with no residual class to take it.</summary>
    public double LeftInterest { get; set; }

    /// <summary>
    ///     Principal left after the last step that no class took: on a deal with a certificate, what
    ///     no structure could place while a note still had a balance; otherwise, what no residual
    ///     class took. Counted total by total.
    /// </summary>
    public double LeftPrincipal { get; set; }

    /// <summary>Cash paid out beyond what was collected: what the running totals stood below zero by at the end of each period, total by total.</summary>
    public double Overdrawn { get; set; }

    /// <summary>Periods that ended with cash no class took.</summary>
    public int PeriodsLeft { get; set; }

    /// <summary>One entry a step, in the order the steps first ran.</summary>
    public List<CashLedgerStepDto> Steps { get; set; } = new();
}

public class CashLedgerStepDto
{
    public string Step { get; set; } = "";
    public int Periods { get; set; }

    /// <summary>What the step took off the running totals, over the run.</summary>
    public double Taken { get; set; }

    /// <summary>The cash recorded on the classes while it ran, over the run.</summary>
    public double Paid { get; set; }

    /// <summary>Taken with no payment recorded: cash the step removed that reached no class.</summary>
    public double TakenNotPaid { get; set; }

    /// <summary>Paid with nothing taken: cash a class received that no running total gave up.</summary>
    public double PaidNotTaken { get; set; }

    public int PeriodsOff { get; set; }
    public DateTime? FirstPeriodOff { get; set; }

    /// <summary>
    ///     Principal paid to classes beyond what their balances fell by. Taken and paid agree on
    ///     it; the class that received it did not hold that much.
    /// </summary>
    public double PaidPastBalance { get; set; }

    /// <summary>What the step took the running totals below zero by: cash it paid beyond what it held.</summary>
    public double Overdrew { get; set; }

    /// <summary>The largest single-period difference; positive is taken and not paid.</summary>
    public double LargestGap { get; set; }
}

public class WaterfallSummaryDto
{
    public int TotalPeriods { get; set; }
    public Dictionary<string, TrancheSummaryDto> TranchesSummary { get; set; } = new();
}

public class TrancheSummaryDto
{
    /// <summary>
    ///     Weighted average life in years, from the request's settle date, computed by
    ///     <c>Cashflow.WeightedAverageLife()</c> — ActualActual-ISDA, and balance-weighted
    ///     rather than principal-weighted for an IO stream, so a notional strip gets the WAL
    ///     of its notional instead of nothing.
    ///
    ///     This endpoint returned no WAL, so every caller computed its own. harmony grew two
    ///     that disagreed — one anchored at settle, one at <c>period / 12</c> from the
    ///     projection start, which overstated every WAL by the cutoff-to-closing gap — and
    ///     consolidated them into a third that approximates ActualActual-ISDA as
    ///     actual/365.25. Returning the engine's own number is what stops the fourth.
    /// </summary>
    public double? Wal { get; set; }

    /// <summary>
    ///     WAL from the balance change (<c>PrevBalance - Balance</c>) on a Thirty360Us day
    ///     count — <c>Cashflow.BalanceWeightedAverageLife()</c>. Distinct from
    ///     <see cref="Wal" /> in BOTH weighting and day count, and the convention prospectus
    ///     decrement tables are usually quoted on.
    /// </summary>
    public double? BalanceWal { get; set; }

    /// <summary>
    ///     WAL from the balance's net reductions alone, on a Thirty360Us day count —
    ///     <c>Cashflow.NetReductionWeightedAverageLife()</c>. A balance that grows (accrued interest added to
    ///     it, or an accrual class behind it) is no reduction here, where <see cref="BalanceWal" /> nets
    ///     the growth off; the two are equal for a balance that never grows. The definition agency REMIC
    ///     supplements state for their decrement tables. Null when the balance never falls.
    /// </summary>
    public double? NetReductionWal { get; set; }

    public double TotalPrincipal { get; set; }
    public double TotalInterest { get; set; }
    public double TotalExpense { get; set; } // Total expense for expense tranches
    public double TotalWritedown { get; set; }
    public double WritedownPct { get; set; }
    public double FinalBalance { get; set; }
    public double FinalFactor { get; set; }
}
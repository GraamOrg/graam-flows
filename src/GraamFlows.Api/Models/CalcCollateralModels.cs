namespace GraamFlows.Api.Models;
// ============== Request Models ==============

public class CalcCollateralRequest
{
    public List<AssetDto> Assets { get; set; } = new();
    public DateTime ProjectionDate { get; set; }

    /// <summary>
    ///     Business days before each monthly row's date at which its collections close (a managed
    ///     pool's Collection Period ends N Business Days before the Payment Date). Places a
    ///     less-than-monthly asset's payment date in a row. Default 0: the row's own date.
    /// </summary>
    public int? CollectionCutoffBusinessDays { get; set; }

    /// <summary>US holiday calendar for <see cref="CollectionCutoffBusinessDays" />. Default "Settlement".</summary>
    public string? HolidayCalendar { get; set; }

    /// <summary>
    ///     The date the collateral starts accruing interest for its owner (a deal's Closing Date).
    ///     Interest an asset accrued before it was bought with the asset and is not Interest
    ///     Proceeds, so it is not projected: an asset's first payment pays only the interest accrued
    ///     since this date. Null: interest accrues from the start of the first projection period.
    /// </summary>
    public DateTime? InterestAccrualStartDate { get; set; }

    /// <summary>
    ///     Hold a CMBS trust's interest reserve on the Actual/360 loans: one day's net interest is
    ///     withheld from each one's January (except in a leap year) and February payments and paid
    ///     out with March's, so the pool's net interest is a 30-day month's in all three, as the
    ///     30/360-equivalent Net Mortgage Rate the pass-through rates are set on. Default false:
    ///     other Actual/360 collateral (a CLO's loans) pays the actual days every month.
    /// </summary>
    public bool InterestReserve { get; set; }
    public AssumptionsDto Assumptions { get; set; } = new();

    /// <summary>
    /// Optional per-asset assumption overrides keyed by AssetId. When provided,
    /// each entry's values override the deal-level <see cref="Assumptions"/> for
    /// that specific asset. Assets without an entry fall back to deal-level.
    /// See graam-flows#5: per-loan CDR/CPR/severity vectors from a loan-level
    /// model (e.g. logit-predicted default probabilities scored per loan).
    /// </summary>
    public Dictionary<string, AssetAssumptionDto>? AssetAssumptions { get; set; }

    /// <summary>
    ///     The assumptions for reverse mortgage participations (<see cref="AssetDto.AssetType" />): required
    ///     when the request holds any, and only then.
    /// </summary>
    public ReverseMortgageAssumptionsDto? ReverseMortgageAssumptions { get; set; }

    /// <summary>
    /// Optional forward-rate curves for ARM/hybrid resets (graam-flows#37), keyed
    /// by index name (e.g. "Libor1M"). Each curve is a list of
    /// <c>[monthOffset, rate]</c> points, where monthOffset is months from
    /// <see cref="ProjectionDate"/> (0 = first projection month) and rate is the
    /// annual percentage (e.g. 4.75). Mirrors the Waterfall endpoint's
    /// <c>marketRates</c> shape. When omitted, ARM resets fall back to a flat rate
    /// (legacy behavior); when supplied, each ARM's fully-indexed coupon is
    /// margin + the curve's rate at each reset. Fixed-rate loans are unaffected.
    /// </summary>
    public Dictionary<string, List<double[]>>? MarketRates { get; set; }
}

/// <summary>
/// Per-asset assumption override. Mirrors the rate fields of <see cref="AssumptionsDto"/>
/// but scoped to a single asset. Any field left null falls through to the
/// deal-level value. PrepaymentType is intentionally not exposed — it's a
/// deal-level mode (selects the ABS-vs-SMM conversion path in the engine),
/// not a per-asset toggle.
/// </summary>
public class AssetAssumptionDto
{
    // Scalar overrides (used if vector is not provided for that key)
    public double? Cpr { get; set; }
    public double? Cdr { get; set; }
    public double? Severity { get; set; }
    public double? Delinquency { get; set; }
    public double? Advancing { get; set; }

    // Recovery lag in months (graam-harmony #3449): recoveries on a period-t
    // default are placed at period t + RecoveryLag. Null inherits the deal-level
    // value; 0 = same-period recovery.
    public int? RecoveryLag { get; set; }

    // Per-period vector overrides — if provided, override the scalar above for this asset.
    public double[]? CprVector { get; set; }
    public double[]? CdrVector { get; set; }
    public double[]? SeverityVector { get; set; }
    public double[]? DelinquencyVector { get; set; }
    public double[]? AdvancingVector { get; set; }
}

public class AssetDto
{
    /// <summary>
    ///     The asset's kind: null for a forward loan (the amortizing engine), or
    ///     "ReverseMortgageParticipation" for a participation in reverse mortgages, its terms in
    ///     <see cref="ReverseMortgage" /> (graam-flows E-H1).
    /// </summary>
    public string? AssetType { get; set; }

    /// <summary>A reverse mortgage participation's terms; set with <see cref="AssetType" />.</summary>
    public ReverseMortgageDto? ReverseMortgage { get; set; }

    public string AssetName { get; set; } = "";
    public string? AssetId { get; set; }
    public string InterestRateType { get; set; } = "FRM"; // FRM, ARM, STEP
    public DateTime OriginalDate { get; set; }
    public double OriginalBalance { get; set; }
    public double OriginalInterestRate { get; set; }
    public double CurrentInterestRate { get; set; }
    public int OriginalAmortizationTerm { get; set; }
    public double CurrentBalance { get; set; }
    public double ServiceFee { get; set; }
    public double DebtService { get; set; }
    public string GroupNum { get; set; } = "0";

    /// <summary>
    ///     The subgroup of <see cref="GroupNum" /> the asset is in, when the group's principal is
    ///     allocated by subgroup (<c>SUBGROUP_SPLIT</c>). Each subgroup is projected on its own, and
    ///     its rows come back as rows of <see cref="GroupNum" /> stating the subgroup, the shape the
    ///     waterfall reads (<see cref="PeriodCashflowDto.Subgroup" />). It is one of its own group's:
    ///     two groups may each have a "2A" (a deal's, and that of a deal it holds). It is not itself a
    ///     group number of the request.
    /// </summary>
    public string? Subgroup { get; set; }

    /// <summary>
    ///     The coupon's day count: "30/360" (the default when absent) or "Actual/360". Any other
    ///     spelling is rejected rather than accrued as 30/360.
    /// </summary>
    public string? DayCount { get; set; }

    /// <summary>
    ///     Payments a year: 12 (the default), 6, 4, 3, 2 or 1. Below 12 the asset pays interest and
    ///     prepays, defaults and recovers only on its payment dates; <see cref="NextPaymentDate" />
    ///     is then required.
    /// </summary>
    public int? PaymentFrequency { get; set; }

    /// <summary>The asset's next payment date (places its payment months).</summary>
    public DateTime? NextPaymentDate { get; set; }

    /// <summary>
    ///     The asset's maturity date. When stated it overrides the term: the asset repays in the row
    ///     whose collection cutoff reaches the date, with interest accrued only up to it.
    /// </summary>
    public DateTime? MaturityDate { get; set; }

    /// <summary>
    ///     The date the tape's whole-month remaining term was counted from (its as-of date). With a
    ///     stated calendar and maturity, the maturity carries the months on that monthly grid since the
    ///     asset's last payment, and a scheduled date in the grid month it ends is no payment. Null:
    ///     the rows since its last payment, every scheduled date paid.
    /// </summary>
    public DateTime? RemainingTermAsOfDate { get; set; }

    /// <summary>
    ///     The date the asset's prepayment lockout ends. With its siblings below, the asset's call
    ///     protection: under <c>prepaymentType</c> "CPY" the asset prepays from the month the LATEST of
    ///     the four falls in, and from the first period when it states none. Ignored otherwise.
    /// </summary>
    public DateTime? LockoutEndDate { get; set; }

    /// <summary>The date the asset's defeasance period ends (see <see cref="LockoutEndDate" />).</summary>
    public DateTime? DefeasanceEndDate { get; set; }

    /// <summary>The date the asset's yield-maintenance period ends (see <see cref="LockoutEndDate" />).</summary>
    public DateTime? YieldMaintenanceEndDate { get; set; }

    /// <summary>
    ///     The date the asset's prepayment-premium (fixed penalty) period ends (see
    ///     <see cref="LockoutEndDate" />).
    /// </summary>
    public DateTime? PrepaymentPremiumEndDate { get; set; }

    // ARM-specific fields
    public int InitialAdjustmentPeriod { get; set; }
    public int AdjustmentPeriod { get; set; }
    public double InitialRate { get; set; }
    public string? IndexName { get; set; } // Libor1M, Sofr30Avg, TermSofr1M, etc.
    public double IndexMargin { get; set; }
    public double? LifeAdjustmentCap { get; set; }
    public double? LifeAdjustmentFloor { get; set; }
    /// <summary>
    ///     The most the rate may rise at a reset, in percentage points: every reset that
    ///     <see cref="InitialAdjustmentCap" /> or <see cref="SubsequentAdjustmentCap" /> does not cover. Its
    ///     meaning never depends on them, so an engine that predates them reads a payload the same way.
    /// </summary>
    public double? AdjustmentCap { get; set; }

    /// <summary>The most the rate may rise at the FIRST reset (a hybrid ARM's initial cap); wins over <see cref="AdjustmentCap" /> there.</summary>
    public double? InitialAdjustmentCap { get; set; }

    /// <summary>The most the rate may rise at each reset AFTER the first (the subsequent cap); wins over <see cref="AdjustmentCap" /> there.</summary>
    public double? SubsequentAdjustmentCap { get; set; }

    /// <summary>
    ///     The most the rate may FALL at a reset, in percentage points (positive): every reset that
    ///     <see cref="InitialAdjustmentFloor" /> or <see cref="SubsequentAdjustmentFloor" /> does not cover.
    ///     Absent: only <see cref="LifeAdjustmentFloor" /> limits a fall.
    /// </summary>
    public double? AdjustmentFloor { get; set; }

    /// <summary>The most the rate may fall at the FIRST reset, in percentage points (positive).</summary>
    public double? InitialAdjustmentFloor { get; set; }

    /// <summary>The most the rate may fall at each reset AFTER the first, in percentage points (positive).</summary>
    public double? SubsequentAdjustmentFloor { get; set; }

    /// <summary>
    ///     How many days before a reset its index is read (rounded up to whole months of 365.25 / 12
    ///     days). Absent: the index of the month before the reset.
    /// </summary>
    public int? IndexLookbackDays { get; set; }

    /// <summary>The increment index + margin is rounded to (nearest) before the caps, e.g. 0.125. Absent: not rounded.</summary>
    public double? RateRounding { get; set; }

    /// <summary>
    ///     A servicing fee in DOLLARS per loan per month (40 = $40), capped each period at the asset's
    ///     interest after its percent <see cref="ServiceFee" />, charged on <see cref="LoanCount" /> loans
    ///     times the asset's survival factor. It comes off net interest as <see cref="ServiceFee" /> does.
    ///     Any asset type.
    /// </summary>
    public double? ServiceFeeAmount { get; set; }

    /// <summary>How many loans the asset represents (a rep line's count), for <see cref="ServiceFeeAmount" />. Absent: 1.</summary>
    public double? LoanCount { get; set; }

    // IO-specific fields
    public bool IsIO { get; set; }
    public int? IOTerm { get; set; }

    // A balloon loan's amortization schedule (months) when it is longer than the term to
    // maturity — the level payment is computed over it and the remaining balance repays at
    // maturity. Absent: the payment amortizes over the term.
    public int? BalloonAmortizationTerm { get; set; }

    /// <summary>
    ///     The asset's own scheduled payments, one amount per monthly collection period: element 0
    ///     (period 1) is the first projection row. For a pool whose balance is its receivables'
    ///     scheduled payments discounted at a stated rate, sent with that rate as the coupon and the
    ///     discounted value as the current balance. Each period pays interest on the beginning
    ///     balance and the rest of the payment as principal; a payment below the interest (a month
    ///     with nothing due) accretes the shortfall into the balance. Prepayments and defaults scale
    ///     the remaining payments pro rata; the last payment also repays any balance left. Not
    ///     combinable with a less-than-monthly <see cref="PaymentFrequency" />, a stated payment or
    ///     maturity date, IO, ARM or a balloon schedule. Absent (or empty): the level payment.
    /// </summary>
    public double[]? ScheduledPayments { get; set; }

    /// <summary>
    ///     The asset's prepayment penalty schedule (<c>IAsset.PrepaymentPenalties</c>): steps of
    ///     <c>{ from, pct }</c> in date order, each the penalty in percent of the principal
    ///     voluntarily prepaid from the payment date in <c>from</c>'s month on, the last a step of 0
    ///     where the penalty ends. Absent: no penalty. Monthly projection periods only.
    /// </summary>
    public List<PrepaymentPenaltyStepDto>? PrepaymentPenalties { get; set; }

    /// <summary>
    ///     A fixed amount of principal the asset pays every monthly period (<c>IAsset.ScheduledPrincipal</c>):
    ///     interest on the balance plus this principal, unchanged by prepayments, the rest at maturity.
    ///     Wins over <see cref="DebtService" />. Not combinable with <see cref="ScheduledPayments" />,
    ///     PIK or a bullet. Absent: the level payment.
    /// </summary>
    public double? ScheduledPrincipal { get; set; }

    // Forbearance
    public double? ForbearanceAmt { get; set; }

    // Step rates
    public string? StepDatesList { get; set; }
    public string? StepRatesList { get; set; }
}

/// <summary>One step of an asset's prepayment penalty schedule (<see cref="AssetDto.PrepaymentPenalties" />).</summary>
/// <summary>
///     One representative line of reverse mortgages (FHA HECM, 24 CFR part 206) and the participation in
///     it a pool holds. Amounts in dollars, rates in percent per annum, as the offering document states them.
/// </summary>
public class ReverseMortgageDto
{
    /// <summary>The pool's participation in the line at the cut-off.</summary>
    public double ParticipationBalance { get; set; }

    /// <summary>The line's whole loan balance, at least the participation.</summary>
    public double LoanBalance { get; set; }

    /// <summary>The fraction of the pool the trust owns, 0 to 1.</summary>
    public double ShareInTrust { get; set; } = 1.0;

    /// <summary>The loans' age in months at the cut-off.</summary>
    public int Age { get; set; }

    /// <summary>FIXED or ADJUSTABLE.</summary>
    public string RateType { get; set; } = "FIXED";

    public double GrossRate { get; set; }

    /// <summary>An adjustable line's index: an engine market-data member, read from the run's curves.</summary>
    public string? Index { get; set; }

    public double? GrossMargin { get; set; }
    public double? LifetimeFloor { get; set; }
    public double? LifetimeCap { get; set; }

    /// <summary>MONTHLY or ANNUAL.</summary>
    public string? ResetFrequency { get; set; }

    /// <summary>
    ///     Months after the cut-off month until the first reset, as the offering document prints it
    ///     ("an entry of '1' signifies that the next rate reset month is the first day of" the month after
    ///     the cut-off month): the reset rate applies from projection month 1 + this.
    /// </summary>
    public int? MonthsToNextReset { get; set; }

    /// <summary>The most an annual reset may move the rate, percent; null when none is stated.</summary>
    public double? AnnualAdjustmentCap { get; set; }

    public double MipRate { get; set; }
    public double ServicingFeeMargin { get; set; }
    public double MonthlyServicingFee { get; set; }
    public double InitialScheduledDraw { get; set; }
    public double SubsequentScheduledDraw { get; set; }

    /// <summary>Months of scheduled draws left; null for tenure (no end); 0 for none.</summary>
    public int? RemainingDrawTerm { get; set; }

    /// <summary>The first 12 months' cap on unscheduled draws; null for no first-year restriction.</summary>
    public double? InitialAvailableLineOfCredit { get; set; }

    public double AvailableLineOfCredit { get; set; }
    public double MaximumClaimAmount { get; set; }
}

/// <summary>A run's reverse mortgage assumptions, each as the offering document states it, never defaulted.</summary>
public class ReverseMortgageAssumptionsDto
{
    /// <summary>The annual termination rate (CPR %) by loan age, the first value for age 1; the last value holds.</summary>
    public double[]? TerminationCprByAge { get; set; }

    /// <summary>The run's speed, percent of the termination vector.</summary>
    public double TerminationSpeedPct { get; set; } = 100.0;

    /// <summary>The annual draw rate (%) by loan age, the first value for age 1; the last value holds.</summary>
    public double[]? DrawRateByAge { get; set; }

    /// <summary>The loan balance, percent of the maximum claim amount, at which a line is bought out.</summary>
    public double? BuyoutThresholdPct { get; set; }

    /// <summary>The loan age in months at which a line still outstanding is bought out.</summary>
    public int? MaximumTermMonths { get; set; }
}

/// <summary>A reverse mortgage group's month, beyond the cashflow row: the loans behind the participations.</summary>
public class ReverseMortgagePeriodDto
{
    public double LoanBalance { get; set; }
    public double UnscheduledDraws { get; set; }
    public double ScheduledDraws { get; set; }
    public double ServicingFeeDraws { get; set; }
    public double MortgageInsurancePremium { get; set; }

    /// <summary>The part of the month's cash a buyout paid.</summary>
    public double BuyoutCash { get; set; }

    public int LinesBoughtOut { get; set; }
}

public class PrepaymentPenaltyStepDto
{
    public DateTime From { get; set; }
    public double Pct { get; set; }
}

public class AssumptionsDto
{
    // Scalar values (used if vector strings are not provided)
    public double Cpr { get; set; } = 6.0; // Annual CPR %
    public double Cdr { get; set; } = 0.5; // Annual CDR %
    public double Severity { get; set; } = 40.0; // Loss severity %
    public double Delinquency { get; set; } = 0.0; // Delinquency rate %
    public double Advancing { get; set; } = 100.0; // Advancing rate %

    // Prepayment convention: "CPR" (default, % of current balance), "ABS" (% of
    // original balance), or "SMM" (direct monthly prepay hazard, no de-annualization).
    // Auto ABS deals use "ABS"; RMBS/agency deals use "CPR"; loan-level monthly
    // hazard models (harmony #1226) use "SMM".
    public string PrepaymentType { get; set; } = "CPR";

    // Default convention: "CDR" (default, annual rate, de-annualized to monthly)
    // or "MDR" (direct monthly default hazard, no de-annualization). Loan-level
    // monthly hazard models (harmony #1226) use "MDR".
    public string DefaultType { get; set; } = "CDR";

    // Delinquency basis: "PctCurrBal" (default; delinquency is a % of the current balance) or
    // "PctOrigBal" (a % of the original balance, capped at the current balance). It moves only
    // DelinqBalance and what the delinquency triggers read; delinquency carries no cash.
    public string? DelinquencyType { get; set; }

    // Severity convention: "Pct" (default; severity is the % of a defaulted balance that is lost)
    // or "LossAmount" (severity / severityVector is the POOL's loss in dollars for that period,
    // spread over the period's defaulted principal pro rata and capped at it). Loss that has no
    // defaults to land on is not carried forward; severityResolution reports it.
    public string? SeverityType { get; set; }

    // Weighted average remaining term (months) — used for ABS-to-SMM amortization adjustment.
    public int Wam { get; set; } = 0;

    // Recovery lag in months (graam-harmony #3449): recoveries on a period-t
    // default are placed at period t + RecoveryLag (the liquidation timeline).
    // 0 = same-period recovery.
    public int RecoveryLag { get; set; } = 0;

    // Per-period arrays — if provided, these override the scalar values above.
    // Each element is one period's rate (e.g., [10.4, 9.8, 8.2, ...] for monthly CDR %).
    public double[]? CprVector { get; set; }
    public double[]? CdrVector { get; set; }
    public double[]? SeverityVector { get; set; }
    public double[]? DelinquencyVector { get; set; }
    public double[]? AdvancingVector { get; set; }

    // PolyPaths format strings (legacy) — "6.0", "1.0R12,6.0", "6.0/12", "202301,1.0R12,6.0"
    // Used only if the array version above is not provided.
    public string? CprVectorStr { get; set; }
    public string? CdrVectorStr { get; set; }
    public string? SeverityVectorStr { get; set; }
    public string? DelinquencyVectorStr { get; set; }
    public string? AdvancingVectorStr { get; set; }
}

// ============== Response Models ==============

public class CalcCollateralResponse
{
    public List<PeriodCashflowDto> Cashflows { get; set; } = new();
    public CollateralSummaryDto Summary { get; set; } = new();

    /// <summary>
    ///     What the run priced its floating indices on (graam-flows#102). Present on every
    ///     successful response: a consumer that needs to know whether a number rests on a supplied
    ///     index or an assumed one reads <see cref="MarketRateResolutionDto.IndexSource" />.
    /// </summary>
    public MarketRateResolutionDto? MarketRateResolution { get; set; }

    /// <summary>
    ///     The prepayment convention the run applied. Present on every successful response, so a
    ///     consumer reads which convention ran instead of inferring it from the speeds; under CPY it
    ///     also says which assets had no call-protection date and so prepaid from the first period.
    /// </summary>
    public PrepaymentResolutionDto? PrepaymentResolution { get; set; }

    /// <summary>
    ///     The delinquency basis the run applied. Present on every successful response; an engine
    ///     that predates <see cref="AssumptionsDto.DelinquencyType" /> ignores the field and answers
    ///     without this.
    /// </summary>
    public DelinquencyResolutionDto? DelinquencyResolution { get; set; }

    /// <summary>
    ///     The severity convention the run applied, and under LossAmount how much of the stated
    ///     dollar loss was booked. Present on every successful response.
    /// </summary>
    public SeverityResolutionDto? SeverityResolution { get; set; }

    /// <summary>
    ///     The assets that paid a stated principal amount (<see cref="AssetDto.ScheduledPrincipal" />).
    ///     Present on every successful response, so a caller that sent the field reads whether it ran
    ///     (an engine that predates it ignores the field and answers without this list).
    /// </summary>
    public List<string> ScheduledPrincipalAssetIds { get; set; } = new();

    /// <summary>
    ///     The assets whose prepayment penalty schedule was read (<see cref="AssetDto.PrepaymentPenalties" />).
    ///     Present on every successful response, so a caller that sent schedules reads whether they
    ///     ran: an engine that predates the field ignores it and answers without this list, and its
    ///     rows carry no penalty.
    /// </summary>
    public List<string> PrepaymentPenaltyAssetIds { get; set; } = new();

    /// <summary>
    ///     The assets charged a dollar servicing fee per loan (<see cref="AssetDto.ServiceFeeAmount" />).
    ///     Present on every successful response, so a caller that sent the field reads whether it ran.
    /// </summary>
    public List<string> ServiceFeeAmountAssetIds { get; set; } = new();

    /// <summary>
    ///     The ARM assets that sent any of the reset terms <see cref="AssetDto.InitialAdjustmentCap" />,
    ///     <see cref="AssetDto.SubsequentAdjustmentCap" />, <see cref="AssetDto.AdjustmentFloor" />,
    ///     <see cref="AssetDto.InitialAdjustmentFloor" />, <see cref="AssetDto.SubsequentAdjustmentFloor" />,
    ///     <see cref="AssetDto.IndexLookbackDays" /> or <see cref="AssetDto.RateRounding" />. Present on
    ///     every successful response, so a caller that sent them reads whether they ran.
    /// </summary>
    public List<string> ArmResetTermsAssetIds { get; set; } = new();
}

public class SeverityResolutionDto
{
    /// <summary>The convention applied: "Pct" or "LossAmount".</summary>
    public string SeverityType { get; set; } = "Pct";

    /// <summary>Under LossAmount, the dollar loss the request stated, summed over the run. Null otherwise.</summary>
    public double? LossRequested { get; set; }

    /// <summary>Under LossAmount, the dollar loss the run booked against defaults. Null otherwise.</summary>
    public double? LossBooked { get; set; }

    /// <summary>
    ///     Under LossAmount, each period whose stated loss exceeded that period's defaulted principal
    ///     (all of it, when nothing defaulted), with the amount that was not booked. Empty otherwise.
    /// </summary>
    public List<UnbookedLossDto> UnbookedByPeriod { get; set; } = new();
}

public class UnbookedLossDto
{
    /// <summary>The projection period, numbered from 1; with several groups, key on the date.</summary>
    public int Period { get; set; }
    public DateTime CashflowDate { get; set; }
    public double Amount { get; set; }
}

public class DelinquencyResolutionDto
{
    /// <summary>The basis applied: "PctCurrBal" or "PctOrigBal".</summary>
    public string DelinquencyType { get; set; } = "PctCurrBal";
}

public class PrepaymentResolutionDto
{
    /// <summary>The convention applied: "CPR", "ABS", "SMM", "CPY" or "PSA".</summary>
    public string PrepaymentType { get; set; } = "CPR";

    /// <summary>Under CPY, the assets that stated at least one call-protection end date. Null otherwise.</summary>
    public int? AssetsWithCallProtectionDates { get; set; }

    /// <summary>
    ///     Under CPY, the assets that stated none and so prepaid from the first period. Null otherwise.
    /// </summary>
    public int? AssetsWithoutCallProtectionDates { get; set; }

    /// <summary>
    ///     The ids of the first <see cref="MaxListedAssets" /> of
    ///     <see cref="AssetsWithoutCallProtectionDates" />.
    /// </summary>
    public List<string> AssetIdsWithoutCallProtectionDates { get; set; } = new();

    /// <summary>
    ///     Under PSA, the assets whose ramp age was read from their origination date. Null otherwise.
    /// </summary>
    public int? AssetsAgedFromOriginalDate { get; set; }

    /// <summary>
    ///     Under PSA, the assets with no origination date, or one after the projection date, so their
    ///     ramp started at age 1. Null otherwise.
    /// </summary>
    public int? AssetsWithoutOriginalDate { get; set; }

    /// <summary>The ids of the first <see cref="MaxListedAssets" /> of <see cref="AssetsWithoutOriginalDate" />.</summary>
    public List<string> AssetIdsWithoutOriginalDate { get; set; } = new();

    public const int MaxListedAssets = 20;
}

public class PeriodCashflowDto
{
    public int Period { get; set; }
    public DateTime CashflowDate { get; set; }
    public string GroupNum { get; set; } = "0";

    /// <summary>
    ///     The subgroup of <see cref="GroupNum" /> this row's collateral is, when the group's
    ///     principal is allocated by subgroup (<c>SUBGROUP_SPLIT</c>). Rows of one group and date
    ///     are then merged into the group's row, and each subgroup's principal is kept.
    /// </summary>
    public string? Subgroup { get; set; }

    /// <summary>
    ///     The row is interest-only classes held, as its <see cref="Subgroup" /> (a mixed group's Underlying
    ///     Certificates that are IOs): its balances are their notional and it pays no principal. Its subgroup's
    ///     balance falls as the notional does, so a notional on SUBGROUP_k follows it; it is never split as
    ///     principal. Stated only with a subgroup.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Notional { get; set; }

    public double BeginBalance { get; set; }
    public double Balance { get; set; }
    public double ScheduledPrincipal { get; set; }
    public double UnscheduledPrincipal { get; set; }
    public double Interest { get; set; }
    public double NetInterest { get; set; }
    public double ServiceFee { get; set; }

    /// <summary>Inbound only: see <see cref="GraamFlows.Objects.DataObjects.PeriodCashflows.InterestWithheld" />.</summary>
    public double InterestWithheld { get; set; }

    public double DefaultedPrincipal { get; set; }
    public double RecoveryPrincipal { get; set; }

    /// <summary>
    ///     Recovery spent on reinvestment purchases (graam-harmony#5596). Returned so the identity
    ///     <c>defaulted = collateralLoss + recoveryPrincipal + reinvestedRecoveryPrincipal</c> is
    ///     checkable on a reinvesting run. Zero otherwise.
    /// </summary>
    public double ReinvestedRecoveryPrincipal { get; set; }

    /// <summary>
    ///     Defaulted principal whose loan is liquidated this period, the principal a realized loss
    ///     is struck on: <c>collateralLoss = liquidatedPrincipal − (recoveryPrincipal +
    ///     reinvestedRecoveryPrincipal)</c>. With no recovery lag it equals
    ///     <see cref="DefaultedPrincipal" />. With a lag, a period-t default is liquidated at
    ///     t + lag, the period its recovery arrives; until then the loan is awaiting liquidation
    ///     and no loss is realized on it. Posted back to the waterfall, null (a caller that states
    ///     no liquidation) reads as liquidated in the period it defaulted.
    /// </summary>
    public double? LiquidatedPrincipal { get; set; }

    public double CollateralLoss { get; set; }
    public double DelinqBalance { get; set; }
    public double ForbearanceRecovery { get; set; }
    public double ForbearanceLiquidated { get; set; }
    public double ForbearanceUnscheduled { get; set; }
    public double AccumForbearance { get; set; }
    public double Wac { get; set; }

    /// <summary>
    ///     WAC net of the servicing fee — <c>NetInterest * 1200 / BeginBalance</c>, computed on
    ///     every period alongside <see cref="Wac" />. It was the one wavg the mapper never
    ///     carried, so a consumer rendering a Net WAC column had nothing to render.
    /// </summary>
    public double NetWac { get; set; }

    /// <summary>
    ///     The WAC the WATERFALL actually distributed on, stamped by the structure during the
    ///     run. Zero on <c>/api/CalcCollateral</c>, which returns collateral before any waterfall
    ///     has touched it; real on the collateral the waterfall returns.
    /// </summary>
    public double EffectiveWac { get; set; }

    public double Wam { get; set; }
    public double Wala { get; set; }
    public double Vpr { get; set; }
    public double Cdr { get; set; }
    public double Sev { get; set; }
    public double Dq { get; set; }
    public double CumDefaultedPrincipal { get; set; }
    public double CumDefaultedPrincipalPct { get; set; }
    public double CumCollateralLoss { get; set; }
    public double CumCollateralLossPct { get; set; }
    public double UnAdvancedPrincipal { get; set; }
    public double UnAdvancedInterest { get; set; }
    public double AdvancedPrincipal { get; set; }
    public double AdvancedInterest { get; set; }
    public double Expenses { get; set; }

    /// <summary>
    ///     The period's Modification Loss Amount, for a deal that states a Modification Loss
    ///     Priority (agency CRT). Optional and zero by default, so every existing caller is
    ///     unaffected. Posted rather than derived: it is a function of each loan's Original and
    ///     Current Accrual Rates, which the waterfall never sees.
    /// </summary>
    public double ModificationLoss { get; set; }

    /// <summary>
    ///     Prepayment penalties the borrowers paid this period (<c>PeriodCashflows.PrepaymentPenalty</c>),
    ///     from the assets' <see cref="AssetDto.PrepaymentPenalties" />. Not in <see cref="Interest" />;
    ///     a deal pays it to classes with a PREPAYMENT_PENALTY step. Posted back to the waterfall
    ///     as returned; zero by default.
    /// </summary>
    public double PrepaymentPenalty { get; set; }

    /// <summary>
    ///     A reverse mortgage participation's interest for the period, added to its balance: such a row pays
    ///     no interest. Its <see cref="UnscheduledPrincipal" /> is the cash the participations paid (principal
    ///     and accrued interest as one amount), so BeginBalance + AccruedInterest − UnscheduledPrincipal =
    ///     Balance. Null on every other row.
    /// </summary>
    public double? AccruedInterest { get; set; }

    /// <summary>A reverse mortgage group's loans and draws for the period; null on every other row.</summary>
    public ReverseMortgagePeriodDto? ReverseMortgage { get; set; }
}

public class CollateralSummaryDto
{
    public int TotalPeriods { get; set; }
    public double OriginalBalance { get; set; }
    public double Wac { get; set; }
    public double Wam { get; set; }
    public double Wala { get; set; }
    public double TotalScheduledPrincipal { get; set; }
    public double TotalUnscheduledPrincipal { get; set; }
    public double TotalInterest { get; set; }
    public double TotalDefaultedPrincipal { get; set; }
    public double TotalRecoveryPrincipal { get; set; }
    public double TotalCollateralLoss { get; set; }
    public double CumDefaultPct { get; set; }
    public double CumLossPct { get; set; }
}
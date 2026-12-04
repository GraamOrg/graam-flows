using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.Objects.DataObjects;

public interface IAsset
{
    string AssetName { get; set; }
    string AssetId { get; set; }
    InterestRateType InterestRateType { get; set; }

    /// <summary>
    ///     Principal-repayment style (amortizing / bullet / PIK). Defaults to
    ///     <see cref="AmortizationType.Amortizing" /> so existing assets and
    ///     payloads that never set it keep the pre-existing scheduled-amortization
    ///     behavior unchanged.
    /// </summary>
    AmortizationType AmortizationType { get; set; }

    /// <summary>
    ///     How the coupon accrues per period. Defaults to <see cref="AccrualBasis.Thirty360" /> so
    ///     existing assets and payloads accrue exactly as before.
    /// </summary>
    AccrualBasis AccrualBasis { get; set; }

    /// <summary>
    ///     Payments a year (12 monthly — the default — 4 quarterly, 2 semi-annual). A less-than-monthly
    ///     asset pays interest and prepays, defaults and recovers only on its payment dates
    ///     (<c>PaymentSchedule</c>).
    /// </summary>
    int PaymentFrequency { get; set; }

    /// <summary>The asset's next payment date, which places its payment months. Required below 12.</summary>
    DateTime? NextPaymentDate { get; set; }

    /// <summary>
    ///     The absolute period of the first payment row, when the caller places it directly (bought
    ///     collateral pays on its purchase calendar). Overrides <see cref="NextPaymentDate" />.
    /// </summary>
    int? FirstPaymentAbsT { get; set; }

    /// <summary>
    ///     The asset's stated maturity date, or null. When stated it is the asset's maturity: it repays
    ///     in the projection row that collects the date (the row's collection cutoff, as for a payment
    ///     date), and its last payment pays the interest accrued only up to the date.
    /// </summary>
    DateTime? MaturityDate { get; set; }

    /// <summary>
    ///     The date the asset's whole-month remaining term was counted from (its tape's as-of date), or
    ///     null. With a stated calendar and maturity, the maturity then carries the months on that
    ///     monthly grid since the asset's last payment, and a scheduled date in the grid month the
    ///     maturity ends is no payment (<c>PaymentSchedule.IsPayment</c>).
    /// </summary>
    DateTime? RemainingTermAsOfDate { get; set; }

    /// <summary>
    ///     The asset's call protection: the dates its lockout, defeasance, yield-maintenance and
    ///     prepayment-premium periods end, each null when the asset has no such period. Read only under
    ///     <see cref="PrepaymentTypeEnum.CPY" />, where the asset prepays from the month the latest of
    ///     them falls in. The first three are a CMBS loan's SEC Reg AB II asset-level fields; defeasance
    ///     has no Reg AB II field and is stated by the prospectus's prepayment provision.
    /// </summary>
    DateTime? LockoutEndDate { get; set; }

    /// <inheritdoc cref="LockoutEndDate" />
    DateTime? DefeasanceEndDate { get; set; }

    /// <inheritdoc cref="LockoutEndDate" />
    DateTime? YieldMaintenanceEndDate { get; set; }

    /// <inheritdoc cref="LockoutEndDate" />
    DateTime? PrepaymentPremiumEndDate { get; set; }

    DateTime OriginalDate { get; set; }
    double OriginalBalance { get; set; }
    double OriginalInterestRate { get; set; }
    double CurrentInterestRate { get; set; }
    int OriginalAmortizationTerm { get; set; }
    double CurrentBalance { get; set; }
    double BalanceAtIssuance { get; set; }
    double OriginalLTV { get; set; }
    string GroupNum { get; set; }
    string LoanStatus { get; set; }
    double ServiceFee { get; set; }
    double DebtService { get; set; }
    int InitialAdjustmentPeriod { get; set; }
    int AdjustmentPeriod { get; set; }
    double InitialRate { get; set; }
    MarketDataInstEnum IndexName { get; set; }
    double IndexMargin { get; set; }
    double? LifeAdjustmentCap { get; set; }
    double? LifeAdjustmentFloor { get; set; }
    /// <summary>
    ///     The most an ARM's rate may RISE at a reset, in percentage points: every reset that
    ///     <see cref="InitialAdjustmentCap" /> or <see cref="SubsequentAdjustmentCap" /> does not cover.
    ///     Its meaning never depends on them, so an engine that predates them reads it the same way.
    ///     Null: no periodic cap upward.
    /// </summary>
    double? AdjustmentCap { get; set; }

    /// <summary>
    ///     The most an ARM's rate may rise at its FIRST reset, in percentage points (a hybrid ARM's
    ///     initial cap). Wins over <see cref="AdjustmentCap" /> there. Null: the first reset takes
    ///     <see cref="AdjustmentCap" />.
    /// </summary>
    double? InitialAdjustmentCap { get; set; }

    /// <summary>
    ///     The most an ARM's rate may rise at each reset AFTER the first, in percentage points (a hybrid
    ///     ARM's subsequent cap). Wins over <see cref="AdjustmentCap" /> there. Null: those resets take
    ///     <see cref="AdjustmentCap" />.
    /// </summary>
    double? SubsequentAdjustmentCap { get; set; }

    /// <summary>
    ///     The most an ARM's rate may FALL at a reset, in percentage points (a positive number): every
    ///     reset that <see cref="InitialAdjustmentFloor" /> or <see cref="SubsequentAdjustmentFloor" />
    ///     does not cover. Null: no periodic limit downward (only the life floor).
    /// </summary>
    double? AdjustmentFloor { get; set; }

    /// <summary>
    ///     The most an ARM's rate may fall at its FIRST reset, in percentage points (a positive number).
    ///     Null: the first reset takes <see cref="AdjustmentFloor" />.
    /// </summary>
    double? InitialAdjustmentFloor { get; set; }

    /// <summary>
    ///     The most an ARM's rate may fall at each reset AFTER the first, in percentage points (a positive
    ///     number). Null: those resets take <see cref="AdjustmentFloor" />.
    /// </summary>
    double? SubsequentAdjustmentFloor { get; set; }

    /// <summary>
    ///     How many days before a reset its index is read. Converted to projection rows at an average
    ///     month (365.25 / 12 days), rounded up: 1 to 30 days reads the previous row's index, 31 to 60
    ///     two rows back, 0 the reset row's own. Null: the previous row's index (as before the field).
    /// </summary>
    int? IndexLookbackDays { get; set; }

    /// <summary>
    ///     The increment index + margin is rounded to, to the nearest, before the caps apply (0.125 for
    ///     "the nearest one-eighth of one percentage point"). Null or 0: not rounded.
    /// </summary>
    double? RateRounding { get; set; }

    /// <summary>
    ///     A servicing fee in DOLLARS per loan per month, capped each period at the interest the asset
    ///     pays (after its percent <see cref="ServiceFee" />). Charged on the loans still outstanding:
    ///     <see cref="LoanCount" /> times the asset's survival factor (its performing balance over its
    ///     scheduled balance). It is part of the period's servicing fee, so it comes off net interest
    ///     exactly as <see cref="ServiceFee" /> does. Null or 0: no dollar fee.
    /// </summary>
    double? ServiceFeeAmount { get; set; }

    /// <summary>
    ///     How many loans the asset represents (a rep line's loan count), for
    ///     <see cref="ServiceFeeAmount" />. Null: 1.
    /// </summary>
    double? LoanCount { get; set; }

    bool IsIO { get; set; }
    int? IOTerm { get; set; }

    /// <summary>
    ///     The amortization schedule, in months from the first amortizing payment, that a BALLOON
    ///     loan's level payment is computed over when it is longer than the loan's term to maturity
    ///     (a 10-year commercial mortgage on a 30-year schedule). Null or 0: the payment amortizes
    ///     over the term, as before.
    /// </summary>
    int? BalloonAmortizationTerm { get; set; }

    /// <summary>
    ///     The asset's own scheduled payments, one per monthly collection period counted from the
    ///     projection start (element 0 is the first projection row), or null. When stated they replace
    ///     the level payment: each period's interest is the coupon on the beginning balance, its
    ///     scheduled principal is the stated payment less that interest, and a payment below the
    ///     interest (a month with no payment due) accretes the shortfall into the balance. Prepayments
    ///     and defaults scale every later payment pro rata, and the asset repays whatever is left with
    ///     its last stated payment (<c>StatedPayments</c>).
    /// </summary>
    double[]? ScheduledPayments { get; set; }

    /// <summary>
    ///     The asset's prepayment penalty schedule, in date order, or null for none. A voluntary
    ///     prepayment (the prepayment rate's principal, never a default, a balloon or the end of the
    ///     projection) pays the step's percent of the principal prepaid, reported as the period's
    ///     <see cref="PeriodCashflows.PrepaymentPenalty" />. Before the first step there is no
    ///     penalty; the last step lasts to the end, so a schedule ends with a step of 0. It does not
    ///     hold prepayments: call protection is <see cref="LockoutEndDate" /> and its siblings.
    /// </summary>
    List<PrepaymentPenaltyStep>? PrepaymentPenalties { get; set; }

    /// <summary>
    ///     A fixed amount of principal the asset pays every monthly period, or null. Some commercial
    ///     mortgages amortize by a stated dollar amount instead of a level payment: interest on the
    ///     balance plus the same principal every month, and the balance left at maturity balloons.
    ///     It is the loan's contractual figure, so a prepayment does not change it (a curtailed loan
    ///     keeps paying the same principal). When stated it wins over <see cref="DebtService" />, which
    ///     a caller may still send for an engine that predates this field.
    /// </summary>
    double? ScheduledPrincipal { get; set; }
    double? ForbearanceAmt { get; set; }
    string StepDatesList { get; set; }
    string StepRatesList { get; set; }

    /// <summary>
    ///     Weighted average loan age in months. Used for ABS-to-SMM conversion where
    ///     the pool's seasoning affects the prepayment rate formula.
    /// </summary>
    int Wala { get; set; }
}
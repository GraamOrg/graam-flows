using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.Objects.DataObjects;

public interface IDeal : IPayRuleAssemblyStore
{
    string DealName { get; }
    IList<IAsset> Assets { get; }
    IList<ITranche> Tranches { get; }
    IList<IDealStructure> DealStructures { get; }
    IList<IDealStructurePseudo> DealStructurePseudo { get; }
    DateTime FactorDate { get; set; }
    IList<IDealTrigger> DealTriggers { get; }
    IList<IDealVariables> DealVariables { get; }
    string CashflowEngine { get; }
    IList<IDealFieldValue> DealFieldValues { get; }
    IList<IPayRule> PayRules { get; }
    IList<IScheduledVariable> ScheduledVariables { get; }
    IList<IExchShare> ExchShares { get; }
    string InterestTreatment { get; }
    InterestTreatmentEnum InterestTreatmentEnum { get; }
    double BalanceAtIssuance { get; }
    string EncodedRules { get; set; }

    /// <summary>
    /// Waterfall structure type (e.g., "UnifiedStructure", "ComposableStructure")
    /// </summary>
    string WaterfallType { get; }

    /// <summary>
    /// Waterfall execution order for ComposableStructure
    /// (e.g., ["EXPENSE", "INTEREST", "PRINCIPAL_SCHEDULED", ...])
    /// </summary>
    IList<string> ExecutionOrder { get; }

    /// <summary>
    /// The waterfall's steps include RESERVE_DEPOSIT. Reads only when ExecutionOrder is empty:
    /// the default order runs a deposit the deal declared, not one it did not.
    /// </summary>
    bool DeclaresReserveDeposit { get; }

    /// <summary>
    /// The collateral groups a unified waterfall states steps for ("1" and each of its groups),
    /// or empty when it states none. A run whose collateral carries any other set of groups is
    /// refused: a stated group with no collateral pays its classes nothing, and collateral no
    /// group's classes are paid from is never distributed.
    /// </summary>
    IList<string> StatedGroups { get; }

    /// <summary>
    /// The stated groups whose collateral interest is paid with group 1's: each period their
    /// interest and net interest are posted in group 1's row before the waterfall runs.
    /// </summary>
    IList<string> PooledInterestGroups { get; }

    /// <summary>
    /// Each collateral group's own first Payment Date, by group number, for a deal whose groups
    /// start in different months (graam-flows#255). Empty: every group starts on the deal's, as before.
    /// </summary>
    IReadOnlyDictionary<string, DateTime> GroupFirstPayDates { get; }

    /// <summary>
    /// Date from which collateral cashflows participate in distributions. Null keeps the
    /// derived boundary (first-of-month of the first tranche's FirstPayDate), so an
    /// existing caller is unaffected.
    /// </summary>
    DateTime? CollateralAccrualStartDate { get; }

    /// <summary>
    /// What to do with collateral periods dated before that boundary: "Align", "Fold" or
    /// "Drop". Null means ALIGN — re-date onto the pay schedule where that applies and fold
    /// whatever it cannot reach — which is what the engine has done since #2748.
    /// Where the re-dating APPLIES it is the only policy that conserves principal AND keeps a
    /// distribution to one collateral month; where it does not (non-monthly, or a boundary
    /// later than first pay) it folds the remainder and the output is byte-identical to Fold.
    /// Drop is the only
    /// one that discards: it pays the excluded stub to nobody and writes it down nowhere.
    /// </summary>
    string FirstPeriodCollateralPolicy { get; }

    FirstPeriodCollateralPolicyEnum FirstPeriodCollateralPolicyEnum { get; }

    /// <summary>
    /// Configuration for OC turbo paydown step (optional).
    /// </summary>
    OcTargetConfig? OcTargetConfig { get; }

    /// <summary>
    /// Configuration for a revolving / reinvesting collateral pool (optional).
    /// Input only; the reinvestment loop that consumes it is tracked in
    /// graam-flows#49.
    /// </summary>
    ReinvestmentConfig? ReinvestmentConfig { get; }

    /// <summary>
    /// CLO per-level OC/IC coverage tests with interest→principal diversion cure
    /// (optional). Ordered senior→junior; executed inside the INTEREST step by
    /// ComposableStructure. Distinct from <see cref="OcTargetConfig"/>, the
    /// single-level RMBS-style OC turbo.
    /// </summary>
    IList<CoverageLevelConfig>? CoverageCascade { get; }

    /// <summary>
    /// A fee on the residual class's distributions above a hurdle IRR (optional) — see
    /// <see cref="IncentiveFeeConfig" />. Absent, the residual keeps everything, as before.
    /// </summary>
    IncentiveFeeConfig? IncentiveFee { get; }

    /// <summary>
    /// A reinvestment-period interest diversion test (optional) — see
    /// <see cref="InterestDiversionConfig" />. Requires a reinvestment config.
    /// </summary>
    InterestDiversionConfig? InterestDiversion { get; }

    /// <summary>
    /// Expenses paid after the notes' interest and coverage tests rather than at the head of the
    /// waterfall, their unpaid amounts carried (optional; empty pays every expense at the head).
    /// </summary>
    IReadOnlyList<string> ExpensesAfterInterest { get; }

    /// <summary>
    /// Head-of-waterfall expenses whose unpaid amount is paid from principal proceeds ahead of the
    /// notes' principal (optional; empty: an unpaid expense stays unpaid, as before).
    /// </summary>
    IReadOnlyList<string> ExpensesFromPrincipal { get; }

    /// <summary>
    /// After each period's payments, write the notes down by any amount their aggregate balance
    /// stands above the pool's — an indenture's Applied Realized Loss Amount, allocated in the
    /// deal's writedown order (optional; false: only collateral losses write notes down, as before).
    /// </summary>
    bool WriteNotesDownToPool { get; }

    /// <summary>
    /// A loss is realized when the defaulted loan is liquidated, the period its recovery arrives,
    /// not when it defaults: a mortgage trust's Realized Loss, struck on liquidation (optional;
    /// false: a period's loss is what defaulted in it less what was recovered in it, a charge-off
    /// convention, as before). With a recovery lag it decides what the notes lose: read as a
    /// charge-off, the default month takes the gross default and the lagged recovery is paid out
    /// as collections. Set, a loan awaiting liquidation also still counts in the pool the notes
    /// are measured against. With no lag the two are the same.
    /// </summary>
    bool LossesRealizedOnLiquidation { get; }

    /// <summary>
    /// Record a <see cref="CashLedger" /> for the run: what each step took off the running totals
    /// against the cash the classes were paid. A run option, not part of the deal; it changes no
    /// cashflow. False unless asked for.
    /// </summary>
    bool ReportCashLedger { get; }

    /// <summary>
    /// How the WRITEDOWN step sizes its amount (the step's <c>size</c>). <see cref="WritedownSize.PeriodLoss" />
    /// unless stated, as before.
    /// </summary>
    WritedownSize WritedownSize { get; }

    /// <summary>
    /// The EXCESS_TURBO step states a target of zero: it pays the notes principal out of the
    /// interest the steps ahead of it left, until the funded classes are down to the pool. It is
    /// not an OC target, so <see cref="OcTargetConfig" /> stays null and nothing is released.
    /// False unless stated: a turbo step with no OC target pays nothing, as before.
    /// </summary>
    bool ExcessTurboToPool { get; }

    /// <summary>
    /// The deal names a WRITEUP step (graam-harmony#6199 D7): after an overPool WRITEDOWN, the notes
    /// written down earlier are written back up, in the reverse of the write-down, by what the pool stands above
    /// them, up to what each was written down. With it, a zero-target EXCESS_TURBO also pays back
    /// those write-downs out of excess: it pays the notes down to the pool less what is still
    /// written down, and the write-up restores the classes by the same amount. False unless stated.
    /// </summary>
    bool WritesUp { get; }

    /// <summary>
    /// Classes whose unpaid interest is paid from principal proceeds after
    /// <see cref="ExpensesFromPrincipal" />, ahead of the notes' principal, senior first (optional;
    /// empty: unpaid interest is carried to the next Payment Date, as before). A Deferrable Note's
    /// interest capitalized while a senior class is outstanding is principal, not a carried
    /// shortfall, so this pays it only once the class is the most senior outstanding.
    /// </summary>
    IReadOnlyList<string> InterestFromPrincipal { get; }

    /// <summary>
    /// After-interest expenses paid from principal after the notes (optional) — see
    /// <see cref="PrincipalAfterNotesConfig" />.
    /// </summary>
    PrincipalAfterNotesConfig? PrincipalAfterNotes { get; }

    /// <summary>
    /// Classes whose unpaid interest is capitalized into their balance while a Priority Class is
    /// outstanding — see <see cref="DeferrableNoteConfig" />. Empty: none.
    /// </summary>
    IReadOnlyList<DeferrableNoteConfig> DeferrableNotes { get; }

    /// <summary>
    /// Collateral groups paid as accreting pass-throughs — see <see cref="AccretingPassThroughConfig" />.
    /// Empty: none.
    /// </summary>
    IReadOnlyList<AccretingPassThroughConfig> AccretingPassThroughs { get; }

    /// <summary>
    /// Controls interleaving of INTEREST and PRINCIPAL steps.
    /// Standard: all interest then all principal. InterestFirst/PrincipalFirst: lockstep by seniority.
    /// </summary>
    WaterfallOrderEnum WaterfallOrder { get; }
}
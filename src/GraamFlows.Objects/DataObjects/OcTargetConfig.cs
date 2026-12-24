namespace GraamFlows.Objects.DataObjects;

/// <summary>
/// Configuration for OC turbo paydown step.
/// Target OC calculation depends on FormulaType:
/// - "max" (default): MAX(TargetPct * PoolBalance, FloorAmt)
/// - "sum_of": TargetPct * PoolBalance + FloorAmt
/// then at most CapAmt, less SubtractAmt, never below MinimumAmt; TargetPct is StepDown's once its classes are paid.
/// PoolBalance is the balance the OC is measured on (the Adjusted Pool Balance on a YSOC deal), or the pool
/// when TargetPctOfPool is set.
/// </summary>
public record OcTargetConfig
{
    /// <summary>Target OC as percentage of pool balance (e.g., 0.2335 = 23.35%)</summary>
    public double TargetPct { get; init; }

    /// <summary>Floor OC amount in dollars</summary>
    public double FloorAmt { get; init; }

    /// <summary>
    /// Initial pool balance for calculating OC target when UseInitialBalance is true.
    /// If set, OC target = MAX(TargetPct * InitialPoolBalance, FloorAmt) instead of current pool balance.
    /// This matches prospectus language like "10.15% of pool balance as of cut-off date".
    /// </summary>
    public double? InitialPoolBalance { get; init; }

    /// <summary>
    /// When true, use InitialPoolBalance for OC target calculation instead of current pool balance.
    /// Default is false (use current pool balance).
    /// </summary>
    public bool UseInitialBalance => InitialPoolBalance.HasValue && InitialPoolBalance.Value > 0;

    /// <summary>
    /// Formula type for OC target calculation:
    /// - "max" (default): Target OC = MAX(TargetPct * PoolBalance, FloorAmt)
    /// - "sum_of": Target OC = TargetPct * PoolBalance + FloorAmt
    /// </summary>
    public string FormulaType { get; init; } = "max";

    /// <summary>
    /// When true, pre-release excess OC by reducing scheduled principal to notes.
    /// Default is false: all scheduled principal flows to notes per prospectus waterfall,
    /// and OC naturally drifts above target post-turbo.
    /// </summary>
    public bool ReleaseExcessOc { get; init; }

    /// <summary>
    /// When set with <see cref="CutoffPoolBalance"/>: at or below this share of the cutoff pool
    /// (0.10 = 10%) the target OC is the whole pool, so the turbo pays the notes with all the
    /// excess. Deals that stop targeting OC near the end say so ("… the Pool Balance … is less
    /// than or equal to 10% of the Cutoff Date Pool Balance, the lesser of the Note Balance and
    /// all remaining Available Funds").
    /// </summary>
    public double? FullTurboPoolPct { get; init; }

    /// <summary>The cutoff pool balance <see cref="FullTurboPoolPct"/> is a share of.</summary>
    public double? CutoffPoolBalance { get; init; }

    /// <summary>
    /// The deal's yield supplement overcollateralization, or null. With it, the overcollateralization
    /// the turbo builds and the release gives back is the Adjusted Pool Balance (the pool less the
    /// period's YSOC) less the notes, and the target's share of the current pool is a share of the
    /// Adjusted Pool Balance. <see cref="FloorAmt"/> is a dollar amount, so the caller states it on
    /// whichever cutoff balance the document names.
    /// </summary>
    public YsocSchedule? Ysoc { get; init; }

    /// <summary>
    /// Dollars taken off the formula's target, e.g. the reserve account's required amount ("(1)
    /// 14.75% of the Pool Balance; minus (2) the amount required to be on deposit in the reserve
    /// account"). Zero by default.
    /// </summary>
    public double SubtractAmt { get; init; }

    /// <summary>
    /// The most the formula's target is, in dollars ("the lesser of (i) 8.00% of the pool balance ...
    /// and (ii) 4.50% of the initial pool balance"), applied before <see cref="SubtractAmt" />. Null:
    /// no cap.
    /// </summary>
    public double? CapAmt { get; init; }

    /// <summary>
    /// The least the target ever is, in dollars, applied after <see cref="SubtractAmt" /> ("the
    /// greater of (a) the sum of 16.00% of the Pool Balance and 1.00% of the cutoff Pool Balance and
    /// (b) 1.50% of the cutoff Pool Balance"; "will not be allowed to step down ... below 0.50% of
    /// the initial Pool Balance"). Null: no such floor.
    /// </summary>
    public double? MinimumAmt { get; init; }

    /// <summary>
    /// A second <see cref="TargetPct" /> in force on every Payment Date after named classes are paid
    /// in full ("for each payment date on or prior to the payment date on which the Class A-2 notes
    /// are paid in full, 14.00% ... and for each payment date after ..., 13.00%"), or null.
    /// </summary>
    public OcTargetStepDown? StepDown { get; init; }

    /// <summary>
    /// When true, <see cref="TargetPct" /> is a share of the pool, not of the balance the
    /// overcollateralization is measured on. They differ only on a YSOC deal, where the OC is the
    /// Adjusted Pool Balance less the notes and a target that adds a share of the CURRENT POOL
    /// balance to the YSOC ("the sum of (1) the yield supplement overcollateralization amount, plus
    /// (2) 2.00% of the initial adjusted pool balance, plus (3) the excess, if any, of 1.50% of the
    /// current pool balance over 0.25% of the initial adjusted pool balance") takes its share of the
    /// pool before the YSOC is taken off. Default false. A share of the initial balance
    /// (<see cref="UseInitialBalance" />) is unaffected.
    /// </summary>
    public bool TargetPctOfPool { get; init; }

    /// <summary>
    /// Calculate target OC given a pool balance.
    /// </summary>
    public double CalculateTargetOc(double poolBalance) => CalculateTargetOc(poolBalance, poolBalance);

    /// <summary>
    /// Calculate target OC given the pool balance and the balance the overcollateralization is
    /// measured on (<paramref name="ocBase" />: the Adjusted Pool Balance on a YSOC deal, else the
    /// pool). The full-turbo threshold reads the pool, as the documents state it.
    /// </summary>
    public double CalculateTargetOc(double poolBalance, double ocBase) =>
        CalculateTargetOc(poolBalance, ocBase, steppedDown: false);

    /// <summary>
    /// The target OC on a Payment Date: <paramref name="steppedDown" /> says whether every class
    /// <see cref="StepDown" /> names was paid in full on an earlier Payment Date, or the period is
    /// after its <see cref="OcTargetStepDown.AfterDate" />.
    /// </summary>
    public double CalculateTargetOc(double poolBalance, double ocBase, bool steppedDown)
    {
        if (FullTurboPoolPct is > 0 && CutoffPoolBalance is > 0
            && poolBalance <= FullTurboPoolPct.Value * CutoffPoolBalance.Value)
            return ocBase;

        var targetPoolBalance = UseInitialBalance ? InitialPoolBalance!.Value
            : TargetPctOfPool ? poolBalance
            : ocBase;
        var pct = steppedDown && StepDown != null ? StepDown.TargetPct : TargetPct;

        var target = FormulaType?.ToLowerInvariant() switch
        {
            "sum_of" => pct * targetPoolBalance + FloorAmt,
            _ => Math.Max(pct * targetPoolBalance, FloorAmt)
        };
        if (CapAmt.HasValue)
            target = Math.Min(target, CapAmt.Value);
        if (SubtractAmt > 0)
            target = Math.Max(target - SubtractAmt, 0);
        return MinimumAmt.HasValue ? Math.Max(target, MinimumAmt.Value) : target;
    }
}

/// <summary>
/// The target share in force once every one of <see cref="Classes" /> is paid in full, or, when
/// <see cref="AfterDate" /> is set, for every period whose collateral is dated after it (a share
/// "during the revolving period" and another "during the amortization period"). One or the other.
/// The share may be higher or lower than the one it replaces.
/// </summary>
public record OcTargetStepDown
{
    public IReadOnlyList<string> Classes { get; init; } = Array.Empty<string>();
    public double TargetPct { get; init; }

    /// <summary>
    /// When set, the share applies to periods whose collateral cash-flow date is after this date,
    /// and <see cref="Classes" /> is empty.
    /// </summary>
    public DateTime? AfterDate { get; init; }
}

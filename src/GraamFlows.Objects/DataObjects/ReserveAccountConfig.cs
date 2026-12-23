namespace GraamFlows.Objects.DataObjects;

/// <summary>
/// Configuration for reserve account funding and target calculation.
/// Target = TargetPct * CutoffPoolBalance (or the current pool), TargetPct being StepDown's once the
/// pool is low enough, at least FloorAmt, then capped at note balance if CapAtNoteBalance is true.
/// </summary>
public record ReserveAccountConfig
{
    /// <summary>Target reserve as percentage of cutoff pool balance (e.g., 0.01 = 1.00%)</summary>
    public double TargetPct { get; init; }

    /// <summary>Base for target calculation: "CutoffPoolBalance" or "CurrentPoolBalance"</summary>
    public string TargetBase { get; init; } = "CutoffPoolBalance";

    /// <summary>Pool balance as of cutoff date (used when TargetBase is CutoffPoolBalance)</summary>
    public double CutoffPoolBalance { get; init; }

    /// <summary>If true, reserve balance cannot exceed aggregate note principal</summary>
    public bool CapAtNoteBalance { get; init; } = true;

    /// <summary>
    /// The least the target is, in dollars, before the cap at the notes ("the greater of 1.50% of the
    /// pool balance ... and 0.50% of the initial pool balance"). Null: no floor.
    /// </summary>
    public double? FloorAmt { get; init; }

    /// <summary>
    /// A second share in force on a Payment Date when the measured balance (the Adjusted Pool Balance
    /// on a YSOC deal, else the pool) is at or below a share of <see cref="CutoffPoolBalance" />, or
    /// null.
    /// </summary>
    public ReserveStepDown? StepDown { get; init; }

    /// <summary>Calculate target reserve amount</summary>
    public double CalculateTarget(double currentPoolBalance) => CalculateTarget(currentPoolBalance, currentPoolBalance);

    /// <summary>
    /// The target before the cap at the notes. <paramref name="measuredBalance" /> is the balance the
    /// step-down's test reads: the Adjusted Pool Balance on a YSOC deal, else the pool.
    /// </summary>
    public double CalculateTarget(double currentPoolBalance, double measuredBalance)
    {
        var baseBalance = TargetBase == "CurrentPoolBalance" ? currentPoolBalance : CutoffPoolBalance;
        var pct = StepDown != null && measuredBalance <= StepDown.PoolPctAtOrBelow * CutoffPoolBalance
            ? StepDown.TargetPct
            : TargetPct;
        var target = pct * baseBalance;
        return FloorAmt.HasValue ? Math.Max(target, FloorAmt.Value) : target;
    }

    /// <summary>
    /// Calculate effective target (applying note balance cap if configured). With the notes
    /// retired there is nothing left to reserve against, capped or not: the account releases,
    /// and an uncapped target does not go on holding cash from the residual.
    /// </summary>
    public double CalculateEffectiveTarget(double currentPoolBalance, double noteBalance) =>
        CalculateEffectiveTarget(currentPoolBalance, noteBalance, currentPoolBalance);

    /// <summary>
    /// <see cref="CalculateEffectiveTarget(double, double)" /> with the balance the step-down's test
    /// reads (<paramref name="measuredBalance" />).
    /// </summary>
    public double CalculateEffectiveTarget(double currentPoolBalance, double noteBalance, double measuredBalance)
    {
        if (noteBalance < 0.01)
            return 0;
        var target = CalculateTarget(currentPoolBalance, measuredBalance);
        return CapAtNoteBalance ? Math.Min(target, noteBalance) : target;
    }
}

/// <summary>
/// The reserve's second share: in force on a Payment Date when the measured balance is at or below
/// <see cref="PoolPctAtOrBelow" /> of the cutoff balance (0.5 = 50%).
/// </summary>
public record ReserveStepDown
{
    public double PoolPctAtOrBelow { get; init; }
    public double TargetPct { get; init; }
}

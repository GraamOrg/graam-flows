using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.Objects.DataObjects;

/// <summary>
///     Deal-level configuration for a revolving / reinvesting collateral pool.
///     During the reinvestment window, eligible principal proceeds buy new
///     collateral (from <see cref="Templates" />) up to a plain balance target
///     (reinvest amount = MAX(0, target − poolBalance)), less a
///     <see cref="Holdback" />. This object is input only; the reinvestment loop
///     that consumes it is tracked separately (graam-flows#49).
/// </summary>
public record ReinvestmentConfig
{
    /// <summary>
    ///     End of the reinvestment window. After this date, principal proceeds
    ///     flow through as normal paydown. Required.
    /// </summary>
    public DateTime ReinvestEndDate { get; init; }

    /// <summary>
    ///     Optional start of the reinvestment window. When null, reinvestment is
    ///     active from the projection start.
    /// </summary>
    public DateTime? ReinvestStartDate { get; init; }

    /// <summary>
    ///     Plain balance target the pool is reinvested up to
    ///     (reinvest amount = MAX(0, target − poolBalance)). Used when
    ///     <see cref="TargetSchedule" /> is null.
    /// </summary>
    public double Target { get; init; }

    /// <summary>
    ///     Optional per-period balance target (index 0 = first projection
    ///     period). Values clamp to the last entry past the end of the list. When
    ///     non-empty it overrides the scalar <see cref="Target" />.
    /// </summary>
    public IReadOnlyList<double>? TargetSchedule { get; init; }

    /// <summary>
    ///     Reinvest every eligible proceed (less <see cref="Holdback" />) with no balance target.
    ///     Default false: purchases are sized by the target gap, as before.
    ///
    ///     A target sizes purchases as MAX(0, target − poolBalance) of CASH. Bought below par,
    ///     that cash buys more face than the gap, the pool overshoots, and the next period's
    ///     proceeds beyond the (now smaller) gap pass through as paydown — so a pool held "at
    ///     par" pays the purchase discount to the notes every period. A transaction whose
    ///     documents set a par level only as a FLOOR on trading (the pool after a purchase must
    ///     be at or above it) reinvests everything, and its pool accretes above that level.
    ///     This expresses that; a cap expresses the other.
    ///
    ///     When set it WINS over <see cref="Target" /> / <see cref="TargetSchedule" />, which are
    ///     then not used. Deliberately not refused: a caller can send a target alongside it as the
    ///     fallback an engine predating this flag will apply (it ignores the unknown field), and
    ///     read which one ran off <see cref="ReinvestmentPurchase.TargetBalance" /> — null here.
    /// </summary>
    public bool ReinvestAllEligibleProceeds { get; init; }

    /// <summary>
    /// During the reinvestment period, buy only on the deal's Payment Dates, with the eligible
    /// proceeds collected since the last one ("no intra-period reinvestment"). A managed pool's
    /// collections sit in the collection account until the Payment Date; buying each month instead
    /// starts the bought collateral earning up to a period early and — the material effect — makes
    /// it mature mid-period years later, so interest in the amortisation years is short by the part
    /// of each period after a maturity. The post-reinvestment window keeps buying monthly. Needs the
    /// deal's calendar (<c>CfCore.BuildReinvestment(isPaymentDate:)</c>). False keeps monthly buying.
    /// </summary>
    public bool ReinvestOnPaymentDatesOnly { get; init; }

    /// <summary>
    ///     Fraction of eligible proceeds released instead of reinvested (0 =
    ///     reinvest everything, 1 = release everything). Default 0.
    /// </summary>
    public double Holdback { get; init; }

    /// <summary>
    ///     Which collateral cashflows are eligible to be reinvested. Defaults to
    ///     scheduled principal + prepayments.
    /// </summary>
    public EligibleProceeds EligibleProceeds { get; init; }
        = EligibleProceeds.ScheduledPrincipal | EligibleProceeds.Prepayments;

    /// <summary>
    ///     Optional end of a SECOND, narrower reinvestment window that runs on from
    ///     <see cref="ReinvestEndDate" />. Null (the default) means reinvestment stops at the
    ///     reinvestment end date, which is the pre-existing behaviour.
    ///
    ///     A CLO indenture commonly keeps reinvesting after the Reinvestment Period ends, but
    ///     only out of UNSCHEDULED proceeds — typically defined as some percentage of principal
    ///     from prepayments and credit-risk sales, with scheduled amortisation excluded and
    ///     passed through as paydown instead. Modelling that as a longer single window
    ///     overstates the pool, because it also reinvests scheduled principal; modelling it as
    ///     no window at all understates liability interest and WAL. Both errors are silent.
    /// </summary>
    public DateTime? PostReinvestmentEndDate { get; init; }

    /// <summary>
    ///     Which proceeds are eligible in the post-reinvestment window. Defaults to unscheduled
    ///     principal and recoveries — scheduled amortisation is deliberately NOT included,
    ///     because that is the distinction the second window exists to draw.
    /// </summary>
    public EligibleProceeds PostReinvestmentEligibleProceeds { get; init; }
        = EligibleProceeds.Prepayments | EligibleProceeds.Recoveries;

    /// <summary>
    ///     Reinvestment asset templates. Eligible proceeds are split across them
    ///     by <see cref="ReinvestTemplate.AllocationPct" />.
    /// </summary>
    public IReadOnlyList<ReinvestTemplate> Templates { get; init; } = Array.Empty<ReinvestTemplate>();

    /// <summary>
    ///     Last date on which any reinvestment can occur — the post-reinvestment end when one is
    ///     configured, else the reinvestment end. Single source of truth for the loop bound and
    ///     the projection horizon, so the two cannot disagree.
    /// </summary>
    public DateTime EffectiveEndDate =>
        PostReinvestmentEndDate is { } d && d > ReinvestEndDate ? d : ReinvestEndDate;

    /// <summary>Proceeds eligible on <paramref name="date" />, by which window it falls in.</summary>
    public EligibleProceeds EligibleOn(DateTime date) =>
        date <= ReinvestEndDate ? EligibleProceeds : PostReinvestmentEligibleProceeds;

    /// <summary>Balance target for a given zero-based projection period.</summary>
    public double TargetAt(int period)
    {
        if (TargetSchedule is { Count: > 0 })
        {
            var i = period < 0 ? 0
                : period >= TargetSchedule.Count ? TargetSchedule.Count - 1
                : period;
            return TargetSchedule[i];
        }

        return Target;
    }

    /// <summary>
    ///     The balance cap on purchases for a zero-based projection period, or null when
    ///     <see cref="ReinvestAllEligibleProceeds" /> leaves purchases uncapped.
    /// </summary>
    public double? CapAt(int period) => ReinvestAllEligibleProceeds ? null : TargetAt(period);

    /// <summary>True when the given date is inside the reinvestment window.</summary>
    public bool IsInWindow(DateTime date)
    {
        if (ReinvestStartDate.HasValue && date < ReinvestStartDate.Value)
            return false;
        return date <= ReinvestEndDate;
    }

    /// <summary>
    ///     Validate the config, throwing <see cref="InvalidOperationException" />
    ///     on the first problem found. Mirrors the throw-based input validation
    ///     used elsewhere in the build path.
    /// </summary>
    public void Validate(string dealName)
    {
        var ctx = string.IsNullOrEmpty(dealName) ? "Reinvestment" : $"Deal {dealName}: reinvestment";

        if (ReinvestEndDate == default)
            throw new InvalidOperationException($"{ctx} requires a reinvestEndDate");
        if (ReinvestStartDate.HasValue && ReinvestStartDate.Value > ReinvestEndDate)
            throw new InvalidOperationException($"{ctx} reinvestStartDate must be on or before reinvestEndDate");
        if (PostReinvestmentEndDate.HasValue && PostReinvestmentEndDate.Value < ReinvestEndDate)
            throw new InvalidOperationException(
                $"{ctx} postReinvestmentEndDate must be on or after reinvestEndDate");
        if (Holdback < 0 || Holdback > 1)
            throw new InvalidOperationException($"{ctx} holdback must be in [0, 1] (got {Holdback})");
        if (Templates.Count == 0)
            throw new InvalidOperationException($"{ctx} requires at least one template");

        var allocSum = 0.0;
        foreach (var t in Templates)
        {
            if (t.AllocationPct < 0)
                throw new InvalidOperationException($"{ctx} template allocationPct must be non-negative");
            if (t.AgeMonths < 0 || (t.AgeMonths > 0 && t.AgeMonths >= t.TermMonths))
                throw new InvalidOperationException(
                    $"{ctx} template ageMonths must be at least 0 and less than termMonths (got {t.AgeMonths} of {t.TermMonths})");
            allocSum += t.AllocationPct;
        }

        if (Math.Abs(allocSum - 100.0) > 0.01)
            throw new InvalidOperationException(
                $"{ctx} template allocationPct must sum to 100 (got {allocSum:0.##})");
    }
}

using GraamFlows.Objects.Util;
using GraamFlows.Util;

namespace GraamFlows.Waterfall.Structures;

/// <summary>
///     A share that follows class balances: the class's balance over the sum of the named classes'
///     ("a fraction, the numerator of which is the Class Principal Balance of such Class ... and the
///     denominator of which is the aggregate of the Class Principal Balances of Classes ...").
/// </summary>
/// <param name="Of">
///     The classes of the numerator: the paid class, or those an interest-only class is paid by the balances
///     of ("the numerator of which is the Class Principal Balance of Class BA", paid to its strip XA).
/// </param>
/// <param name="Classes">The classes of the denominator. Those of the numerator are among them.</param>
/// <param name="AfterPayments">
///     True: balances after everything the date pays, a redemption included. False: as the date opened.
/// </param>
public record PrepaymentPenaltyRatio(IReadOnlyList<DynamicClass> Of, IReadOnlyList<DynamicClass> Classes,
    bool AfterPayments);

/// <summary>One class's share of the collateral's prepayment penalties.</summary>
public class PrepaymentPenaltyShare
{
    public PrepaymentPenaltyShare(DynamicClass target, double pct)
    {
        Target = target;
        Pct = pct;
    }

    public DynamicClass Target { get; }

    /// <summary>The share in percent, or, with a <see cref="Ratio" />, the percent the ratio is multiplied by.</summary>
    public double Pct { get; }

    public PrepaymentPenaltyRatio? Ratio { get; init; }

    /// <summary>The last Distribution Date the share is paid on, counted from the class's first. Null: no limit.</summary>
    public int? ThroughPeriod { get; init; }

    /// <summary>Takes whatever the other shares leave ("any remaining Prepayment Penalties to Class IO").</summary>
    public bool Remaining { get; init; }

    public PrepaymentPenaltyShare Through(int period) => new(Target, Pct)
        { Ratio = Ratio, Remaining = Remaining, ThroughPeriod = period };
}

/// <summary>
///     Where a deal pays the prepayment penalties its collateral collects
///     (<see cref="GraamFlows.Objects.DataObjects.PeriodCashflows.PrepaymentPenalty" />): each named
///     class its share, paid as interest by the PREPAYMENT_PENALTY step ("pay 100% of any
///     Prepayment Penalties ... to Class IO"). The shares total 100%, or one class takes what the
///     others leave (<see cref="PrepaymentPenaltyShare.Remaining" />).
///
///     Not an <see cref="IPayable" />. A payable pays interest up to what a class is due, and a
///     penalty is due to no class: an interest-only class's coupon is its notional times its
///     rate, and a penalty paid through it would be capped there and mostly dropped. The step
///     pays each share whole.
/// </summary>
public class PrepaymentPenaltyAllocation
{
    /// <summary>How far the shares may total from 100% (rounding in a stated split).</summary>
    public const double TotalTolerancePct = 1e-6;

    /// <summary>
    ///     How far ratios that cover a denominator may total from 100% on a date: a class under
    ///     <see cref="Retired" /> is paid nothing, and is still in the denominator.
    /// </summary>
    private const double RatioTolerancePct = 1e-3;

    /// <summary>A balance under half a cent is a retired class's.</summary>
    private const double Retired = 0.005;

    public PrepaymentPenaltyAllocation(IList<PrepaymentPenaltyShare> shares)
    {
        Shares = shares;
    }

    public IList<PrepaymentPenaltyShare> Shares { get; }

    /// <summary>
    ///     A share reads balances after the date's payments, so the penalties are paid once every step,
    ///     and any redemption, has run. They are cash of their own: paying them last changes no other amount.
    /// </summary>
    public bool PaidAfterPayments => Shares.Any(s => s.Ratio is { AfterPayments: true });

    /// <summary>
    ///     The balances the shares read as the date opened, or null when none does: those of the ratios
    ///     taken before payments, and of the classes whose fixed share ends when they retire. A class
    ///     another group has already paid on the date is read as it stood before that.
    /// </summary>
    public IReadOnlyDictionary<DynamicClass, double>? OpeningBalances(DateTime cashflowDate)
    {
        var classes = Shares.Where(s => s.Ratio is { AfterPayments: false }).SelectMany(s => s.Ratio!.Classes)
            .Concat(Shares.Where(EndsAtRetirement).Select(s => s.Target)).Distinct().ToList();
        return classes.Count == 0 ? null : classes.ToDictionary(c => c, c => c.BeginBalanceAt(cashflowDate));
    }

    /// <summary>
    ///     A fixed share beside a class taking what remains is paid "to the extent such Class is
    ///     outstanding": while the class opens the date with a balance, so the date it retires on is paid.
    ///     Not a class with no principal balance of its own (an interest-only class), and not shares that
    ///     total 100% by themselves: no class would take a retired class's part.
    /// </summary>
    private bool EndsAtRetirement(PrepaymentPenaltyShare share) =>
        share.Ratio == null && !share.Remaining && Shares.Any(s => s.Remaining) &&
        share.Target.DynamicGroup.HasOwnPrincipal(share.Target);

    /// <summary>
    ///     Whether the shares are, between them, one denominator's every class once over it, at 100% and on
    ///     balances before payments: they total 100% on every date any of those classes is outstanding.
    /// </summary>
    public static bool RatiosCoverAll(IReadOnlyCollection<PrepaymentPenaltyShare> shares)
    {
        if (shares.Any(s => s.Ratio is not { AfterPayments: false } || s.Pct != 100 || s.ThroughPeriod != null))
            return false;
        var denominator = shares.First().Ratio!.Classes.ToHashSet();
        var numerators = shares.SelectMany(s => s.Ratio!.Of).ToList();
        return shares.All(s => denominator.SetEquals(s.Ratio!.Classes)) &&
               numerators.Count == denominator.Count && denominator.SetEquals(numerators);
    }

    /// <summary>
    ///     Each class's percent of the penalties on a date. With a class taking what remains, the other
    ///     shares are met in the order stated, each from what the ones before it left, so the total is
    ///     always 100%.
    /// </summary>
    public IEnumerable<(DynamicClass Target, double Pct)> Split(DateTime cashflowDate,
        IReadOnlyDictionary<DynamicClass, double>? openingBalances)
    {
        var remaining = Shares.FirstOrDefault(s => s.Remaining);
        if (remaining == null)
        {
            if (Shares.All(s => s.Ratio == null))
                return Shares.Select(s => (s.Target, s.Pct));
            var ratios = Shares.Select(s => (s.Target, Pct: PctOn(s, cashflowDate, openingBalances))).ToList();
            var total = ratios.Sum(s => s.Pct);
            if (Math.Abs(total - 100.0) > RatioTolerancePct)
                throw new DealModelingException(Shares[0].Target.DynamicGroup.Deal.DealName,
                    $"The prepayment penalties collected on {cashflowDate:yyyy-MM-dd} are allocated by the balances of " +
                    $"classes that are all retired, and no class takes the remainder: {total}% of them would be paid.");
            return ratios.Where(s => s.Pct > 0);
        }

        var left = 100.0;
        var split = new List<(DynamicClass, double)>();
        foreach (var share in Shares.Where(s => !s.Remaining))
        {
            var pct = Math.Min(PctOn(share, cashflowDate, openingBalances), left);
            left -= pct;
            if (pct > 0)
                split.Add((share.Target, pct));
        }

        if (left > 0)
            split.Add((remaining.Target, left));
        return split;
    }

    private double PctOn(PrepaymentPenaltyShare share, DateTime cashflowDate,
        IReadOnlyDictionary<DynamicClass, double>? openingBalances)
    {
        if (share.ThroughPeriod is { } last)
        {
            var tranche = share.Target.DynamicTranches[0].Tranche;
            var period = PayCalendar.PeriodNumber(cashflowDate, tranche.FirstPayDate, tranche.PayFrequency);
            if (period < 1 || period > last)
                return 0;
        }

        if (share.Ratio is not { } ratio)
            return EndsAtRetirement(share) && openingBalances![share.Target] < Retired ? 0 : share.Pct;
        double Balance(DynamicClass c) => ratio.AfterPayments ? c.Balance : openingBalances![c];
        var own = ratio.Of.Sum(c => Math.Max(Balance(c), 0));
        // Its classes are among the denominator's, so a balance of their own is never over zero.
        return own < Retired ? 0 : share.Pct * own / ratio.Classes.Sum(c => Math.Max(Balance(c), 0));
    }
}

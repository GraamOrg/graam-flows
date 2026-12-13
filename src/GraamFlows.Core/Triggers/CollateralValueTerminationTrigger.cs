using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Util;
using GraamFlows.Waterfall;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.Triggers;

public class CollateralValueTerminationTrigger : Trigger
{
    public CollateralValueTerminationTrigger(IDeal deal, IDealTrigger trigger, IAssumptionMill assumps) : base(deal,
        trigger, assumps)
    {
        SetParams();
        Redemption = RedemptionInterestParser.Parse(trigger);
        Basis = CallBasisParser.Parse(trigger);
        if (Basis == CallBasis.Notes && TriggerExtensions.IsDealWide(trigger))
            // Each group runs its Payment Date in turn, so a group testing every group's notes
            // after its own principal would read the groups after it before they had paid.
            throw new DealModelingException(trigger.DealName,
                $"Trigger {trigger.TriggerName}: a clean-up call on the notes of every group (group \"0\", " +
                "callBasis Notes) is not modelled; state it on the group whose notes it reads");
    }

    /// <summary>What the threshold measures: the collateral, or the notes (<see cref="CallBasis" />).</summary>
    public CallBasis Basis { get; }

    /// <summary>What this call's Redemption Price pays beyond par and the Payment Date's interest.</summary>
    public RedemptionInterest Redemption { get; }

    public double CollateralValueTriggerParam { get; private set; }

    public override TriggerValue TestTrigger(DynamicGroup group, DateTime cashflowDate, PeriodCashflows periodCf)
    {
        // check trigger: the group's collateral, or the deal's when the call is the whole deal's
        // (group "0", graam-flows#228) — every group's collateral this date against the deal's at
        // issuance, so every group tests the same number and all are called on one Payment Date.
        var currFactor = Basis == CallBasis.Notes
            ? NoteFactor(group)
            : TriggerExtensions.IsDealWide(DealTrigger)
                ? group.DealCollatBalance / DealBalanceAtIssuance(group)
                : periodCf.Balance / group.BalanceAtIssuance;
        var isTriggered = Below(currFactor, CollateralValueTriggerParam);
        if (!isTriggered)
            return null;

        var adjCfDate = cashflowDate;
        var anyTran = group.DynamicClasses.SelectMany(dc => dc.DynamicTranches).FirstOrDefault();
        if (anyTran != null)
            adjCfDate = anyTran.AdjustedCashflowDate(cashflowDate);

        if (adjCfDate < group.EarliestTerminationDate)
            group.EarliestTerminationDate = adjCfDate;

        var triggerForecast = Assumps.GetTriggerForecast(DealTrigger.TriggerName, group.GroupNum);
        if (triggerForecast == null && !DealTrigger.IsMandatory)
            return null;

        if (DealTrigger.IsMandatory || (triggerForecast != null && triggerForecast.AlwaysTrigger))
            return new TriggerValue(TriggerName, new TerminationTriggerExecuter(Redemption));

        if (triggerForecast == null)
            return null;

        if (triggerForecast.HasCustomParam && double.TryParse(triggerForecast.CustomParam, out var customTriggerParam))
            if (Below(currFactor, customTriggerParam))
                return new TriggerValue(TriggerName, new TerminationTriggerExecuter(Redemption));
        return null;
    }

    /// <summary>
    ///     Whether the balance has reached the threshold. The notes' call is stated as "10% or less"
    ///     ("less than or equal to 5%"), so it is reached AT the threshold; the collateral's keeps the
    ///     strict test it has always had.
    /// </summary>
    private bool Below(double factor, double threshold) =>
        Basis == CallBasis.Notes ? factor <= threshold + 1e-12 : factor < threshold;

    /// <summary>
    ///     The group's notes now, against the notes at issuance. Read when the trigger is tested: before
    ///     the Payment Date's waterfall that is the notes after the PREVIOUS Payment Date, and the
    ///     composable waterfall tests a notes call again once this Payment Date's principal is paid
    ///     (<see cref="IsNotesCall" />).
    /// </summary>
    public static double NoteFactor(DynamicGroup group)
    {
        var notes = Notes(group).ToList();
        var atIssuance = notes.Sum(dt => dt.Tranche.OriginalBalance);
        return atIssuance > 0 ? notes.Sum(dt => Math.Max(0, dt.Balance)) / atIssuance : 0;
    }

    /// <summary>
    ///     The notes: every tranche paid principal and interest (or principal only) that is not a
    ///     certificate, a residual, an excess-interest strip, a reserve or an exchangeable view. A
    ///     principal-and-interest tranche with no coupon is the certificate whatever it is called.
    /// </summary>
    private static IEnumerable<DynamicTranche> Notes(DynamicGroup group) =>
        group.DynamicClasses
            .Where(dc => !dc.Tranche.IsPseudo && dc.DealStructure != null &&
                         dc.DealStructure.PayFromEnum != PayFromEnum.Exchange && !dc.IsExchangable())
            .SelectMany(dc => dc.DynamicTranches)
            .Where(dt => IsNote(dt.Tranche));

    private static bool IsNote(ITranche tranche) =>
        tranche.TrancheTypeEnum is not (TrancheTypeEnum.Exchanged or TrancheTypeEnum.Certificate
            or TrancheTypeEnum.CapFundsReserve or TrancheTypeEnum.OfferedCapFundsReserve
            or TrancheTypeEnum.ResidualInterest) &&
        tranche.CashflowTypeEnum is CashflowType.PrincipalAndInterest or CashflowType.PrincipalOnly &&
        tranche.CouponTypeEnum is not (CouponType.Residual or CouponType.ExcessInterest) &&
        !(tranche.CouponTypeEnum == CouponType.None && tranche.CashflowTypeEnum == CashflowType.PrincipalAndInterest);

    /// <summary>A clean-up call stated on the notes, which the waterfall tests after the Payment Date's principal.</summary>
    public static bool IsNotesCall(ITrigger trigger) =>
        trigger is CollateralValueTerminationTrigger { Basis: CallBasis.Notes };

    /// <summary>
    ///     The deal's collateral at issuance: the deal's stated balance, else every group's loans'.
    ///     Not a group's <see cref="DynamicGroup.BalanceAtIssuance" />: a group's stated
    ///     <c>issue_bal</c> is its own pool.
    /// </summary>
    private static double DealBalanceAtIssuance(DynamicGroup group) =>
        group.Deal.BalanceAtIssuance > 0
            ? group.Deal.BalanceAtIssuance
            : group.Deal.Assets.Sum(asset => asset.BalanceAtIssuance);

    private void SetParams()
    {
        if (!double.TryParse(DealTrigger.TriggerParam, out var param))
            throw new DealModelingException(DealTrigger.DealName,
                $"{DealTrigger.TriggerParam} is not valid for CollateralValueTerminationTrigger");
        CollateralValueTriggerParam = param * .01;
    }
}
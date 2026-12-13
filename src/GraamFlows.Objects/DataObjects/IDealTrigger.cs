namespace GraamFlows.Objects.DataObjects;

public interface IDealTrigger
{
    string DealName { get; }
    string TriggerName { get; }
    string TriggerType { get; }
    bool IsMandatory { get; }
    string TriggerParam { get; }
    string TriggerParam2 { get; }
    string GroupNum { get; }
    string PossibleValues { get; }
    string TriggerFormula { get; }

    /// <summary>
    ///     What a call's Redemption Price pays beyond par and the Payment Date's regular interest:
    ///     <c>None</c> (null/empty) or <c>ToPaymentDate</c> — see <see cref="RedemptionInterest" />.
    ///     Read only by the termination triggers.
    /// </summary>
    string RedemptionInterest { get; }

    /// <summary>
    ///     What a clean-up call (COLLATERAL_VALUE) measures against its threshold: <c>Collateral</c>
    ///     (null/empty — the pool's balance against the pool at issuance) or <c>Notes</c> (the notes'
    ///     balance after the Payment Date's principal, against the notes at issuance) — see
    ///     <c>GraamFlows.Triggers.CallBasis</c>. Read only by the clean-up trigger.
    /// </summary>
    string CallBasis { get; }
}
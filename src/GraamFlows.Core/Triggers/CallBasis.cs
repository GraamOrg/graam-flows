using GraamFlows.Objects.DataObjects;
using GraamFlows.Util;

namespace GraamFlows.Triggers;

/// <summary>
///     What a clean-up call (<c>COLLATERAL_VALUE</c>) measures against its threshold.
///
///     Most deals state the call on the collateral: "the Pool Balance is less than or equal to 10% of
///     the Cut-off Date Pool Balance". Many auto lease and auto loan deals state it on the notes
///     instead: "on any payment date on which the aggregate principal amount of the notes is 10% or
///     less of the initial principal amount of the notes". The two are different calls. A deal
///     overcollateralized by 15% reaches 10% of its notes long after its pool reaches 10% of the pool,
///     so its last classes run months past the date a pool-factor call would end them.
/// </summary>
public enum CallBasis
{
    /// <summary>The group's collateral against its collateral at issuance (the default).</summary>
    Collateral,

    /// <summary>
    ///     The notes' balance after the Payment Date's principal, against the notes' balance at
    ///     issuance. The notes are the classes paid principal and interest: not a certificate or
    ///     residual (no coupon), not an excess-interest strip, not an interest-only notional, not an
    ///     exchangeable view.
    ///
    ///     "After the Payment Date's principal" is the earliest Payment Date any of these documents
    ///     allows: "if the principal amount of the notes on that payment date will be 10% or less",
    ///     "after giving effect to all principal payments made on such Payment Date", "either before
    ///     or after giving effect to any payment of principal required to be made on such payment
    ///     date". The call is tested when the Payment Date's waterfall has run, and the notes are then
    ///     redeemed out of what is left.
    /// </summary>
    Notes
}

public static class CallBasisParser
{
    /// <summary>
    ///     The trigger's <see cref="IDealTrigger.CallBasis" />. Absent is <c>Collateral</c>; a value the
    ///     engine does not know is refused rather than read as <c>Collateral</c>, so a misspelling
    ///     cannot silently move the call.
    /// </summary>
    public static CallBasis Parse(IDealTrigger trigger)
    {
        var raw = trigger.CallBasis;
        if (string.IsNullOrWhiteSpace(raw))
            return CallBasis.Collateral;
        if (Enum.TryParse<CallBasis>(raw.Trim(), true, out var value) &&
            Enum.IsDefined(typeof(CallBasis), value))
            return value;
        throw new DealModelingException(trigger.DealName,
            $"Trigger {trigger.TriggerName}: callBasis '{raw}' is not one of Collateral, Notes");
    }
}

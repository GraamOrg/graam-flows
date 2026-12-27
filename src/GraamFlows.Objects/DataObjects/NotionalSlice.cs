namespace GraamFlows.Objects.DataObjects;

/// <summary>
///     A notional on a dollar band of one group's or subgroup's collateral balance, or of classes' balances together: "the first $43,135,741 of
///     the Subgroup 5A Trust Assets" is the band from the balance less $43,135,741 up to the balance (it is paid
///     first), "the last $18,486,746" the band from 0 to $18,486,746, "the second $2,739,000" the band below the
///     first. After each period the notional is its weight times the part of the collateral's balance in the
///     band: clamp(balance - From, 0, To - From).
/// </summary>
public record NotionalSlice(double From, double To);

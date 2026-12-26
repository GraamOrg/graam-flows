namespace GraamFlows.Objects.DataObjects;

/// <summary>
///     A collateral group paid as an accreting pass-through (a Ginnie Mae HECM MBS group, graam-flows#208).
///     Its collateral pays only one amount each period, its cash (principal and accrued interest), and
///     accretes the rest of the interest it accrues. Each Distribution Date:
///     <list type="number">
///         <item>Interest: each principal-bearing class's Interest Accrual Amount (its balance at its own
///             coupon), and the interest-only class's (the collateral's accrued interest less the
///             principal-bearing classes', over their balance plus the IO's Deferred Interest Amount, times
///             its notional, the collateral balance), paid together pro rata on those amounts. A
///             principal-bearing class's unpaid amount is added to its principal; the IO's is added to its
///             Deferred Interest Amount.</item>
///         <item>Principal: what is left, times the principal-bearing balance over that balance plus the
///             Deferred Interest Amount, pro rata on their balances.</item>
///         <item>The IO's Deferred Interest Amount, from what is left.</item>
///     </list>
///     The principal-bearing balance plus the Deferred Interest Amount is the collateral balance, every period.
/// </summary>
public record AccretingPassThroughConfig
{
    /// <summary>The collateral group ("1" for the waterfall's own steps).</summary>
    public string GroupNum { get; init; } = "1";

    /// <summary>The principal-bearing classes, paid pro rata.</summary>
    public IReadOnlyList<string> PrincipalClasses { get; init; } = Array.Empty<string>();

    /// <summary>
    ///     With no IO, the order the group's cash pays its classes, when its document states one: each entry
    ///     pays its classes' Interest Accrual Amounts (pro rata on them; the unpaid part accretes) or their
    ///     principal (pro rata on their balances, until retired), from what is left. Null: the steps above.
    /// </summary>
    public IReadOnlyList<AccretingPay>? PayOrder { get; init; }

    /// <summary>
    ///     The interest-only class, its notional the collateral balance (less the <see cref="SubordinateClasses" />);
    ///     null when none.
    /// </summary>
    public string? IoClass { get; init; }

    /// <summary>
    ///     Principal-bearing classes paid only after the principal classes and the IO's Deferred Interest Amount, in
    ///     this order, each its Interest Accrual Amount (the unpaid part accretes) and then its principal until
    ///     retired. The IO's notional is then the principal classes' balance plus its Deferred Interest Amount, not
    ///     the whole collateral balance, and its interest is what neither they nor these classes accrue.
    /// </summary>
    public IReadOnlyList<string> SubordinateClasses { get; init; } = Array.Empty<string>();

    /// <summary>
    ///     The subordinate classes' Interest Accrual Amounts are paid with the principal classes' and the IO's, pro
    ///     rata on them all, and only their principal is paid last.
    /// </summary>
    public bool SubordinateInterestWithSenior { get; init; }

    /// <summary>The IO's Deferred Interest Amount at closing (0 for a new group; a re-REMIC states it).</summary>
    public double IoDeferredInterestAtClosing { get; init; }
}

/// <summary>One entry of <see cref="AccretingPassThroughConfig.PayOrder" />: interest or principal to its classes.</summary>
public record AccretingPay(bool Interest, IReadOnlyList<string> Classes);

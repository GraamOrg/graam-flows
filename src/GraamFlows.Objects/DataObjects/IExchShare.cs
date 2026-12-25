namespace GraamFlows.Objects.DataObjects;

public interface IExchShare
{
    string DealName { get; }
    string ClassGroupName { get; }
    string TrancheName { get; }
    double Quantity { get; }

    /// <summary>
    ///     How the class shares in its component's prepayment penalties: one of
    ///     <see cref="ExchangePenalties" />, or null, as the component's interest is shared.
    /// </summary>
    string? PrepaymentPenalties { get; }
}

/// <summary>The stated ways an exchange class shares in its component's prepayment penalties.</summary>
public static class ExchangePenalties
{
    /// <summary>All of them on the part exchanged, whatever the class's coupon.</summary>
    public const string ByBalance = "byBalance";

    /// <summary>None of them.</summary>
    public const string None = "none";
}
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Util;

namespace GraamFlows.Waterfall;

/// <summary>
///     A Guaranteed Maturity Class (GMC): a class paid what an underlying class is paid ("principal
///     payments allocated to GX, as described above, will be distributed to GB, while outstanding"),
///     whose remaining balance the guarantor pays on a stated date. Freddie Mac calls it a GMC
///     Mandatory Redemption: "we will be obligated to redeem such Guaranteed Maturity Class on its Final
///     Payment Date by paying a redemption price equal to 100% of the unpaid principal amount ... plus
///     interest at the applicable Class Coupon accrued during the related Accrual Period". Fannie Mae
///     buys the underlying class "after giving effect to all distributions otherwise payable on the
///     Distribution Date" and adds the price to the class's principal on its Guaranteed Maturity Date.
///
///     Either way, on that Payment Date the class is paid its share of the underlying class's principal
///     and its interest as on any other, then the rest of its balance, and it retires. The underlying
///     class is not touched: the guarantor now holds it and it goes on paying to its own final date.
///     A notional class that follows the GMC (its interest-only strip) and an exchange class made of it
///     (a MACR of the GMC and its strip) end with it, because they follow its principal.
/// </summary>
public static class GuaranteedMaturity
{
    private static int Month(DateTime d) => d.Year * 12 + d.Month;

    /// <summary>
    ///     Whether <paramref name="cashflowDate" /> is the class's guaranteed maturity or after it: the
    ///     Payment Date in the stated month, or the first after it when no Payment Date falls in it.
    /// </summary>
    public static bool Reached(ITranche tranche, DateTime cashflowDate) =>
        tranche.GuaranteedMaturityDate is { } date && Month(cashflowDate) >= Month(date);

    /// <summary>
    ///     A guaranteed maturity is honoured on an exchange class: one paid what the classes it names
    ///     are paid, which leaves them paying once it is redeemed. On a class the waterfall pays, the
    ///     guarantor's payment would have to be taken from (or kept out of) the trust's cash and the
    ///     classes behind it re-paid; no document read so far asks for that, so it is refused rather
    ///     than guessed at. Also refused, each by name, rather than run wrong in silence:
    ///     <list type="bullet">
    ///         <item>an interest-only class (an IO tranche, or a class whose notional follows other
    ///             classes or collateral): it has no principal to redeem, and its notional would be zeroed;</item>
    ///         <item>a class over classes an accreting pass-through pays (a HECM REMIC's MX classes): those
    ///             are their components' sum, settled before the redemption could be;</item>
    ///         <item>a date before the class's first Payment Date, which would redeem it on that date.</item>
    ///     </list>
    /// </summary>
    public static void Validate(IDeal deal)
    {
        var accreting = AccretingNames(deal);
        foreach (var tranche in deal.Tranches.Where(t => t.GuaranteedMaturityDate != null))
        {
            var date = tranche.GuaranteedMaturityDate!.Value;
            var structure = deal.DealStructures.FirstOrDefault(ds => string.Equals(ds.ClassGroupName,
                tranche.ClassReference ?? tranche.TrancheName, StringComparison.OrdinalIgnoreCase));
            if (structure?.PayFromEnum != PayFromEnum.Exchange)
                throw new DealModelingException(deal.DealName,
                    $"{tranche.TrancheName} states a guaranteedMaturityDate " +
                    $"({date:yyyy-MM-dd}) and is paid " +
                    $"{(structure == null ? "by no deal structure" : "from " + structure.PayFromEnum)}. A " +
                    "Guaranteed Maturity Class is redeemed by the guarantor, outside the trust's cash: send it " +
                    "as an exchange class (payFrom \"Exchange\") of the class it is paid from.");

            if (tranche.CashflowTypeEnum == CashflowType.InterestOnly ||
                !string.IsNullOrWhiteSpace(structure.NotionalReference))
                throw new DealModelingException(deal.DealName,
                    $"{tranche.TrancheName} states a guaranteedMaturityDate ({date:yyyy-MM-dd}) and is " +
                    "interest-only: a Guaranteed Maturity Class is redeemed for its unpaid principal, and an " +
                    "interest-only class has none. A notional class that follows the guaranteed class ends " +
                    "with it without one.");

            var components = (structure.ExchangableTranche ?? "")
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var held = components.Where(accreting.Contains).ToList();
            if (held.Count > 0)
                throw new DealModelingException(deal.DealName,
                    $"{tranche.TrancheName} states a guaranteedMaturityDate ({date:yyyy-MM-dd}) and is made of " +
                    $"{string.Join(", ", held)}, which an accreting pass-through pays: such a class is the sum " +
                    "of its components and is not redeemed apart from them.");

            if (tranche.FirstPayDate != default && Month(date) < Month(tranche.FirstPayDate))
                throw new DealModelingException(deal.DealName,
                    $"{tranche.TrancheName} states a guaranteedMaturityDate ({date:yyyy-MM-dd}) before its " +
                    $"first Payment Date ({tranche.FirstPayDate:yyyy-MM-dd}).");
        }
    }

    /// <summary>
    ///     The classes an accreting pass-through pays, and every exchange class made of them, however
    ///     deep (AccretingAggregate settles an aggregate of aggregates the same way).
    /// </summary>
    private static HashSet<string> AccretingNames(IDeal deal)
    {
        var names = new HashSet<string>(AccretingAggregate.KindsOf(deal).Keys, StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0)
            return names;
        bool grew;
        do
        {
            grew = false;
            foreach (var ds in deal.DealStructures.Where(ds => ds.PayFromEnum == PayFromEnum.Exchange))
                if (!names.Contains(ds.ClassGroupName) && (ds.ExchangableTranche ?? "")
                        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Any(names.Contains))
                    grew = names.Add(ds.ClassGroupName) || grew;
        } while (grew);

        return names;
    }
}

using GraamFlows.Objects.DataObjects;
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
    ///     than guessed at.
    /// </summary>
    public static void Validate(IDeal deal)
    {
        foreach (var tranche in deal.Tranches.Where(t => t.GuaranteedMaturityDate != null))
        {
            var structure = deal.DealStructures.FirstOrDefault(ds => string.Equals(ds.ClassGroupName,
                tranche.ClassReference ?? tranche.TrancheName, StringComparison.OrdinalIgnoreCase));
            if (structure?.PayFromEnum != PayFromEnum.Exchange)
                throw new DealModelingException(deal.DealName,
                    $"{tranche.TrancheName} states a guaranteedMaturityDate " +
                    $"({tranche.GuaranteedMaturityDate:yyyy-MM-dd}) and is paid " +
                    $"{(structure == null ? "by no deal structure" : "from " + structure.PayFromEnum)}. A " +
                    "Guaranteed Maturity Class is redeemed by the guarantor, outside the trust's cash: send it " +
                    "as an exchange class (payFrom \"Exchange\") of the class it is paid from.");
        }
    }
}

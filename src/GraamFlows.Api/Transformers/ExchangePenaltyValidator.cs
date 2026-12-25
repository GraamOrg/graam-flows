using GraamFlows.Api.Models;
using GraamFlows.Objects.DataObjects;

namespace GraamFlows.Api.Transformers;

/// <summary>
///     Refuses an exchange class's <see cref="ExchangeShareDto.PrepaymentPenalties" /> the engine does not
///     run as stated. Shared by the API controller and the CLI runner.
/// </summary>
public static class ExchangePenaltyValidator
{
    /// <summary>How far a class's balance may sit from its component's part exchanged for it (whole dollars).</summary>
    private const double BalanceTolerance = 1.0;

    public static void Validate(DealDto dto)
    {
        foreach (var exchange in dto.ExchangeShares ?? new List<ExchangeShareDto>())
        {
            if (exchange.PrepaymentPenalties is not { } basis)
                continue;
            var label = $"Exchange class '{exchange.ExchangeTranche}'";
            if (basis is not (ExchangePenalties.ByBalance or ExchangePenalties.None))
                throw new InvalidOperationException(
                    $"{label} states prepaymentPenalties '{basis}'. State \"{ExchangePenalties.ByBalance}\" or " +
                    $"\"{ExchangePenalties.None}\", or leave it out.");
            if (exchange.Shares.Count != 1)
                throw new InvalidOperationException(
                    $"{label} states prepaymentPenalties and is exchanged for {exchange.Shares.Count} classes. It is " +
                    "stated only for a class exchanged for one: one of several is passed each one's own.");
            if (basis == ExchangePenalties.None)
                continue;
            var tranche = dto.Tranches.FirstOrDefault(t =>
                string.Equals(t.TrancheName, exchange.ExchangeTranche, StringComparison.OrdinalIgnoreCase));
            if (tranche == null || !string.Equals(tranche.CashflowType, "PI", StringComparison.OrdinalIgnoreCase) ||
                Math.Abs(tranche.OriginalBalance - exchange.Shares[0].ShareAmount) > BalanceTolerance)
                throw new InvalidOperationException(
                    $"{label} states prepaymentPenalties \"{ExchangePenalties.ByBalance}\", and is not a class of principal " +
                    $"and interest with the same balance as the part of '{exchange.Shares[0].TrancheName}' exchanged for it. How " +
                    "much of the penalties is its own is then not known.");
        }
    }
}

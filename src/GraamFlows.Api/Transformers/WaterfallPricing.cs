using GraamFlows.Api.Controllers;
using GraamFlows.Api.Models;

namespace GraamFlows.Api.Transformers;

/// <summary>
///     A waterfall run's classes priced off their own rows (<see cref="WaterfallRequest.Pricing" />), by
///     <see cref="PricingController.Compute" />: the same calculation <c>/api/Pricing</c> makes on a stream the
///     caller posts. What a caller used to read off the run before posting it is read here, the same way:
///     <list type="bullet">
///         <item>each row is a cashflow of its interest, its scheduled + unscheduled principal, its balance, its
///         index value and the prepayment penalties inside its interest;</item>
///         <item>the balance bought is the begin balance of the first row on or after the settle date (the first
///         row's when that is none, or zero): earlier rows are skipped by the pricing, so the original face would
///         overstate the denominator;</item>
///         <item>the accrual start is the last row's date before settlement, or for a settlement before the first
///         row, one month before it on the class's payment day.</item>
///     </list>
///     A class with nothing to price, or that the solver cannot price, is answered with why, never a number.
/// </summary>
public static class WaterfallPricing
{
    public static WaterfallPricingResultDto Price(
        WaterfallPricingDto ask, IReadOnlyDictionary<string, List<TrancheCashflowDto>> rowsByClass, DateTime settleDate)
    {
        var settle = (ask.SettleDate ?? settleDate).Date;
        var result = new WaterfallPricingResultDto { Class = ask.Class, InputType = ask.InputType, InputValue = ask.InputValue };
        if (!rowsByClass.TryGetValue(ask.Class, out var rows))
        {
            result.Error = $"Class {ask.Class} is not a class of this run, so there is nothing to price.";
            return result;
        }

        var nothing = NothingToPrice(rows, settle, ask.Class);
        if (nothing != null)
        {
            result.Error = nothing;
            return result;
        }

        var balance = rows.FirstOrDefault(r => r.CashflowDate.Date >= settle)?.BeginBalance ?? 0;
        if (balance == 0)
            balance = rows[0].BeginBalance;
        result.Balance = balance;
        if (balance == 0)
        {
            result.Error = $"Class {ask.Class} has no balance to buy at {settle:yyyy-MM-dd}, so there is nothing to price.";
            return result;
        }
        var accrualStart = AccrualStart(rows, settle, ask.PayDay);
        result.StartAccrualPeriod = accrualStart;

        var request = new PricingRequest
        {
            Cashflows = rows.Select(r => new CashflowEntryDto
            {
                Date = r.CashflowDate,
                Interest = r.Interest,
                Principal = r.ScheduledPrincipal + r.UnscheduledPrincipal,
                Balance = r.Balance,
                IndexValue = r.IndexValue,
                PrepaymentPenalty = r.PrepaymentPenalty
            }).ToList(),
            Params = new PricingParamsDto
            {
                InputType = ask.InputType,
                InputValue = ask.InputValue,
                SettleDate = settle,
                Balance = balance,
                DayCount = ask.DayCount,
                Compounding = ask.Compounding,
                PayDelay = ask.PayDelay,
                IsIo = ask.IsIo,
                StartAccrualPeriod = accrualStart
            },
            Rates = ask.Rates
        };

        try
        {
            PricingController.GetDayCounter(ask.DayCount);
            PricingController.GetCompounding(ask.Compounding);
            PricingController.GetFrequency(ask.Compounding);
            if (ask.AddAccrued)
            {
                if (!string.Equals(ask.InputType, "price", StringComparison.OrdinalIgnoreCase))
                    throw new PricingInputException(
                        $"addAccrued applies to a price, not to input_type '{ask.InputType}'");
                // Dirty par less par: the accrued as a price per 100, added to the clean price the way a
                // caller adds it (clean + (dirty par - par)), so the two agree to the last bit.
                var dirtyPar = 100.0 + PricingController.Accrued(request);
                request.Params.InputValue = ask.InputValue + (dirtyPar - 100.0);
                // The price paid, said even when no yield solves at it.
                result.Price = request.Params.InputValue;
            }

            var priced = PricingController.Compute(request);
            result.Price = priced.Price;
            result.Yield = priced.Yield;
            result.Spread = priced.Spread;
            result.Dm = priced.Dm;
            result.ModifiedDuration = priced.ModifiedDuration;
            result.Wal = priced.Wal;
            result.AccruedInterest = priced.AccruedInterest;
            result.DirtyPrice = priced.DirtyPrice;
        }
        catch (Exception ex)
        {
            result.Error = WaterfallController.Unwrap(ex).Message;
        }

        return result;
    }

    /// <summary>Why <paramref name="name" /> has nothing to price at <paramref name="settle" />, or null when it does.</summary>
    internal static string? NothingToPrice(List<TrancheCashflowDto> rows, DateTime settle, string name)
    {
        static double Cash(TrancheCashflowDto r) => r.Interest + (r.ScheduledPrincipal + r.UnscheduledPrincipal);

        if (rows.Any(r => r.CashflowDate.Date >= settle && Cash(r) > 0))
            return null;
        var paid = rows.Where(r => Cash(r) > 0).Select(r => r.CashflowDate.Date).ToList();
        if (paid.Count > 0)
        {
            var last = paid.Max().ToString("yyyy-MM-dd");
            return $"Class {name} makes its last payment on {last}, before the settle date {settle:yyyy-MM-dd} — " +
                   $"there is nothing left to price. Settle on or before {last} to price it.";
        }

        if (rows.Count == 0)
            return $"Class {name} has no cashflows — there is nothing to price.";
        return $"Class {name} is paid off — it pays nothing for the whole projection from " +
               $"{rows.Min(r => r.CashflowDate.Date):yyyy-MM-dd}, so there is nothing to price.";
    }

    /// <summary>
    ///     The start of the accrual period the settlement falls in, in payment-date space: the last row's date
    ///     before settlement, or one month before the first row (on <paramref name="payDay" />, clamped to the
    ///     month) for a settlement before it.
    /// </summary>
    internal static DateTime? AccrualStart(List<TrancheCashflowDto> rows, DateTime settle, int? payDay)
    {
        if (rows.Count == 0)
            return null;
        var prior = rows.Select(r => r.CashflowDate.Date).Where(d => d < settle).ToList();
        if (prior.Count > 0)
            return prior.Max();
        var first = rows[0].CashflowDate.Date;
        var month = first.AddMonths(-1);
        var day = Math.Min(payDay is >= 1 ? payDay.Value : first.Day, DateTime.DaysInMonth(month.Year, month.Month));
        return new DateTime(month.Year, month.Month, day);
    }
}

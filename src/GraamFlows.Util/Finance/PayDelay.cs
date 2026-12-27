using GraamFlows.Objects.DataObjects;
using GraamFlows.Util.Calender.DayCounters;

namespace GraamFlows.Util.Finance;

/// <summary>
///     The days between the end of an accrual period and its Payment Date. On 30/360 each whole 30 days is
///     a calendar month, as the day count has it: a class paid on the 15th for the second preceding month
///     (delay 44) accrues from the 1st to the 1st, 30 days. 44 calendar days back made that 28 to 32 days,
///     by the month. A delay under 30 days, and any other day count, is calendar days.
/// </summary>
public static class PayDelay
{
    /// <summary>The accrual date the payment date <paramref name="date" /> stands for: the delay back from it.</summary>
    public static DateTime Before(DateTime date, int delay, IDayCounter dayCounter) => Shift(date, -1, delay, dayCounter);

    /// <summary>The payment date the accrual date <paramref name="date" /> stands for: the delay on from it.</summary>
    public static DateTime After(DateTime date, int delay, IDayCounter dayCounter) => Shift(date, 1, delay, dayCounter);

    private static DateTime Shift(DateTime date, int sign, int delay, IDayCounter dayCounter)
    {
        if (delay < 30 || dayCounter is not (Thirty360Us or Thirty360E or Thirty360Sia or Thirty360Italy))
            return date.AddDays(sign * delay);
        return date.AddMonths(sign * (delay / 30)).AddDays(sign * (delay % 30));
    }
}

using GraamFlows.Objects.DataObjects;
using GraamFlows.Util.Calender;
using GraamFlows.Util.Finance;
using GraamFlows.Waterfall;

namespace GraamFlows.Util;

public static class TrancheExtension
{
    public static IDealStructure GetDealStructure(this ITranche tranche)
    {
        var dealStructures = tranche.Deal.DealStructures.Where(ds => ds.ClassGroupName == tranche.ClassReference)
            .ToList();
        if (dealStructures.Count > 1)
            throw new Exception(
                $"Cannot have more than one deal structures attached to a tranche! Tranche {tranche.TrancheName} has deal structures " +
                $"{string.Join(",", dealStructures.Select(ds => ds.ClassGroupName))}");

        return dealStructures.SingleOrDefault();
    }

    public static Calendar GetCalendar(this ITranche tranche)
    {
        return CalendarFactory.GetUSCalendar(tranche.HolidayCalendar);
    }

    public static DayCounter GetDayCounter(this ITranche tranche)
    {
        return CalendarFactory.GetDayCounter(tranche.DayCount);
    }

    /// <summary>
    ///     The first accrual period's start counted Payment Date to Payment Date, as every later period is:
    ///     where the class states the document's own start, its <c>PayDelay</c> on from it (June 1 with a
    ///     delay of 24 is June 25, for a class first paid July 25).
    /// </summary>
    public static DateTime AccrualStartOnPaymentDates(this ITranche tranche)
    {
        return tranche.StatesAccrualStart && tranche.PayDelay > 0
            ? PayDelay.After(tranche.FirstSettleDate, tranche.PayDelay, tranche.GetDayCounter())
            : tranche.FirstSettleDate;
    }
}

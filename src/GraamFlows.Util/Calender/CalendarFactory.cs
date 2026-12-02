using GraamFlows.Objects.TypeEnum;
using GraamFlows.Util.Calender.Calendars;
using GraamFlows.Util.Calender.DayCounters;

namespace GraamFlows.Util.Calender;

public static class CalendarFactory
{
    public static BusinessDayConvention GetBusinessDayConvention(string businessDayConvention)
    {
        BusinessDayConvention busDayConv;
        if (Enum.TryParse(businessDayConvention, out busDayConv))
            return busDayConv;

        throw new ArgumentException($"{businessDayConvention} is not valid!");
    }

    // Every day-count name the engine reads, in one table: the waterfall reads a class's day count
    // here (GetDayCounter), and the pricing API reads a price's day count here first, so a name
    // added below is read alike by both and never falls to the pricing API's own default.
    private static readonly IReadOnlyDictionary<string, Func<DayCounter>> DayCounters =
        new Dictionary<string, Func<DayCounter>>
        {
            { "actual360", () => new Actual360() },
            { "actual/360", () => new Actual360() },
            { "act360", () => new Actual360() },
            { "act/360", () => new Actual360() },
            { "actual365", () => new Actual365() },
            { "actual/365", () => new Actual365() },
            { "act365", () => new Actual365() },
            { "act/365", () => new Actual365() },
            { "actualactual", () => new ActualActualISDA() },
            { "actual/actual", () => new ActualActualISDA() },
            { "actualactualisda", () => new ActualActualISDA() },
            { "actual/actualisda", () => new ActualActualISDA() },
            { "actact", () => new ActualActualISDA() },
            { "act/act", () => new ActualActualISDA() },
            { "actactisda", () => new ActualActualISDA() },
            { "act/actisda", () => new ActualActualISDA() },
            { "actualactualisma", () => new ActualActualISMA() },
            { "actual/actualisma", () => new ActualActualISMA() },
            { "actactisma", () => new ActualActualISMA() },
            { "act/actisma", () => new ActualActualISMA() },
            { "thirty360", () => new Thirty360Us() },
            { "thirty360us", () => new Thirty360Us() },
            { "30/360", () => new Thirty360Us() },
            { "30360us", () => new Thirty360Us() },
            { "thirty360sia", () => new Thirty360Sia() },
            { "30/360sia", () => new Thirty360Sia() },
            { "30/360 sia", () => new Thirty360Sia() },
            { "30360sia", () => new Thirty360Sia() },
            { "thirty360e", () => new Thirty360E() },
            { "30/360e", () => new Thirty360E() },
            { "30360e", () => new Thirty360E() },
            { "thirty360italy", () => new Thirty360Italy() },
            { "30/360italy", () => new Thirty360Italy() },
            { "30360italy", () => new Thirty360Italy() },
        };

    /// <summary>Every name <see cref="GetDayCounter" /> reads (lower case).</summary>
    public static IReadOnlyCollection<string> DayCounterNames => DayCounters.Keys.ToList();

    public static DayCounter GetDayCounter(string dayCounter)
    {
        if (string.IsNullOrEmpty(dayCounter))
            return null;

        return TryGetDayCounter(dayCounter)
               ?? throw new ArgumentException($"{dayCounter} is not valid!");
    }

    /// <summary>The day counter <paramref name="dayCounter" /> names, or null when it names none.</summary>
    public static DayCounter TryGetDayCounter(string dayCounter)
    {
        if (string.IsNullOrEmpty(dayCounter))
            return null;

        return DayCounters.TryGetValue(dayCounter.ToLower(), out var make) ? make() : null;
    }

    public static Calendar GetUSCalendar(string calendarName)
    {
        UnitedStates.Market market;
        if (Enum.TryParse(calendarName, out market))
            return new UnitedStates(market);
        throw new ArgumentException($"{calendarName} is not a valid US calendar!");
    }
}
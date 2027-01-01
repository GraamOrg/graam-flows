// Based on QLNet (https://github.com/amaggiulli/QLNet), src/QLNet/Time/Calendars/UnitedStates.cs,
// a C# port of QuantLib (https://www.quantlib.org), ql/time/calendars/unitedstates.hpp and ql/time/calendars/unitedstates.cpp.
// Modified for this project.
//
// QLNet:
//   Copyright (C) 2008 Siarhei Novik (snovik@gmail.com)
//   Copyright (C) 2008-2024 Andrea Maggiulli (a.maggiulli@gmail.com)
// QuantLib:
//   Copyright (C) 2000, 2001, 2002, 2003 RiskMap srl
//   Copyright (C) 2003, 2004, 2005, 2006 StatPro Italia srl
//   Copyright (C) 2004 Ferdinando Ametrano
//   Copyright (C) 2017 Peter Caspers
//   Copyright (C) 2017 Oleg Kulkov
//   Copyright (C) 2023 Skandinaviska Enskilda Banken AB (publ)
//   Copyright (C) 2004, 2005 Ferdinando Ametrano
//   Copyright (C) 2024 Dirk Eddelbuettel
//
// The QLNet and QuantLib licenses are in THIRD_PARTY_NOTICES.

namespace GraamFlows.Util.Calender.Calendars;

public class UnitedStates : Calendar
{
    //! US calendars
    public enum Market
    {
        Settlement, //!< generic settlement calendar
        NYSE, //!< New York stock exchange calendar
        GovernmentBond, //!< government-bond calendar
        NERC, //!< off-peak days for NERC
        FederalReserve //!< Federal Reserve (bank) holidays: a Saturday holiday is not moved to Friday
    }

    public UnitedStates() : this(Market.Settlement)
    {
    }

    public UnitedStates(Market m)
    {
        switch (m)
        {
            case Market.Settlement:
                _calendar = Settlement.Singleton;
                break;
            case Market.NYSE:
                _calendar = NYSE.Singleton;
                break;
            case Market.GovernmentBond:
                _calendar = GovernmentBond.Singleton;
                break;
            case Market.NERC:
                _calendar = NERC.Singleton;
                break;
            case Market.FederalReserve:
                _calendar = FederalReserve.Singleton;
                break;
            default:
                throw new ArgumentException("Unknown market: " + m);
        }
    }

    // a few rules used by multiple calendars
    protected static bool IsWashingtonBirthday(int d, Month m, int y, DayOfWeek w)
    {
        if (y >= 1971)
            return d >= 15 && d <= 21 && w == DayOfWeek.Monday && m == Month.February;
        return (d == 22 || (d == 23 && w == DayOfWeek.Monday)
                        || (d == 21 && w == DayOfWeek.Friday)) && m == Month.February;
    }

    protected static bool IsMemorialDay(int d, Month m, int y, DayOfWeek w)
    {
        if (y >= 1971)
            return d >= 25 && w == DayOfWeek.Monday && m == Month.May;
        return (d == 30 || (d == 31 && w == DayOfWeek.Monday)
                        || (d == 29 && w == DayOfWeek.Friday)) && m == Month.May;
    }

    protected static bool IsLaborDay(int d, Month m, int y, DayOfWeek w)
    {
        // first Monday in September
        return d <= 7 && w == DayOfWeek.Monday && m == Month.September;
    }

    protected static bool IsColumbusDay(int d, Month m, int y, DayOfWeek w)
    {
        // second Monday in October
        return d >= 8 && d <= 14 && w == DayOfWeek.Monday && m == Month.October
               && y >= 1971;
    }

    protected static bool IsVeteransDay(int d, Month m, int y, DayOfWeek w)
    {
        if (y <= 1970 || y >= 1978)
            return (d == 11 || (d == 12 && w == DayOfWeek.Monday) ||
                    (d == 10 && w == DayOfWeek.Friday)) && m == Month.November;
        return d >= 22 && d <= 28 && w == DayOfWeek.Monday && m == Month.October;
    }

    /// <summary>
    ///     The Federal Reserve's holidays — the days New York banks close, which is what an indenture's
    ///     "Business Day" means. A holiday on a Sunday is observed the Monday after; one on a Saturday is
    ///     NOT moved to the Friday before (the Fed is open that Friday), unlike <see cref="Settlement" />.
    ///     Includes Juneteenth (from 2022). Measured against a reference model's collection cutoffs: the
    ///     settlement calendar's Friday-before Veterans Day 2028 moved a cutoff back a business day and a
    ///     Collection Period's payments on the 5th and 6th into the next one.
    /// </summary>
    public class FederalReserve : WesternImpl
    {
        public static readonly FederalReserve Singleton = new();

        private FederalReserve()
        {
        }

        public override string Name()
        {
            return "US Federal Reserve";
        }

        public override bool IsBusinessDay(DateTime date)
        {
            var w = date.DayOfWeek;
            var d = date.Day;
            var m = (Month)date.Month;
            var y = date.Year;
            bool OnOrMonday(int day, Month month) =>
                m == month && (d == day || (d == day + 1 && w == DayOfWeek.Monday));
            if (IsWeekend(w)
                || OnOrMonday(1, Month.January)
                // Martin Luther King's birthday (third Monday in January)
                || (d >= 15 && d <= 21 && w == DayOfWeek.Monday && m == Month.January && y >= 1983)
                || IsWashingtonBirthday(d, m, y, w)
                || IsMemorialDay(d, m, y, w)
                || (y >= 2022 && OnOrMonday(19, Month.June))
                || OnOrMonday(4, Month.July)
                || IsLaborDay(d, m, y, w)
                || IsColumbusDay(d, m, y, w)
                || OnOrMonday(11, Month.November)
                // Thanksgiving Day (fourth Thursday in November)
                || (d >= 22 && d <= 28 && w == DayOfWeek.Thursday && m == Month.November)
                || OnOrMonday(25, Month.December))
                return false;
            return true;
        }
    }

    public class Settlement : WesternImpl
    {
        public static readonly Settlement Singleton = new();

        private Settlement()
        {
        }

        public override string Name()
        {
            return "US settlement";
        }

        public override bool IsBusinessDay(DateTime date)
        {
            var w = date.DayOfWeek;
            var d = date.Day;
            var m = (Month)date.Month;
            var y = date.Year;
            if (IsWeekend(w)
                // New Year's Day (possibly moved to Monday if on Sunday)
                || ((d == 1 || (d == 2 && w == DayOfWeek.Monday)) && m == Month.January)
                // (or to Friday if on Saturday)
                || (d == 31 && w == DayOfWeek.Friday && m == Month.December)
                // Martin Luther King's birthday (third Monday in January)
                || (d >= 15 && d <= 21 && w == DayOfWeek.Monday && m == Month.January && y >= 1983)
                // Washington's birthday (third Monday in February)
                || IsWashingtonBirthday(d, m, y, w)
                // Memorial Day (last Monday in May)
                || IsMemorialDay(d, m, y, w)
                // Independence Day (Monday if Sunday or Friday if Saturday)
                || ((d == 4 || (d == 5 && w == DayOfWeek.Monday) ||
                     (d == 3 && w == DayOfWeek.Friday)) && m == Month.July)
                // Labor Day (first Monday in September)
                || IsLaborDay(d, m, y, w)
                // Columbus Day (second Monday in October)
                || IsColumbusDay(d, m, y, w)
                // Veteran's Day (Monday if Sunday or Friday if Saturday)
                || IsVeteransDay(d, m, y, w)
                // Thanksgiving Day (fourth Thursday in November)
                || (d >= 22 && d <= 28 && w == DayOfWeek.Thursday && m == Month.November)
                // Christmas (Monday if Sunday or Friday if Saturday)
                || ((d == 25 || (d == 26 && w == DayOfWeek.Monday) ||
                     (d == 24 && w == DayOfWeek.Friday)) && m == Month.December))
                return false;
            return true;
        }
    }

    public class NYSE : WesternImpl
    {
        public static readonly NYSE Singleton = new();

        private NYSE()
        {
        }

        public override string Name()
        {
            return "New York stock exchange";
        }

        public override bool IsBusinessDay(DateTime date)
        {
            var w = date.DayOfWeek;
            int d = date.Day, dd = date.DayOfYear;
            var m = (Month)date.Month;
            var y = date.Year;
            var em = easterMonday(y);
            if (IsWeekend(w)
                // New Year's Day (possibly moved to Monday if on Sunday)
                || ((d == 1 || (d == 2 && w == DayOfWeek.Monday)) && m == Month.January)
                // Washington's birthday (third Monday in February)
                || IsWashingtonBirthday(d, m, y, w)
                // Good Friday
                || dd == em - 3
                // Memorial Day (last Monday in May)
                || IsMemorialDay(d, m, y, w)
                // Independence Day (Monday if Sunday or Friday if Saturday)
                || ((d == 4 || (d == 5 && w == DayOfWeek.Monday) ||
                     (d == 3 && w == DayOfWeek.Friday)) && m == Month.July)
                // Labor Day (first Monday in September)
                || IsLaborDay(d, m, y, w)
                // Thanksgiving Day (fourth Thursday in November)
                || (d >= 22 && d <= 28 && w == DayOfWeek.Thursday && m == Month.November)
                // Christmas (Monday if Sunday or Friday if Saturday)
                || ((d == 25 || (d == 26 && w == DayOfWeek.Monday) ||
                     (d == 24 && w == DayOfWeek.Friday)) && m == Month.December)
               ) return false;


            if (y >= 1998 && d >= 15 && d <= 21 && w == DayOfWeek.Monday && m == Month.January)
                // Martin Luther King's birthday (third Monday in January)
                return false;

            if ((y <= 1968 || (y <= 1980 && y % 4 == 0)) && m == Month.November
                                                         && d <= 7 && w == DayOfWeek.Tuesday)
                // Presidential election days
                return false;

            // Special closings
            if ( // Hurricane Sandy
                (y == 2012 && m == Month.October && (d == 29 || d == 30))
                // President Ford's funeral
                || (y == 2007 && m == Month.January && d == 2)
                // President Reagan's funeral
                || (y == 2004 && m == Month.June && d == 11)
                // September 11-14, 2001
                || (y == 2001 && m == Month.September && 11 <= d && d <= 14)
                // President Nixon's funeral
                || (y == 1994 && m == Month.April && d == 27)
                // Hurricane Gloria
                || (y == 1985 && m == Month.September && d == 27)
                // 1977 Blackout
                || (y == 1977 && m == Month.July && d == 14)
                // Funeral of former President Lyndon B. Johnson.
                || (y == 1973 && m == Month.January && d == 25)
                // Funeral of former President Harry S. Truman
                || (y == 1972 && m == Month.December && d == 28)
                // National Day of Participation for the lunar exploration.
                || (y == 1969 && m == Month.July && d == 21)
                // Funeral of former President Eisenhower.
                || (y == 1969 && m == Month.March && d == 31)
                // Closed all day - heavy snow.
                || (y == 1969 && m == Month.February && d == 10)
                // Day after Independence Day.
                || (y == 1968 && m == Month.July && d == 5)
                // June 12-Dec. 31, 1968
                // Four day week (closed on Wednesdays) - Paperwork Crisis
                || (y == 1968 && dd >= 163 && w == DayOfWeek.Wednesday)
                // Day of mourning for Martin Luther King Jr.
                || (y == 1968 && m == Month.April && d == 9)
                // Funeral of President Kennedy
                || (y == 1963 && m == Month.November && d == 25)
                // Day before Decoration Day
                || (y == 1961 && m == Month.May && d == 29)
                // Day after Christmas
                || (y == 1958 && m == Month.December && d == 26)
                // Christmas Eve
                || ((y == 1954 || y == 1956 || y == 1965)
                    && m == Month.December && d == 24)
               )
                return false;

            return true;
        }
    }

    public class GovernmentBond : WesternImpl
    {
        public static readonly GovernmentBond Singleton = new();

        private GovernmentBond()
        {
        }

        public override string Name()
        {
            return "US government bond market";
        }

        public override bool IsBusinessDay(DateTime date)
        {
            var w = date.DayOfWeek;
            int d = date.Day, dd = date.DayOfYear;
            var m = (Month)date.Month;
            var y = date.Year;
            var em = easterMonday(y);
            if (IsWeekend(w)
                // New Year's Day (possibly moved to Monday if on Sunday)
                || ((d == 1 || (d == 2 && w == DayOfWeek.Monday)) && m == Month.January)
                // Martin Luther King's birthday (third Monday in January)
                || (d >= 15 && d <= 21 && w == DayOfWeek.Monday && m == Month.January && y >= 1983)
                // Washington's birthday (third Monday in February)
                || IsWashingtonBirthday(d, m, y, w)
                // Good Friday
                || dd == em - 3
                // Memorial Day (last Monday in May)
                || IsMemorialDay(d, m, y, w)
                // Independence Day (Monday if Sunday or Friday if Saturday)
                || ((d == 4 || (d == 5 && w == DayOfWeek.Monday) ||
                     (d == 3 && w == DayOfWeek.Friday)) && m == Month.July)
                // Labor Day (first Monday in September)
                || IsLaborDay(d, m, y, w)
                // Columbus Day (second Monday in October)
                || IsColumbusDay(d, m, y, w)
                // Veteran's Day (Monday if Sunday or Friday if Saturday)
                || IsVeteransDay(d, m, y, w)
                // Thanksgiving Day (fourth Thursday in November)
                || (d >= 22 && d <= 28 && w == DayOfWeek.Thursday && m == Month.November)
                // Christmas (Monday if Sunday or Friday if Saturday)
                || ((d == 25 || (d == 26 && w == DayOfWeek.Monday) ||
                     (d == 24 && w == DayOfWeek.Friday)) && m == Month.December))
                return false;
            return true;
        }
    }

    public class NERC : WesternImpl
    {
        public static readonly NERC Singleton = new();

        private NERC()
        {
        }

        public override string Name()
        {
            return "North American Energy Reliability Council";
        }

        public override bool IsBusinessDay(DateTime date)
        {
            var w = date.DayOfWeek;
            var d = date.Day;
            var m = (Month)date.Month;
            var y = date.Year;
            if (IsWeekend(w)
                // New Year's Day (possibly moved to Monday if on Sunday)
                || ((d == 1 || (d == 2 && w == DayOfWeek.Monday)) && m == Month.January)
                // Memorial Day (last Monday in May)
                || IsMemorialDay(d, m, y, w)
                // Independence Day (Monday if Sunday)
                || ((d == 4 || (d == 5 && w == DayOfWeek.Monday)) && m == Month.July)
                // Labor Day (first Monday in September)
                || IsLaborDay(d, m, y, w)
                // Thanksgiving Day (fourth Thursday in November)
                || (d >= 22 && d <= 28 && w == DayOfWeek.Thursday && m == Month.November)
                // Christmas (Monday if Sunday)
                || ((d == 25 || (d == 26 && w == DayOfWeek.Monday)) && m == Month.December))
                return false;
            return true;
        }
    }
}
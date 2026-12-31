// Based on QLNet (https://github.com/amaggiulli/QLNet), src/QLNet/Time/DayCounter.cs,
// a C# port of QuantLib (https://www.quantlib.org), ql/time/daycounter.hpp.
// Modified for this project.
//
// QLNet:
//   Copyright (C) 2008-2022 Andrea Maggiulli (a.maggiulli@gmail.com)
// QuantLib:
//   Copyright (C) 2000, 2001, 2002, 2003 RiskMap srl
//   Copyright (C) 2003, 2004, 2005, 2006, 2007 StatPro Italia srl
//
// The QLNet and QuantLib licenses are in THIRD_PARTY_NOTICES.

using GraamFlows.Objects.DataObjects;

namespace GraamFlows.Util.Calender;

public abstract class DayCounter : IDayCounter
{
    public abstract string Name { get; }

    public virtual int DayCount(DateTime start, DateTime end)
    {
        // default implementation, to be overridden in special day coutn conventions
        return (end - start).Days;
    }

    public virtual double YearFraction(DateTime start, DateTime end)
    {
        return YearFraction(start, end, start, end);
    }

    public abstract double YearFraction(DateTime start, DateTime end, DateTime refStart, DateTime refEnd);

    public DateTime GetFirstDateFromYearFraction(DateTime start, double yearFraction)
    {
        var date = GuessDate(start, yearFraction);
        var yf = YearFraction(start, date);

        // make sure we go past the dates we look for on the way down
        while (yf >= yearFraction)
        {
            date = date.AddDays(-1);
            yf = YearFraction(start, date);
        }

        // backtrack (up) until the first date that matches the yearFraction
        while (yf < yearFraction)
        {
            date = date.AddDays(1);
            yf = YearFraction(start, date);
        }

        return date;
    }

    public DateTime GetLastDateFromYearFraction(DateTime start, double yearFraction)
    {
        var date = GuessDate(start, yearFraction);
        var yf = YearFraction(start, date);

        // make sure we go past the dates we look for
        while (yf <= yearFraction)
        {
            date = date.AddDays(1);
            yf = YearFraction(start, date);
        }

        // backtrack until the first date that matches the yearFraction
        while (yf > yearFraction)
        {
            date = date.AddDays(-1);
            yf = YearFraction(start, date);
        }

        return date;
    }

    protected abstract DateTime GuessDate(DateTime start, double yearFraction);
}
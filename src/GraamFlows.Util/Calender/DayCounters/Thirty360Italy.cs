// Based on QLNet (https://github.com/amaggiulli/QLNet), src/QLNet/Time/DayCounters/Thirty360.cs,
// a C# port of QuantLib (https://www.quantlib.org), ql/time/daycounters/thirty360.hpp and ql/time/daycounters/thirty360.cpp.
// Modified for this project.
//
// QLNet:
//   Copyright (C) 2008 Siarhei Novik (snovik@gmail.com)
//   Copyright (C) 2008-2022 Andrea Maggiulli (a.maggiulli@gmail.com)
// QuantLib:
//   Copyright (C) 2000, 2001, 2002, 2003 RiskMap srl
//   Copyright (C) 2018 Alexey Indiryakov
//
// The QLNet and QuantLib licenses are in THIRD_PARTY_NOTICES.

namespace GraamFlows.Util.Calender.DayCounters;

public class Thirty360Italy : DayCounter
{
    #region Overrides of DayCounter

    public override string Name => "30E/360 (Italian)";

    public override int DayCount(DateTime start, DateTime end)
    {
        var dd1 = start.Day;
        var dd2 = end.Day;
        var mm1 = start.Month;
        var mm2 = end.Month;
        var yy1 = start.Year;
        var yy2 = end.Year;

        if (mm1 == 2 && dd1 > 27) dd1 = 30;
        if (mm2 == 2 && dd2 > 27) dd2 = 30;

        return 360 * (yy2 - yy1) + 30 * (mm2 - mm1 - 1) + Math.Max(0, 30 - dd1) + Math.Min(30, dd2);
    }

    public override double YearFraction(DateTime start, DateTime end, DateTime refStart, DateTime refEnd)
    {
        return DayCount(start, end) / 360.0;
    }

    protected override DateTime GuessDate(DateTime start, double yearFraction)
    {
        return start.AddDays((int)(yearFraction * 360));
    }

    #endregion
}
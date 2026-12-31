// Based on QLNet (https://github.com/amaggiulli/QLNet), src/QLNet/Time/DayCounters/Actual365Fixed.cs,
// a C# port of QuantLib (https://www.quantlib.org), ql/time/daycounters/actual365fixed.hpp and ql/time/daycounters/actual365fixed.cpp.
// Modified for this project.
//
// QLNet:
//   Copyright (C) 2008 Siarhei Novik (snovik@gmail.com)
//   Copyright (C) 2008-2022 Andrea Maggiulli (a.maggiulli@gmail.com)
// QuantLib:
//   Copyright (C) 2000, 2001, 2002, 2003 RiskMap srl
//   Copyright (C) 2004 Ferdinando Ametrano
//   Copyright (C) 2013 BGC Partners L.P.
//
// The QLNet and QuantLib licenses are in THIRD_PARTY_NOTICES.

namespace GraamFlows.Util.Calender.DayCounters;

public class Actual365 : DayCounter
{
    #region Overrides of DayCounter

    public override string Name => "Actual/365";

    public override double YearFraction(DateTime start, DateTime end, DateTime refStart, DateTime refEnd)
    {
        return DayCount(start, end) / 365.0;
    }

    protected override DateTime GuessDate(DateTime start, double yearFraction)
    {
        return start.AddDays((int)(yearFraction * 365));
    }

    #endregion
}
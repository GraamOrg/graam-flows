// Based on QLNet (https://github.com/amaggiulli/QLNet), src/QLNet/Types.cs,
// a C# port of QuantLib (https://www.quantlib.org), ql/time/frequency.hpp and ql/time/frequency.cpp.
// Modified for this project.
//
// QLNet:
//   Copyright (C) 2008 Siarhei Novik (snovik@gmail.com)
//   Copyright (C) 2008-2017 Andrea Maggiulli (a.maggiulli@gmail.com)
// QuantLib:
//   Copyright (C) 2004, 2005, 2006 Ferdinando Ametrano
//   Copyright (C) 2006 Katiuscia Manzoni
//   Copyright (C) 2000, 2001, 2002, 2003 RiskMap srl
//   Copyright (C) 2003, 2004, 2005, 2006, 2008 StatPro Italia srl
//
// The QLNet and QuantLib licenses are in THIRD_PARTY_NOTICES.

namespace GraamFlows.Objects.TypeEnum;

public enum FrequencyTypeEnum
{
    NoFrequency = -1, //!< null frequency
    Once = 0, //!< only once, e.g., a zero-coupon
    Annual = 1, //!< once a year
    Semiannual = 2, //!< twice a year
    EveryFourthMonth = 3, //!< every fourth month
    Quarterly = 4, //!< every third month
    Bimonthly = 6, //!< every second month
    Monthly = 12, //!< once a month
    EveryFourthWeek = 13, //!< every fourth week
    Biweekly = 26, //!< every second week
    Weekly = 52, //!< once a week
    Daily = 365, //!< once a day
    OtherFrequency = 999 //!< some other unknown frequency
}
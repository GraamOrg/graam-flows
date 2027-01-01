// Based on QLNet (https://github.com/amaggiulli/QLNet), src/QLNet/Types.cs,
// a C# port of QuantLib (https://www.quantlib.org), ql/time/businessdayconvention.hpp and ql/time/businessdayconvention.cpp.
// Modified for this project.
//
// QLNet:
//   Copyright (C) 2008 Siarhei Novik (snovik@gmail.com)
//   Copyright (C) 2008-2017 Andrea Maggiulli (a.maggiulli@gmail.com)
// QuantLib:
//   Copyright (C) 2000, 2001, 2002, 2003 RiskMap srl
//   Copyright (C) 2003, 2004, 2005, 2006, 2007 StatPro Italia srl
//   Copyright (C) 2006 Piter Dias
//   Copyright (C) 2014 Paolo Mazzocchi
//   Copyright (C) 2003, 2004, 2005, 2006 StatPro Italia srl
//   Copyright (C) 2004 Jeff Yu
//
// The QLNet and QuantLib licenses are in THIRD_PARTY_NOTICES.

namespace GraamFlows.Objects.TypeEnum;

public enum BusinessDayConvention
{
    // ISDA
    Following, /*!< Choose the first business day after
                            the given holiday. */
    ModifiedFollowing, /*!< Choose the first business day after
                            the given holiday unless it belongs
                            to a different month, in which case
                            choose the first business day before
                            the holiday. */
    Preceding, /*!< Choose the first business day before
                            the given holiday. */

    // NON ISDA
    ModifiedPreceding, /*!< Choose the first business day before
                            the given holiday unless it belongs
                            to a different month, in which case
                            choose the first business day after
                            the holiday. */
    Unadjusted, /*!< Do not adjust. */
    HalfMonthModifiedFollowing, /*!< Choose the first business day after
                                     the given holiday unless that day
                                     crosses the mid-month (15th) or the
                                     end of month, in which case choose
                                     the first business day before the
                                     holiday. */

    Nearest /*!< Choose the nearest business day
                                     to the given holiday. If both the
                                     preceding and following business
                                     days are equally far away, default
                                     to following business day. */
}
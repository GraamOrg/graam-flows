// Based on QLNet (https://github.com/amaggiulli/QLNet), src/QLNet/Types.cs,
// a C# port of QuantLib (https://www.quantlib.org), ql/compounding.hpp.
// Modified for this project.
//
// QLNet:
//   Copyright (C) 2008 Siarhei Novik (snovik@gmail.com)
//   Copyright (C) 2008-2017 Andrea Maggiulli (a.maggiulli@gmail.com)
// QuantLib:
//   Copyright (C) 2004, 2005, 2006, 2007 Ferdinando Ametrano
//
// The QLNet and QuantLib licenses are in THIRD_PARTY_NOTICES.

namespace GraamFlows.Objects.TypeEnum;

public enum CompoundingTypeEnum
{
    Simple = 0, //!< \f$ 1+rt \f$
    Compounded = 1, //!< \f$ (1+r)^t \f$
    Continuous = 2, //!< \f$ e^{rt} \f$
    SimpleThenCompounded //!< Simple up to the first period then Compounded
}
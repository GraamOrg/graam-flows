// Based on QLNet (https://github.com/amaggiulli/QLNet), src/QLNet/Math/Solvers1d/Bisection.cs,
// a C# port of QuantLib (https://www.quantlib.org), ql/math/solvers1d/bisection.hpp.
// Modified for this project.
//
// QLNet:
//   Copyright (C) 2008 Siarhei Novik (snovik@gmail.com)
//   Copyright (C) 2008-2016 Andrea Maggiulli (a.maggiulli@gmail.com)
// QuantLib:
//   Copyright (C) 2000, 2001, 2002, 2003 RiskMap srl
//
// The QLNet and QuantLib licenses are in THIRD_PARTY_NOTICES.

using GraamFlows.Util.MathUtil;

namespace GraamFlows.Util.Solvers1D;

public class Bisection : Solver1D<IRealFunction1D>
{
    protected override double SolveImpl(IRealFunction1D f, double xAccuracy)
    {
        /* The implementation of the algorithm was inspired by
           Press, Teukolsky, Vetterling, and Flannery,
           "Numerical Recipes in C", 2nd edition, Cambridge
           University Press
        */

        double dx, xMid, fMid;

        // Orient the search so that f>0 lies at _root+dx
        if (_fxMin < 0.0)
        {
            dx = _xMax - _xMin;
            _root = _xMin;
        }
        else
        {
            dx = _xMin - _xMax;
            _root = _xMax;
        }

        while (_evaluationNumber <= _maxEvaluations)
        {
            dx /= 2.0;
            xMid = _root + dx;
            fMid = f.Value(xMid);
            _evaluationNumber++;
            if (fMid <= 0.0)
                _root = xMid;
            if (Math.Abs(dx) < xAccuracy || fMid == 0.0)
                return _root;
        }

        throw new ConvergenceException("maximum number of function evaluations (" + _maxEvaluations + ") exceeded");
    }
}
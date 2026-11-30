using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.Objects.DataObjects;

/// <summary>
///     A request's own curves, and nothing else: reading an index the request sent no curve for
///     refuses the run, naming the index.
///
///     A request that sends no curves is priced on the assumed flat rate, and its response says so.
///     A request that sends some curves used to price every index it left out at 0, under a 200
///     with nothing in the response to say so: <see cref="MarketData" />'s fields are bare doubles
///     and <see cref="CurveRateProvider" /> falls back to 0. A floater on such an index was paid its
///     margin alone, and the response still read <c>Supplied</c>. A caller who sends curves means
///     the run to price on them, so an index it did not send one for is refused rather than
///     priced on a number nobody gave.
///
///     The refusal fires on a READ, not on what the request names. An index is read only when an
///     instrument actually prices on it: a Floating class, a coupon formula's index symbol, or an
///     asset's reset. So a request naming an index for a class it never prices on that index is
///     not refused.
/// </summary>
public class SuppliedCurvesRateProvider : IRateProvider
{
    private readonly IRateProvider _inner;
    private readonly HashSet<MarketDataInstEnum> _supplied;

    public SuppliedCurvesRateProvider(IRateProvider inner, IEnumerable<MarketDataInstEnum> supplied)
    {
        _inner = inner;
        _supplied = new HashSet<MarketDataInstEnum>(supplied);
    }

    public double GetRate(MarketDataInstEnum inst, DateTime value)
    {
        Require(inst);
        return _inner.GetRate(inst, value);
    }

    public double GetRate(MarketDataInstEnum inst, int absT)
    {
        Require(inst);
        return _inner.GetRate(inst, absT);
    }

    public double[] GetRates(MarketDataInstEnum inst, int startAbsT, int length)
    {
        Require(inst);
        return _inner.GetRates(inst, startAbsT, length);
    }

    private void Require(MarketDataInstEnum inst)
    {
        // `None` is "no index": the inner provider answers it as it always has.
        if (inst == MarketDataInstEnum.None || _supplied.Contains(inst))
            return;
        throw new IndexWithoutCurveException(inst, _supplied);
    }
}

/// <summary>A run read an index its request's <c>marketRates</c> sent no curve for.</summary>
public class IndexWithoutCurveException : InvalidOperationException
{
    public IndexWithoutCurveException(MarketDataInstEnum index, IEnumerable<MarketDataInstEnum> supplied)
        : base(
            $"The run prices on {index}, but marketRates sends no curve for it (it sends " +
            $"{string.Join(", ", supplied.Select(s => s.ToString()).OrderBy(s => s, StringComparer.Ordinal))}). " +
            $"A request that sends curves is priced on those curves only: send a curve for {index}, " +
            "or send no marketRates at all to price every index on the engine's assumed flat rate.")
    {
        Index = index;
    }

    public MarketDataInstEnum Index { get; }
}

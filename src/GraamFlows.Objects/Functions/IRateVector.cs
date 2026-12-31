namespace GraamFlows.Objects.Functions;

/// <summary>
///     An assumption read once per projection month: a function from a month to a number.
/// </summary>
public interface IRateVector
{
    /// <summary>Reads the vector for one month.</summary>
    /// <param name="simT">Months since the projection started, 0 in the first month.</param>
    /// <param name="absT">Calendar month as <c>(year - 1990) * 12 + (month - 1)</c>; January 1990 is 0.</param>
    double ValueAt(int simT, int absT);

    /// <summary>
    ///     Returns a vector whose value in every month is <paramref name="map" /> of this vector's value in that month.
    /// </summary>
    /// <param name="map">
    ///     A pure function. It need not be linear, so it is applied to the finished value, never to the numbers a line is
    ///     drawn between.
    /// </param>
    IRateVector Transform(Func<double, double> map);
}

/// <summary>Applies a function to each value read from another vector.</summary>
internal sealed class MappedVector(IRateVector source, Func<double, double> map) : IRateVector
{
    /// <inheritdoc />
    public double ValueAt(int simT, int absT) => map(source.ValueAt(simT, absT));

    /// <inheritdoc />
    public IRateVector Transform(Func<double, double> map) => new MappedVector(this, map);
}

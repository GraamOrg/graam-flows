namespace GraamFlows.Objects.Functions;

/// <summary>
///     A vector with one number per projection month. It is read by <c>simT</c> alone, and the last number holds for every
///     later month. An empty array reads 0.0 in every month.
/// </summary>
public class ArrayVector : IRateVector
{
    private readonly double[] _values;

    /// <summary>Creates a vector over <paramref name="values" />.</summary>
    /// <param name="anchorAbsT">Has no effect; accepted so that all vectors can be created the same way.</param>
    /// <param name="values">The numbers, first projection month first. The array is referenced, not copied.</param>
    public ArrayVector(int anchorAbsT, double[] values)
    {
        _values = values;
    }

    /// <inheritdoc />
    /// <exception cref="IndexOutOfRangeException"><paramref name="simT" /> is negative and the array is not empty.</exception>
    public double ValueAt(int simT, int absT) =>
        _values.Length == 0 ? 0.0 : _values[Math.Min(simT, _values.Length - 1)];

    /// <inheritdoc />
    public IRateVector Transform(Func<double, double> map) => new MappedVector(this, map);
}

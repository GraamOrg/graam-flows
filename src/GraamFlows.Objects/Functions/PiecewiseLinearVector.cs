namespace GraamFlows.Objects.Functions;

/// <summary>A point of a <see cref="PiecewiseLinearVector" />.</summary>
/// <param name="Position">Months after the vector's anchor.</param>
/// <param name="Value">The value at that month.</param>
public readonly record struct VectorPoint(int Position, float Value);

/// <summary>
///     Straight lines between points placed on calendar months. It is read by <c>absT</c> alone: 0.0 before the first point,
///     and the last point's value from the last point on. Where points share a position, the later one wins.
/// </summary>
/// <remarks>
///     Values are computed in single precision and widened to <see cref="double" /> only when returned. This is a
///     requirement: published results depend on these values to the last bit. Do not reorder or simplify the arithmetic.
/// </remarks>
public sealed class PiecewiseLinearVector : IRateVector
{
    private readonly int _anchorAbsT;
    private readonly VectorPoint[] _points;

    /// <summary>Creates a vector through <paramref name="points" />.</summary>
    /// <param name="anchorAbsT">Calendar month of position 0.</param>
    /// <param name="points">At least one point, in order of position.</param>
    /// <exception cref="ArgumentException">There are no points, or they are out of order.</exception>
    public PiecewiseLinearVector(int anchorAbsT, IEnumerable<VectorPoint> points)
    {
        _anchorAbsT = anchorAbsT;
        _points = points.ToArray();

        if (_points.Length == 0)
            throw new ArgumentException("At least one point is needed.", nameof(points));

        for (var i = 1; i < _points.Length; i++)
        {
            if (_points[i].Position < _points[i - 1].Position)
                throw new ArgumentException("Points must be in order of position.", nameof(points));
        }
    }

    /// <inheritdoc />
    public double ValueAt(int simT, int absT)
    {
        var position = (long)absT - _anchorAbsT;
        var next = CountPointsUpTo(position);

        if (next == 0)
            return 0.0;

        var (p0, v0) = _points[next - 1];
        if (next == _points.Length)
            return v0;

        // Evaluated at p0 as well: with an infinite v1 the result there is NaN, not v0.
        var (p1, v1) = _points[next];
        var elapsed = (float)(position - p0);
        var length = (float)(p1 - p0);
        return v0 + (v1 - v0) * elapsed / length;
    }

    /// <inheritdoc />
    public IRateVector Transform(Func<double, double> map) => new MappedVector(this, map);

    /// <summary>Binary search for the number of points at or before a position.</summary>
    private int CountPointsUpTo(long position)
    {
        var low = 0;
        var high = _points.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_points[middle].Position <= position)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }
}

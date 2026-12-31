namespace GraamFlows.Objects.Functions;

/// <summary>A vector with the same value in every month.</summary>
public class ConstVector : IRateVector
{
    private readonly double _value;

    /// <summary>Creates a vector that reads <paramref name="value" /> in every month.</summary>
    public ConstVector(double value)
    {
        _value = value;
    }

    /// <summary>Creates a vector that reads <paramref name="value" /> in every month, before the anchor included.</summary>
    /// <param name="anchorAbsT">Has no effect; accepted so that all vectors can be created the same way.</param>
    /// <param name="value">The value.</param>
    public ConstVector(int anchorAbsT, double value) : this(value)
    {
    }

    /// <inheritdoc />
    public double ValueAt(int simT, int absT) => _value;

    /// <inheritdoc />
    public IRateVector Transform(Func<double, double> map) => new ConstVector(map(_value));
}

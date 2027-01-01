using FluentAssertions;
using GraamFlows.Objects.Functions;
using Xunit;

namespace GraamFlows.Tests.Unit.Assumptions;

public class RateVectorTests
{
    private const int Jan2023 = 396;

    [Theory]
    [InlineData(0, Jan2023)]
    [InlineData(500, Jan2023 + 500)]
    [InlineData(0, Jan2023 - 1)]
    [InlineData(-1, int.MinValue)]
    public void Const_reads_the_same_value_in_every_month(int simT, int absT)
    {
        new ConstVector(6.5).ValueAt(simT, absT).Should().Be(6.5);
        new ConstVector(Jan2023, 6.5).ValueAt(simT, absT).Should().Be(6.5);
    }

    [Theory]
    [InlineData(0, 1.0)]
    [InlineData(1, 2.0)]
    [InlineData(2, 3.0)]
    [InlineData(3, 3.0)]
    [InlineData(int.MaxValue, 3.0)]
    public void Array_reads_by_projection_month_and_holds_its_last_value(int simT, double expected)
    {
        var vector = new ArrayVector(Jan2023, [1.0, 2.0, 3.0]);

        vector.ValueAt(simT, Jan2023 + simT % 7).Should().Be(expected);
        vector.ValueAt(simT, int.MinValue).Should().Be(expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(-1)]
    public void Array_without_values_reads_zero(int simT)
    {
        new ArrayVector(Jan2023, []).ValueAt(simT, Jan2023).Should().Be(0.0);
    }

    [Fact]
    public void Array_throws_for_a_negative_projection_month()
    {
        var vector = new ArrayVector(Jan2023, [1.0, 2.0]);

        vector.Invoking(v => v.ValueAt(-1, Jan2023)).Should().Throw<IndexOutOfRangeException>();
        vector.Transform(x => x).Invoking(v => v.ValueAt(-1, Jan2023)).Should().Throw<IndexOutOfRangeException>();
    }

    [Fact]
    public void Array_keeps_a_reference_to_the_callers_array()
    {
        double[] values = [1.0, 2.0];
        var vector = new ArrayVector(Jan2023, values);
        var doubled = vector.Transform(x => x * 2);

        values[1] = 9.0;

        vector.ValueAt(1, Jan2023).Should().Be(9.0);
        doubled.ValueAt(1, Jan2023).Should().Be(18.0);
    }

    [Fact]
    public void Piecewise_reads_by_calendar_month_with_straight_lines_between_points()
    {
        var vector = new PiecewiseLinearVector(Jan2023, [new VectorPoint(0, 1f), new VectorPoint(4, 3f), new VectorPoint(5, 7f)]);

        Read(vector, Jan2023 - 1, 8).Should().Equal(0.0, 1.0, 1.5, 2.0, 2.5, 3.0, 7.0, 7.0);
        vector.ValueAt(-1000, Jan2023 + 2).Should().Be(2.0, "the projection month is ignored");
    }

    [Fact]
    public void Piecewise_uses_the_later_of_two_points_at_the_same_position()
    {
        var vector = new PiecewiseLinearVector(0, [new VectorPoint(0, 1f), new VectorPoint(0, 2f), new VectorPoint(2, 4f)]);

        Read(vector, 0, 3).Should().Equal(2.0, 3.0, 4.0);
    }

    [Fact]
    public void Piecewise_survives_the_extremes_of_the_calendar()
    {
        VectorPoint[] points = [new(0, 1f), new(1, 2f)];

        new PiecewiseLinearVector(int.MinValue, points).ValueAt(0, int.MaxValue).Should().Be(2.0);
        new PiecewiseLinearVector(int.MaxValue, points).ValueAt(0, int.MinValue).Should().Be(0.0);
    }

    [Fact]
    public void Piecewise_refuses_missing_or_unordered_points()
    {
        var empty = () => new PiecewiseLinearVector(0, []);
        var unordered = () => new PiecewiseLinearVector(0, [new VectorPoint(1, 1f), new VectorPoint(0, 1f)]);

        empty.Should().Throw<ArgumentException>();
        unordered.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Transform_applies_to_the_finished_value_in_every_month()
    {
        static double Map(double x) => x * x + 1;

        new ConstVector(3.0).Transform(Map).ValueAt(5, Jan2023).Should().Be(10.0);
        new ArrayVector(0, [2.0, 3.0]).Transform(Map).ValueAt(7, Jan2023).Should().Be(10.0);
        new ArrayVector(0, []).Transform(Map).ValueAt(0, Jan2023).Should().Be(1.0);

        // Mapping the two points instead would read 9 in the middle month, not 5.
        var line = new PiecewiseLinearVector(Jan2023, [new VectorPoint(0, 0f), new VectorPoint(2, 4f)]);
        Read(line.Transform(Map), Jan2023 - 1, 5).Should().Equal(1.0, 1.0, 5.0, 17.0, 17.0);
    }

    [Fact]
    public void Transforms_can_be_chained()
    {
        IRateVector[] vectors =
        [
            new ConstVector(2.0),
            new ArrayVector(0, [2.0]),
            new PiecewiseLinearVector(0, [new VectorPoint(0, 2f), new VectorPoint(1, 2f)])
        ];

        foreach (var vector in vectors)
            vector.Transform(x => x + 1).Transform(x => x * 10).ValueAt(0, 0).Should().Be(30.0);
    }

    private static double[] Read(IRateVector vector, int firstAbsT, int count) =>
        Enumerable.Range(0, count).Select(i => vector.ValueAt(i, firstAbsT + i)).ToArray();
}

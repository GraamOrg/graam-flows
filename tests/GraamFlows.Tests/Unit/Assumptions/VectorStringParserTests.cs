using System.Globalization;
using FluentAssertions;
using GraamFlows.Assumptions;
using GraamFlows.Objects.Functions;
using Xunit;

namespace GraamFlows.Tests.Unit.Assumptions;

public class VectorStringParserTests
{
    private const int Anchor = 400;
    private const int Jan2023 = 396;

    [Theory]
    [InlineData("6.0", 6.0)]
    [InlineData("6", 6.0)]
    [InlineData("6.", 6.0)]
    [InlineData(".5", 0.5)]
    [InlineData("+6.5", 6.5)]
    [InlineData("-6.5", -6.5)]
    [InlineData("-.5", -0.5)]
    [InlineData("007", 7.0)]
    [InlineData(" \t6.0\n", 6.0)]
    [InlineData("100000", 100000.0)]
    [InlineData("-202313", -202313.0)]
    [InlineData("5/0", 5.0)]
    [InlineData("5/1", 5.0)]
    [InlineData("202301,5", 5.0)]
    [InlineData("202301,5/1", 5.0)]
    [InlineData("1E-05", (double)1E-05f)]
    [InlineData("NaN", double.NaN)]
    [InlineData("-Infinity", double.NegativeInfinity)]
    public void A_single_point_is_a_constant_in_every_month(string text, double expected)
    {
        var vector = VectorStringParser.Parse(text, Anchor);

        vector.Should().BeOfType<ConstVector>();
        foreach (var absT in new[] { int.MinValue, 0, Anchor - 1, Anchor, Anchor + 1, int.MaxValue })
            vector.ValueAt(0, absT).Should().Be(expected);
    }

    [Theory]
    [InlineData("5,6,7", new[] { 5.0, 6, 7, 7, 7 })]
    [InlineData("5 6 7", new[] { 5.0, 6, 7, 7, 7 })]
    [InlineData("1R4,3", new[] { 1.0, 1.5, 2, 2.5, 3, 3 })]
    [InlineData("1r4,3", new[] { 1.0, 1.5, 2, 2.5, 3, 3 })]
    [InlineData("1R1,3", new[] { 1.0, 3, 3 })]
    [InlineData("1R002,3", new[] { 1.0, 2, 3 })]
    [InlineData("6/3,8", new[] { 6.0, 6, 6, 8, 8 })]
    [InlineData("6/1,8", new[] { 6.0, 8, 8 })]
    [InlineData("6/3", new[] { 6.0, 6, 6, 6 })]
    [InlineData("1R2,3/2,5", new[] { 1.0, 2, 3, 3, 5, 5 })]
    [InlineData("1R2,3R2,9", new[] { 1.0, 2, 3, 6, 9, 9 })]
    [InlineData("4,1R2,3,0", new[] { 4.0, 1, 2, 3, 0, 0 })]
    [InlineData(" 1.0R4 ,\t3.0\n", new[] { 1.0, 1.5, 2, 2.5, 3 })]
    [InlineData("1R0,6", new[] { 6.0, 6 })]
    [InlineData("1/0,6", new[] { 6.0, 6 })]
    [InlineData("1R0,2R0,6,7", new[] { 6.0, 7, 7 })]
    [InlineData("5,202301", new[] { 5.0, 202301, 202301 })]
    public void Several_points_are_read_from_the_default_anchor(string text, double[] expected)
    {
        var vector = VectorStringParser.Parse(text, Anchor);

        ReadByMonth(vector, Anchor, expected.Length).Should().Equal(expected);
        vector.ValueAt(0, int.MaxValue).Should().Be(expected[^1]);
        vector.ValueAt(0, Anchor - 1).Should().Be(0.0);
        vector.ValueAt(0, int.MinValue).Should().Be(0.0);
    }

    [Theory]
    [InlineData("6/12")]
    [InlineData("6,6")]
    [InlineData("6R0,6")]
    [InlineData("6 6")]
    public void Equal_or_coinciding_points_still_read_zero_before_the_anchor(string text)
    {
        var vector = VectorStringParser.Parse(text, Anchor);

        vector.ValueAt(0, Anchor - 1).Should().Be(0.0);
        vector.ValueAt(0, Anchor).Should().Be(6.0);
    }

    [Fact]
    public void The_projection_month_is_ignored()
    {
        var vector = VectorStringParser.Parse("5,6,7", Anchor);

        vector.ValueAt(-5, Anchor + 1).Should().Be(6.0);
        vector.ValueAt(100, Anchor + 1).Should().Be(6.0);
    }

    [Theory]
    [InlineData("202301,5,6", Jan2023)]
    [InlineData("202301\n,5,6", Jan2023)]
    [InlineData("202312, 5 ,6", Jan2023 + 11)]
    [InlineData("199001,5,6", 0)]
    [InlineData("190001,5,6", -1080)]
    [InlineData("209912,5,6", 1319)]
    public void A_leading_month_sets_the_anchor(string text, int expectedAnchor)
    {
        var vector = VectorStringParser.Parse(text, Anchor);

        ReadByMonth(vector, expectedAnchor - 1, 4).Should().Equal(0.0, 5.0, 6.0, 6.0);
    }

    [Theory]
    [InlineData("1.0R12,6.0", new[]
    {
        0x3f800000, 0x3fb55555, 0x3feaaaaa, 0x40100000, 0x402aaaaa, 0x40455555, 0x40600000,
        0x407aaaab, 0x408aaaaa, 0x40980000, 0x40a55555, 0x40b2aaab, 0x40c00000, 0x40c00000
    })]
    [InlineData("0.1R7,0.7", new[]
    {
        0x3dcccccd, 0x3e3e2be2, 0x3e8af8af, 0x3eb6db6d, 0x3ee2be2b, 0x3f075075, 0x3f1d41d4, 0x3f333333
    })]
    [InlineData("8.3R9,0.2", new[]
    {
        0x4104cccd, 0x40eccccd, 0x40d00000, 0x40b33334, 0x40966666, 0x40733334, 0x4039999a, 0x3ffffffc, 0x3f8ccccc,
        0x3e4ccccd
    })]
    public void A_ramp_matches_single_precision_arithmetic_to_the_last_bit(string text, int[] expectedBits)
    {
        var expected = expectedBits.Select(bits => (double)BitConverter.Int32BitsToSingle(bits));

        ReadByMonth(VectorStringParser.Parse(text, Anchor), Anchor, expectedBits.Length).Should().Equal(expected);
    }

    [Fact]
    public void Numbers_are_read_directly_as_single_precision()
    {
        // Just above the midpoint of two floats: reading a double first would lose the excess and round down to 1.
        const string text = "1.00000005960464477539062500001";

        VectorStringParser.Parse(text, Anchor).ValueAt(0, Anchor).Should().Be(1.0 + Math.Pow(2, -23));
        VectorStringParser.Parse("0.1", Anchor).ValueAt(0, Anchor).Should().Be(0.1f).And.NotBe(0.1);
    }

    [Fact]
    public void A_line_to_infinity_is_not_a_number_where_it_starts()
    {
        var vector = VectorStringParser.Parse("5R3," + new string('9', 50), Anchor);

        ReadByMonth(vector, Anchor, 4).Should().Equal(
            double.NaN, double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
    }

    [Fact]
    public void Exponents_are_accepted_between_spaces()
    {
        ReadByMonth(VectorStringParser.Parse("1E-05 2e1 -3", Anchor), Anchor, 3).Should().Equal(1E-05f, 20.0, -3.0);
    }

    [Fact]
    public void The_culture_of_the_thread_does_not_matter()
    {
        var previous = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NumberDecimalSeparator = ",";
        culture.NumberFormat.NumberGroupSeparator = ".";
        try
        {
            CultureInfo.CurrentCulture = culture;
            VectorStringParser.Parse("1.5", Anchor).ValueAt(0, Anchor).Should().Be(1.5);
            VectorStringParser.Parse("1.5 2.5", Anchor).ValueAt(0, Anchor + 1).Should().Be(2.5);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("1R2000000000,6")]
    [InlineData("1/2000000000,6")]
    public void Long_lengths_do_not_take_memory_in_proportion(string text)
    {
        VectorStringParser.Parse(text, 0);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var vector = VectorStringParser.Parse(text, 0);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.Should().BeLessThan(100_000);
        vector.ValueAt(0, 1_000_000_000).Should().Be(text.Contains('R') ? 3.5 : 1.0);
        vector.ValueAt(0, 2_000_000_000).Should().Be(6.0);
    }

    [Theory]
    [InlineData("1R2147483589,6")]
    [InlineData("6/2147483590")]
    [InlineData("1R2147483588,6,7")]
    public void The_last_point_may_sit_at_the_limit(string text)
    {
        VectorStringParser.Parse(text, 0).Should().NotBeNull();
    }

    [Theory]
    [InlineData("1R2147483590,6")]
    [InlineData("6/2147483591")]
    [InlineData("1R2147483589,6,7")]
    [InlineData("1R2147483647,2R2147483647,3")]
    [InlineData("1/2147483647,2/2147483647,3/2147483647,4")]
    public void The_last_point_may_not_sit_past_the_limit(string text)
    {
        Refusal(text).Should().Contain("too long");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Refuses_a_missing_string(string? text)
    {
        Refusal(text!).Should().Contain("empty");
    }

    [Theory]
    [InlineData("1R12", "1R12")]
    [InlineData("5,1R12", "1R12")]
    [InlineData("202301,1r12", "1r12")]
    [InlineData("1R0", "1R0")]
    public void Refuses_a_ramp_that_arrives_nowhere(string text, string offending)
    {
        Refusal(text).Should().Contain($"\"{offending}\"").And.Contain("ramp");
    }

    [Theory]
    [InlineData("202301")]
    [InlineData("202301\n")]
    public void Refuses_a_month_with_nothing_after_it(string text)
    {
        Refusal(text).Should().Contain("202301").And.Contain("no values after it");
    }

    [Theory]
    [InlineData("6,")]
    [InlineData(",6")]
    [InlineData("5,,6")]
    [InlineData("5, ,6")]
    [InlineData(",")]
    [InlineData("202301,")]
    [InlineData("1R12,")]
    [InlineData("5  6")]
    [InlineData(" 5 6")]
    [InlineData("5 6 ")]
    [InlineData(" ")]
    public void Refuses_an_empty_piece(string text)
    {
        Refusal(text).Should().Contain("missing");
    }

    [Theory]
    [InlineData("abc", "abc")]
    [InlineData("5,abc", "abc")]
    [InlineData("1.0 R12,6", "1.0 R12")]
    [InlineData("1.0 R12", "R12")]
    [InlineData("5 6,7", "5 6")]
    [InlineData("1E-05,6", "1E-05")]
    [InlineData("NaN,6", "NaN")]
    [InlineData("5,.", ".")]
    [InlineData("5,-", "-")]
    [InlineData("5,--1", "--1")]
    [InlineData("5,1.2.3", "1.2.3")]
    [InlineData("1R,6", "1R")]
    [InlineData("R12,6", "R12")]
    [InlineData("1R-1,6", "1R-1")]
    [InlineData("1R+1,6", "1R+1")]
    [InlineData("1R1.5,6", "1R1.5")]
    [InlineData("1R2R3,6", "1R2R3")]
    [InlineData("1/2/3,6", "1/2/3")]
    [InlineData("1R2147483648,6", "1R2147483648")]
    [InlineData("1/99999999999999999999", "1/99999999999999999999")]
    [InlineData("5,\u0666", "\u0666")]
    [InlineData("1R\u0661,6", "1R\u0661")]
    [InlineData("5\u00a06", "5\u00a06")]
    [InlineData("5 6/2", "6/2")]
    public void Refuses_a_piece_it_cannot_read_and_quotes_it(string text, string offending)
    {
        Refusal(text).Should().Contain($"\"{offending}\"");
    }

    [Theory]
    [InlineData("202313")]
    [InlineData("202313,5,6")]
    [InlineData("202300,5")]
    [InlineData("189912,5")]
    [InlineData("210001,5")]
    [InlineData(" 202301,5")]
    [InlineData("202301 ,5")]
    [InlineData("202301\n\n,5")]
    [InlineData("202301 5 6")]
    [InlineData("202301R12,6")]
    [InlineData("2023011,6")]
    [InlineData("100001")]
    [InlineData("Infinity")]
    public void Refuses_a_first_value_that_is_most_likely_a_mistyped_date(string text)
    {
        Refusal(text).Should().Contain("date").And.Contain("YYYYMM");
    }

    [Fact]
    public void Shortens_a_very_long_piece_in_the_message()
    {
        Refusal("5," + new string('x', 100_000)).Length.Should().BeLessThan(500);
    }

    private static string Refusal(string text)
    {
        var message = FluentActions.Invoking(() => VectorStringParser.Parse(text, Anchor))
            .Should().ThrowExactly<FormatException>().Which.Message;

        message.Should().NotContain("System.").And.NotContain("Exception").And.NotContain("GraamFlows");
        return message;
    }

    private static double[] ReadByMonth(IRateVector vector, int firstAbsT, int count) =>
        Enumerable.Range(0, count).Select(i => vector.ValueAt(0, firstAbsT + i)).ToArray();
}

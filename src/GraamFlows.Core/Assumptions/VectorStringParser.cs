using System.Globalization;
using System.Text.RegularExpressions;
using GraamFlows.Objects.Functions;

namespace GraamFlows.Assumptions;

/// <summary>
///     Reads an assumption written as text into an <see cref="IRateVector" />.
/// </summary>
/// <remarks>
///     <para>Commas separate pieces, and each piece starts in the month where the one before it ended:</para>
///     <code>
///     6.0                    6 in every month
///     5,6,7                  5, then 6, then 7 from there on
///     1.0R12,6.0             a ramp: 1.0 now, in a straight line to 6.0 twelve months later, 6.0 from there on
///     6.0/12,8.0             a plateau: 6.0 for 12 months, then 8.0
///     202301,1.0R12,6.0      the same ramp, starting in January 2023
///     6.0 7.0 8.0            one number per month, separated by spaces; only when there is no comma
///     </code>
///     <para>
///         A string that puts a single point is a constant in every month. Any other string reads 0.0 before its first
///         month, a straight line between points, and the last value after the last point.
///     </para>
///     <para>
///         Every number is read directly as a <see cref="float" />. This is a requirement: published results depend on
///         these values to the last bit, and reading through <see cref="double" /> can round differently.
///     </para>
/// </remarks>
public static partial class VectorStringParser
{
    /// <summary>A larger first value is most likely a mistyped month.</summary>
    private const float MaxFirstValue = 100_000f;

    /// <summary>The furthest month, counted from the first, that a point can sit at.</summary>
    private const int MaxPosition = 2_147_483_589;

    private const int MaxQuotedLength = 60;

    /// <summary>A calendar month, YYYYMM, from 1900 to 2099. One trailing line feed is accepted.</summary>
    [GeneratedRegex(@"\A(?<year>(?:19|20)[0-9]{2})(?<month>0[1-9]|1[0-2])\n?\z")]
    private static partial Regex MonthPattern { get; }

    /// <summary>A number, optionally followed by R (ramp) or / (plateau) and a length in months.</summary>
    [GeneratedRegex(@"\A(?<value>[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+))(?:(?<shape>[Rr/])(?<length>[0-9]+))?\z")]
    private static partial Regex PiecePattern { get; }

    /// <summary>Reads a vector string.</summary>
    /// <param name="text">The string, in the format described on this class.</param>
    /// <param name="defaultAnchorAbsT">
    ///     The first month described, as <c>(year - 1990) * 12 + (month - 1)</c>, when the string doesn't start with one.
    /// </param>
    /// <exception cref="FormatException">
    ///     The string can't be read. The message is written for the person who typed the string.
    /// </exception>
    public static IRateVector Parse(string text, int defaultAnchorAbsT)
    {
        if (string.IsNullOrEmpty(text))
            throw new FormatException("The vector is empty. Enter a number such as 6.0, or a ramp such as 1.0R12,6.0.");

        var pieces = text.Split(',');
        var anchorAbsT = defaultAnchorAbsT;
        List<VectorPoint> points;

        if (MonthPattern.Match(pieces[0]) is { Success: true } month)
        {
            if (pieces.Length == 1)
                throw new FormatException(
                    $"{Quote(text)} is a first month with no values after it. Add them after a comma, such as 202301,6.0.");

            anchorAbsT = (ReadInt(month.Groups["year"]) - 1990) * 12 + ReadInt(month.Groups["month"]) - 1;
            points = ReadPieces(pieces.AsSpan(1));
        }
        else if (pieces.Length == 1 && !PiecePattern.IsMatch(text.Trim()))
        {
            points = ReadSpaceSeparated(text);
        }
        else
        {
            points = ReadPieces(pieces);
        }

        return points.Count == 1
            ? new ConstVector(anchorAbsT, points[0].Value)
            : new PiecewiseLinearVector(anchorAbsT, points);
    }

    private static List<VectorPoint> ReadPieces(ReadOnlySpan<string> pieces)
    {
        var points = new List<VectorPoint>();
        var position = 0L;

        for (var i = 0; i < pieces.Length; i++)
        {
            var piece = pieces[i];
            var trimmed = piece.Trim();
            if (trimmed.Length == 0)
                throw new FormatException(
                    $"A value is missing: {Quote(string.Join(',', pieces))} has a comma with nothing before or after it.");

            var match = PiecePattern.Match(trimmed);
            if (!match.Success)
                throw new FormatException(
                    $"Cannot read {Quote(piece)}. Use a number such as 6.0, a ramp such as 1.0R12 or a plateau such as " +
                    "6.0/12, with no spaces inside it and a comma between pieces.");

            var value = float.Parse(match.Groups["value"].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture);
            AddPoint(points, position, value, piece);

            if (!match.Groups["shape"].Success)
            {
                position++;
                continue;
            }

            if (!int.TryParse(match.Groups["length"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
                throw new FormatException($"The number of months in {Quote(piece)} is too large.");

            if (match.Groups["shape"].ValueSpan is not "/")
            {
                if (i == pieces.Length - 1)
                    throw new FormatException(
                        $"The ramp {Quote(piece)} has nothing to arrive at. Add the final value after a comma, such as 1.0R12,6.0.");
            }
            else if (length > 1)
            {
                AddPoint(points, position + length - 1, value, piece);
            }

            position += length;
        }

        return points;
    }

    /// <summary>
    ///     Reads one number per month. Unlike in the comma form, exponents, NaN and Infinity are accepted here.
    /// </summary>
    private static List<VectorPoint> ReadSpaceSeparated(string text)
    {
        var points = new List<VectorPoint>();

        foreach (var part in text.Split(' '))
        {
            if (part.Length == 0)
                throw new FormatException(
                    $"A value is missing: {Quote(text)} has a space at the start or end, or two spaces in a row.");

            if (!float.TryParse(part, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var value))
                throw new FormatException(
                    $"Cannot read {Quote(part)} as a number. Use numbers separated by commas, such as 5,6,7, a ramp such as " +
                    "1.0R12,6.0 or a plateau such as 6.0/12,8.0.");

            AddPoint(points, points.Count, value, part);
        }

        return points;
    }

    private static void AddPoint(List<VectorPoint> points, long position, float value, string source)
    {
        if (points.Count == 0 && value > MaxFirstValue)
            throw new FormatException(
                $"The first value, {Quote(source)}, is above 100000, so it is most likely a date that isn't one. Write a " +
                "first month as YYYYMM, with a month from 01 to 12, no spaces around it and a comma after it, such as " +
                "202301,6.0.");

        if (position > MaxPosition)
            throw new FormatException($"The vector is too long: {Quote(source)} goes past the last month that can be described.");

        points.Add(new VectorPoint((int)position, value));
    }

    private static int ReadInt(Group digits) =>
        int.Parse(digits.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);

    private static string Quote(string source) =>
        source.Length <= MaxQuotedLength ? $"\"{source}\"" : $"\"{source[..MaxQuotedLength]}...\"";
}

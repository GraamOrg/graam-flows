using System.Globalization;
using GraamFlows.Api.Models;

namespace GraamFlows.Api.Logging;

/// <summary>The pieces of a request's start line: the deal and the scenario it was run at.</summary>
public static class RequestLog
{
    public static string Deal(string? dealName) => string.IsNullOrWhiteSpace(dealName) ? "-" : dealName.Trim();

    /// <summary>
    ///     The scenario as its speeds read: <c>CPR 10 CDR 2 SEV 35</c>. A vector is shown by its length,
    ///     a PolyPaths string as written; delinquency only when stated; per-asset overrides by count.
    /// </summary>
    public static string Scenario(AssumptionsDto? a, int perAssetCount = 0)
    {
        if (a is null)
            return "-";

        var parts = new List<string>
        {
            Speed(a.PrepaymentType, a.Cpr, a.CprVector, a.CprVectorStr),
            Speed(a.DefaultType, a.Cdr, a.CdrVector, a.CdrVectorStr),
            Speed(a.SeverityType == "LossAmount" ? "LOSS$" : "SEV", a.Severity, a.SeverityVector,
                a.SeverityVectorStr)
        };
        if (a.Delinquency != 0 || a.DelinquencyVector is { Length: > 0 } || a.DelinquencyVectorStr is not null)
            parts.Add(Speed("DQ", a.Delinquency, a.DelinquencyVector, a.DelinquencyVectorStr));
        if (perAssetCount > 0)
            parts.Add($"+{perAssetCount:N0} per-asset");
        return string.Join(' ', parts);
    }

    private static string Speed(string label, double scalar, double[]? vector, string? vectorStr)
    {
        if (vector is { Length: > 0 })
            return $"{label} vec[{vector.Length}]";
        if (!string.IsNullOrWhiteSpace(vectorStr))
            return $"{label} {vectorStr}";
        return $"{label} {scalar.ToString("0.##", CultureInfo.InvariantCulture)}";
    }
}

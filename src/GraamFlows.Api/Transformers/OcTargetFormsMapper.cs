using GraamFlows.Api.Models;
using GraamFlows.Objects.DataObjects;

namespace GraamFlows.Api.Transformers;

/// <summary>
///     Maps the optional forms of an <c>ocTarget</c> (<c>capAmt</c>, <c>subtractAmt</c>,
///     <c>minimumAmt</c>, <c>afterPaidInFull</c>, <c>afterDate</c>, <c>targetPctOfPool</c>) onto <see cref="OcTargetConfig" />. Shared by the API controller and the
///     CLI runner, as <see cref="YsocMapper" /> is, so neither drops one. A form that cannot be read is
///     refused, never run as if the deal had stated none.
/// </summary>
public static class OcTargetFormsMapper
{
    public static OcTargetConfig Apply(OcTargetConfig config, OcTargetDto dto, IEnumerable<string> trancheNames,
        string dealName)
    {
        string Fail(string what) => throw new InvalidOperationException($"Deal {dealName}: ocTarget.{what}");

        if (dto.SubtractAmt is { } sub && (double.IsNaN(sub) || sub < 0))
            Fail($"subtractAmt is {sub}. It is the dollars taken off the target: zero or more.");
        if (dto.MinimumAmt is { } min && (double.IsNaN(min) || min < 0))
            Fail($"minimumAmt is {min}. It is the least the target is, in dollars: zero or more.");

        if (dto.CapAmt is { } cap && (double.IsNaN(cap) || cap < 0))
            Fail($"capAmt is {cap}. It is the most the target is, in dollars: zero or more.");

        OcTargetStepDown? stepDown = null;
        if (dto.AfterPaidInFull != null)
        {
            var classes = (dto.AfterPaidInFull.Classes ?? new List<string>())
                .Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
            if (classes.Count == 0)
                Fail("afterPaidInFull names no class. Name the classes whose payment in full steps the target.");
            var known = new HashSet<string>(trancheNames, StringComparer.OrdinalIgnoreCase);
            var unknown = classes.Where(c => !known.Contains(c)).ToList();
            if (unknown.Count > 0)
                Fail($"afterPaidInFull names {string.Join(", ", unknown)}, which the deal does not have.");
            var pct = dto.AfterPaidInFull.TargetPct;
            if (double.IsNaN(pct) || pct < 0 || pct > 1)
                Fail($"afterPaidInFull.targetPct is {pct}. A target share is a fraction from 0 to 1 (0.13 = 13%).");
            stepDown = new OcTargetStepDown { Classes = classes, TargetPct = pct };
        }

        if (dto.AfterDate != null)
        {
            if (stepDown != null)
                Fail("afterDate and afterPaidInFull are both stated. The target steps on one or the other.");
            if (dto.AfterDate.Date == null)
                Fail("afterDate has no date. Name the date after which the share applies.");
            var pct = dto.AfterDate.TargetPct;
            if (double.IsNaN(pct) || pct < 0 || pct > 1)
                Fail($"afterDate.targetPct is {pct}. A target share is a fraction from 0 to 1 (0.0225 = 2.25%).");
            stepDown = new OcTargetStepDown { AfterDate = dto.AfterDate.Date, TargetPct = pct };
        }

        return config with
        {
            SubtractAmt = dto.SubtractAmt ?? 0,
            MinimumAmt = dto.MinimumAmt,
            CapAmt = dto.CapAmt,
            StepDown = stepDown,
            TargetPctOfPool = dto.TargetPctOfPool ?? false
        };
    }
}

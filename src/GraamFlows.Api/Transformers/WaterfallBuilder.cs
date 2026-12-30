using System.Text.Json;
using GraamFlows.Api.Models;

namespace GraamFlows.Api.Transformers;

/// <summary>
///     Transforms structured waterfall definitions into PayRule DSL strings.
///     This enables LLMs to generate structured JSON instead of DSL formulas.
/// </summary>
public static class WaterfallBuilder
{
    /// <summary>
    ///     Emits a name as a single-quoted DSL string literal with any embedded quote escaped
    ///     (<c>'</c> → <c>''</c>). Tranche, trigger and variable names reach the interpreter as this
    ///     bound string argument, so a name can never break out of the literal and alter the formula's
    ///     structure — the quote-injection vector is eliminated at the source rather than relying on
    ///     the parser to reject the malformed result. For every legitimate (quote-free) name this is
    ///     exactly <c>'name'</c>, unchanged from before.
    /// </summary>
    private static string Q(string? name) => "'" + (name ?? string.Empty).Replace("'", "''") + "'";

    /// <summary>
    ///     Generates PayRule DTOs from a structured waterfall definition
    /// </summary>
    public static List<PayRuleDto> BuildPayRules(WaterfallStructureDto waterfall, string groupName = "GROUP_1")
    {
        var rules = new List<PayRuleDto>();
        var priority = 0;

        // Process scheduled principal
        if (waterfall.ScheduledPrincipal != null)
            rules.AddRange(BuildPrincipalRules(
                waterfall.ScheduledPrincipal,
                "Sched",
                "SET_SCHED_STRUCT",
                groupName,
                ref priority));

        // Process unscheduled principal
        var unschedPrincipal = ResolveWaterfallPrincipal(waterfall.UnscheduledPrincipal, waterfall.ScheduledPrincipal);
        if (unschedPrincipal != null)
            rules.AddRange(BuildPrincipalRules(
                unschedPrincipal,
                "Prepay",
                "SET_PREPAY_STRUCT",
                groupName,
                ref priority));

        // Process recovery principal
        var recovPrincipal = ResolveWaterfallPrincipal(waterfall.RecoveryPrincipal, waterfall.ScheduledPrincipal);
        if (recovPrincipal != null)
            rules.AddRange(BuildPrincipalRules(
                recovPrincipal,
                "Recov",
                "SET_RECOV_STRUCT",
                groupName,
                ref priority));

        // Process reserve principal
        if (waterfall.ReservePrincipal != null)
        {
            var structDsl = BuildStructureDsl(waterfall.ReservePrincipal);
            rules.Add(new PayRuleDto
            {
                RuleName = "ReserveStruct",
                ClassGroupName = groupName,
                Formula = $"SET_RESERVE_STRUCT({structDsl})",
                Priority = priority++
            });
        }

        return rules;
    }

    private static WaterfallPrincipalDto? ResolveWaterfallPrincipal(object? principal, WaterfallPrincipalDto? scheduled)
    {
        if (principal == null) return null;

        // Check if it's "same" (use scheduled principal structure)
        if (principal is string s && s.Equals("same", StringComparison.OrdinalIgnoreCase)) return scheduled;

        // Check if it's a JsonElement (from JSON deserialization)
        if (principal is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String &&
                element.GetString()?.Equals("same", StringComparison.OrdinalIgnoreCase) == true)
                return scheduled;

            // Deserialize as WaterfallPrincipalDto
            return JsonSerializer.Deserialize<WaterfallPrincipalDto>(element.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }

        // Already the right type
        if (principal is WaterfallPrincipalDto dto) return dto;

        return null;
    }

    private static List<PayRuleDto> BuildPrincipalRules(
        WaterfallPrincipalDto principal,
        string prefix,
        string setStructFunc,
        string groupName,
        ref int priority)
    {
        var rules = new List<PayRuleDto>();

        // If there's a trigger condition, generate conditional rules
        if (principal.OnTriggerFail != null && principal.Default != null)
        {
            var triggerNames = string.Join(",", principal.OnTriggerFail.Triggers);
            var passedDsl = BuildStructureDsl(principal.Default);
            var failedDsl = BuildStructureDsl(principal.OnTriggerFail.Structure!);

            // Rule for when triggers pass
            rules.Add(new PayRuleDto
            {
                RuleName = $"{prefix}PrinPass",
                ClassGroupName = groupName,
                Formula = $"if (PASSED({Q(triggerNames)})) {setStructFunc}({passedDsl})",
                Priority = priority++
            });

            // Rule for when triggers fail
            rules.Add(new PayRuleDto
            {
                RuleName = $"{prefix}PrinFail",
                ClassGroupName = groupName,
                Formula = $"if (FAILED({Q(triggerNames)})) {setStructFunc}({failedDsl})",
                Priority = priority++
            });
        }
        else if (principal.Default != null)
        {
            // Simple unconditional structure
            var structDsl = BuildStructureDsl(principal.Default);
            rules.Add(new PayRuleDto
            {
                RuleName = $"{prefix}Struct",
                ClassGroupName = groupName,
                Formula = $"{setStructFunc}({structDsl})",
                Priority = priority++
            });
        }

        return rules;
    }

    /// <summary>
    ///     Converts a PayableStructureDto to DSL string format
    /// </summary>
    public static string BuildStructureDsl(PayableStructureDto structure)
    {
        switch (structure.Type.ToUpperInvariant())
        {
            case "SEQ":
                return BuildSeqDsl(structure);
            case "PRORATA":
                return BuildProrataDsl(structure);
            case "SINGLE":
                return BuildSingleDsl(structure);
            case "SHIFTI":
                return BuildShiftiDsl(structure);
            case "ACCRETE":
                return BuildAccreteDsl(structure);
            case "CSCAP":
                return BuildCscapDsl(structure);
            case "TARGET":
                return BuildTargetDsl(structure);
            case "FIXED":
                return BuildFixedDsl(structure);
            case "SPLIT":
                return BuildSplitDsl(structure);
            case "SUBGROUP_SPLIT":
                return BuildSubgroupSplitDsl(structure);
            case "SEGMENT":
                return BuildSegmentDsl(structure);
            case "FORCE_PAYDOWN":
                return BuildForcePaydownDsl(structure);
            case "PAC":
                return BuildPacDsl(structure);
            case "SPAC":
                return BuildSpacDsl(structure);
            default:
                throw new ArgumentException($"Unknown structure type: {structure.Type}");
        }
    }

    private static string BuildSeqDsl(PayableStructureDto structure)
    {
        var children = new List<string>();

        if (structure.Children != null)
            children.AddRange(structure.Children.Select(BuildStructureDsl));
        else if (structure.Tranches != null)
            // Shorthand: list of tranches becomes SINGLE for each
            children.AddRange(structure.Tranches.Select(t => $"SINGLE({Q(t)})"));

        return $"SEQ({string.Join(", ", children)})";
    }

    private static string BuildProrataDsl(PayableStructureDto structure)
    {
        // Check for shorthand tranches list
        if (structure.Tranches != null && structure.Tranches.Count > 0)
        {
            // One escaped quoted string per tranche, matching PRORATA('A1','A2','A3'): each name is
            // a separate bound string argument (preserving the original overload and exact format),
            // escaped as data.
            var trancheList = string.Join(",", structure.Tranches.Select(Q));
            return $"PRORATA({trancheList})";
        }

        // Full children structure
        if (structure.Children != null)
        {
            var children = structure.Children.Select(BuildStructureDsl);
            return $"PRORATA({string.Join(", ", children)})";
        }

        return "PRORATA()";
    }

    /// <summary>
    ///     SPLIT: principal by fixed shares, ``SPLIT('30.0074920518,69.9925079482', leg1, leg2)``. A
    ///     split with no legs, or not one share per leg, is refused here; shares that do not total
    ///     100 are refused by the engine.
    /// </summary>
    private static string BuildSplitDsl(PayableStructureDto structure)
    {
        var legs = structure.Children ?? new List<PayableStructureDto>();
        var shares = structure.Shares ?? new List<double>();
        if (legs.Count == 0 || legs.Count != shares.Count)
            throw new InvalidOperationException(
                $"A SPLIT states {shares.Count} shares for {legs.Count} legs; state one share per child.");
        var text = string.Join(",", shares.Select(s => s.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
        return $"SPLIT('{text}', {string.Join(", ", legs.Select(BuildStructureDsl))})";
    }

    /// <summary>
    ///     SUBGROUP_SPLIT: principal by each subgroup's principal,
    ///     ``SUBGROUP_SPLIT('12A=75;12B=75|12A=25;12B=25', leg1, leg2)``. A split with no legs, or not
    ///     one set of shares per leg, is refused here; shares of a subgroup that do not total 100
    ///     are refused by the engine.
    /// </summary>
    private static string BuildSubgroupSplitDsl(PayableStructureDto structure)
    {
        var legs = structure.Children ?? new List<PayableStructureDto>();
        var shares = structure.SubgroupShares ?? new List<Dictionary<string, double>>();
        if (legs.Count == 0 || legs.Count != shares.Count)
            throw new InvalidOperationException(
                $"A SUBGROUP_SPLIT states {shares.Count} sets of shares for {legs.Count} legs; state one per child.");
        if (shares.SelectMany(s => s.Keys).Any(k => string.IsNullOrWhiteSpace(k) || k.IndexOfAny(new[] { '=', ';', '|', '\'' }) >= 0))
            throw new InvalidOperationException("A SUBGROUP_SPLIT names a subgroup by its designation, as '12A'.");
        var text = string.Join("|", shares.Select(s => string.Join(";",
            s.Select(kv => $"{kv.Key}={kv.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}"))));
        return $"SUBGROUP_SPLIT('{text}', {string.Join(", ", legs.Select(BuildStructureDsl))})";
    }

    /// <summary>
    ///     SEGMENT: a part of some classes' principal paid by name, its payments allocated by its one child,
    ///     ``SEGMENT('1', 6000000, structure)``.
    /// </summary>
    private static string BuildSegmentDsl(PayableStructureDto structure)
    {
        if (string.IsNullOrWhiteSpace(structure.Segment) || structure.SegmentBalance is not { } balance)
            throw new InvalidOperationException("A SEGMENT states its name (segment) and its balance (segmentBalance).");
        if (structure.Children is not { Count: 1 } children)
            throw new InvalidOperationException(
                $"Segment {structure.Segment} states {structure.Children?.Count ?? 0} children; state the one " +
                "structure its payments are allocated by.");
        var text = balance.ToString("0.0#########", System.Globalization.CultureInfo.InvariantCulture);
        return $"SEGMENT({Q(structure.Segment)}, {text}, {BuildStructureDsl(children[0])})";
    }

    private static string BuildSingleDsl(PayableStructureDto structure)
    {
        var tranche = structure.Tranche ?? structure.Tranches?.FirstOrDefault() ?? "";
        return $"SINGLE({Q(tranche)})";
    }

    private static string BuildShiftiDsl(PayableStructureDto structure)
    {
        string shiftParam;
        if (!string.IsNullOrEmpty(structure.ShiftVariable))
            shiftParam = Q(structure.ShiftVariable);
        else
            shiftParam = structure.ShiftPercent?.ToString("0.####") ?? "0";

        var seniors = structure.Seniors != null ? BuildStructureDsl(structure.Seniors) : "SINGLE('')";
        var subs = structure.Subordinates != null ? BuildStructureDsl(structure.Subordinates) : "SINGLE('')";

        return $"SHIFTI({shiftParam}, {seniors}, {subs})";
    }

    /// <summary>
    ///     Builds ACCRETE DSL for OC tranche balance accretion (Auto ABS excess step)
    /// </summary>
    private static string BuildAccreteDsl(PayableStructureDto structure)
    {
        var tranche = structure.Tranche ?? structure.Tranches?.FirstOrDefault() ?? "";
        return $"ACCRETE({Q(tranche)})";
    }

    /// <summary>
    ///     Builds TARGET DSL: TARGET('variable', primary, cap) — the primary leg paid down to the
    ///     variable's balance, the rest to the cap leg.
    /// </summary>
    private static string BuildTargetDsl(PayableStructureDto structure)
    {
        if (string.IsNullOrEmpty(structure.TargetVariable))
            throw new ArgumentException("TARGET structure requires targetVariable");
        var primary = structure.Primary != null ? BuildStructureDsl(structure.Primary) : "SINGLE('')";
        var cap = structure.Cap != null ? BuildStructureDsl(structure.Cap) : "SINGLE('')";
        return $"TARGET({Q(structure.TargetVariable)}, {primary}, {cap})";
    }

    /// <summary>
    ///     Builds CSCAP DSL: CSCAP('variable', primary, cap) or CSCAP(0.055, primary, cap)
    /// </summary>
    private static string BuildCscapDsl(PayableStructureDto structure)
    {
        string capParam;
        if (!string.IsNullOrEmpty(structure.CapVariable))
            capParam = Q(structure.CapVariable);
        else
            capParam = structure.CapPercent?.ToString("0.####") ?? "0";

        var primary = structure.Primary != null ? BuildStructureDsl(structure.Primary) : "SINGLE('')";
        var cap = structure.Cap != null ? BuildStructureDsl(structure.Cap) : "SINGLE('')";

        return $"CSCAP({capParam}, {primary}, {cap})";
    }

    /// <summary>
    ///     Builds FIXED DSL: FIXED('variable', primary, overflow) or FIXED(12345, primary, overflow)
    /// </summary>
    private static string BuildFixedDsl(PayableStructureDto structure)
    {
        string fixedParam;
        if (!string.IsNullOrEmpty(structure.FixedVariable))
            fixedParam = Q(structure.FixedVariable);
        else
            fixedParam = structure.FixedAmount?.ToString("0.####") ?? "0";

        var primary = structure.Primary != null ? BuildStructureDsl(structure.Primary) : "SINGLE('')";
        var overflow = structure.Overflow != null ? BuildStructureDsl(structure.Overflow) : "SINGLE('')";

        return $"FIXED({fixedParam}, {primary}, {overflow})";
    }

    /// <summary>
    ///     Builds FORCE_PAYDOWN DSL: FORCE_PAYDOWN(forced, support)
    /// </summary>
    private static string BuildForcePaydownDsl(PayableStructureDto structure)
    {
        var forced = structure.Forced != null ? BuildStructureDsl(structure.Forced) : "SINGLE('')";
        var support = structure.Support != null ? BuildStructureDsl(structure.Support) : "SINGLE('')";

        return $"FORCE_PAYDOWN({forced}, {support})";
    }

    /// <summary>
    ///     Builds SPAC DSL: SPAC('scheduleVariable', child), a leg paid down to the variable's balance and
    ///     held there ("to B, until the Class Principal Balance of B is reduced to $11,000,000",
    ///     graam-harmony#6682). Its room is its balance above the hold, so the SPLIT or SEQ above it pays
    ///     the rest elsewhere.
    /// </summary>
    private static string BuildSpacDsl(PayableStructureDto structure)
    {
        if (string.IsNullOrWhiteSpace(structure.ScheduleVariable))
            throw new ArgumentException(
                "A SPAC structure requires a scheduleVariable (the balance its leg is paid down to and held at).");
        if (structure.Children is not { Count: 1 })
            throw new ArgumentException("A SPAC structure holds one payable: state it as its only child.");
        return $"SPAC({Q(structure.ScheduleVariable)}, {BuildStructureDsl(structure.Children[0])})";
    }

    /// <summary>
    ///     Builds PAC DSL: PAC('scheduleVariable', senior, support). The schedule is a balance,
    ///     not an amount, so a PAC without one has nothing to amortize toward and is rejected
    ///     rather than paid as a plain sequential pair.
    /// </summary>
    private static string BuildPacDsl(PayableStructureDto structure)
    {
        if (string.IsNullOrWhiteSpace(structure.ScheduleVariable))
            throw new ArgumentException("A PAC structure requires a scheduleVariable (the planned balance).");
        if (structure.Senior == null || structure.Support == null)
            throw new ArgumentException("A PAC structure requires both a senior and a support payable.");

        var senior = BuildStructureDsl(structure.Senior);
        var support = BuildStructureDsl(structure.Support);
        return $"PAC({Q(structure.ScheduleVariable)}, {senior}, {support})";
    }
}
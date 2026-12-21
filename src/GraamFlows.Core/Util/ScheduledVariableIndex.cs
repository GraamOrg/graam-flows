using System.Runtime.CompilerServices;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Util.Functions;

namespace GraamFlows.Util;

/// <summary>
///     A deal's scheduled variables by name, each a ready <see cref="ScheduledVariableFunction" />,
///     built once per deal on the first lookup.
/// </summary>
/// <remarks>
///     A formula's <c>VAR('NAME')</c> used to scan every scheduled variable of the deal and sort the
///     matches into a new function on each call: once per class, per formula, per period. An agency
///     CMO states its PAC/TAC schedules as scheduled variables (1,809 rows on GNMA 2024-118), and the
///     scan was half the engine's time on such a deal. The names match as before (culture-invariant,
///     case-sensitive) and each function holds its rows in the order the deal lists them, so the
///     function, and every value it returns, is the one the scan built.
///
///     The deal's scheduled variables are filled when the request is read and never change during a
///     run, so the index is never stale.
/// </remarks>
public static class ScheduledVariableIndex
{
    private static readonly ConditionalWeakTable<IDeal, Dictionary<string, ScheduledVariableFunction>> Indexes = new();

    /// <summary>The function of the scheduled variable <paramref name="varName" />, or null when the deal states none.</summary>
    public static ScheduledVariableFunction? Find(IDeal deal, string varName)
    {
        var index = Indexes.GetValue(deal, Build);
        return index.TryGetValue(varName, out var fn) ? fn : null;
    }

    /// <summary>True when the deal states a scheduled variable <paramref name="varName" />.</summary>
    public static bool Contains(IDeal deal, string varName) => Find(deal, varName) != null;

    private static Dictionary<string, ScheduledVariableFunction> Build(IDeal deal)
    {
        var rows = new Dictionary<string, List<IScheduledVariable>>(StringComparer.InvariantCulture);
        foreach (var sv in deal.ScheduledVariables)
        {
            if (sv.ScheduleVariableName == null)
                continue;
            if (!rows.TryGetValue(sv.ScheduleVariableName, out var list))
                rows[sv.ScheduleVariableName] = list = new List<IScheduledVariable>();
            list.Add(sv);
        }

        return rows.ToDictionary(kv => kv.Key, kv => ScheduledVariableFunction.FromScheduleVariables(kv.Value.ToArray()),
            StringComparer.InvariantCulture);
    }
}

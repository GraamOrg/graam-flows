using System.Text.RegularExpressions;
using GraamFlows.Objects.DataObjects;

namespace GraamFlows.RulesEngine;

/// <summary>
///     Derives the stable per-deal name of each pay rule, trigger and tranche-coupon formula. These
///     names key the <see cref="Interpreter.FormulaRegistry" /> (and are what the executors ask for).
///
///     This type used to also compile formulas: it string-concatenated request-supplied pay-rule,
///     trigger and coupon formulas into C# and had Roslyn emit and load an assembly per deal — a
///     remote-code-execution hole. That compilation, the raw-IL <c>deal.EncodedRules</c> loader, and
///     the Roslyn dependency have been removed; formulas are now evaluated by a tree-walking
///     interpreter that never turns request text into code.
/// </summary>
public static class RulesBuilder
{
    private static readonly Regex RuleNameRegex = new("[^0-9a-zA-Z]+");

    public static string GetRuleName(IPayRule payRule)
    {
        var dealName = RuleNameRegex.Replace(payRule.DealName, "");
        var ruleName = RuleNameRegex.Replace(payRule.RuleName, "");
        var classGroupName = RuleNameRegex.Replace(payRule.ClassGroupName, "_");
        return $"rule_{dealName}_{classGroupName}_{ruleName}";
    }

    public static string GetTriggerName(IDealTrigger trigger)
    {
        var dealName = RuleNameRegex.Replace(trigger.DealName, "");
        var triggerName = RuleNameRegex.Replace(trigger.TriggerName, "");
        return $"trigger_{dealName}_{trigger.GroupNum}_{triggerName}";
    }

    public static string GetTrancheCpnFormulaName(ITranche tranche)
    {
        var dealName = RuleNameRegex.Replace(tranche.DealName, "");
        var trancheName = RuleNameRegex.Replace(tranche.TrancheName, "");
        return $"trancheCpnFormula_{dealName}_{trancheName}";
    }
}

using System.Globalization;
using System.Runtime.CompilerServices;
using GraamFlows.Objects.DataObjects;
using GraamFlows.RulesEngine.Interpreter;
using GraamFlows.Triggers;
using GraamFlows.Util;
using GraamFlows.Waterfall;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.RulesEngine;

/// <summary>
///     The interpreter-backed <see cref="IFormulaExecutor" />. It replaces the former GenericExecutor
///     (which compiled and reflection-invoked request-derived C#) with a tree-walking evaluator over a
///     plain <see cref="RulesHost" /> instance. No formula text is ever compiled or loaded as code — the
///     RCE closed by this change — yet the finance semantics are unchanged: every DSL call lands on the
///     same RulesHost method the compiled path invoked, and state is carried on the same RulesHost
///     instance through <see cref="Reset" />/<see cref="ResetTrancheFormulas" />.
/// </summary>
public sealed class InterpreterExecutor : IFormulaExecutor
{
    // Parsed ASTs depend only on the deal's formula text, so cache one registry per deal across the
    // several executors a run creates (the waterfall executor plus each formula trigger).
    private static readonly ConditionalWeakTable<IDeal, FormulaRegistry> RegistryByDeal = new();

    private readonly IDeal _deal;
    private readonly RulesHost _host = new();
    private readonly FormulaRegistry _registry;
    private readonly FormulaInterpreter _interpreter;
    private bool _ignoreFormulaReset;

    public InterpreterExecutor(IDeal deal)
    {
        // Defense in depth: the raw-IL rule path (deal.EncodedRules) loaded an arbitrary assembly
        // from deal bytes — a remote-code-execution primitive. No request DTO sets it; a deal that
        // nonetheless carries it is refused rather than executed.
        if (deal.EncodedRules != null)
            throw new NotSupportedException(
                "deal.EncodedRules (precompiled rule IL) is not supported: loading request-derived " +
                "assembly bytes is a remote-code-execution risk. Provide formulas as DSL text instead.");

        _deal = deal;
        _registry = RegistryByDeal.GetValue(deal, FormulaRegistry.Build);
        _interpreter = new FormulaInterpreter(_host);
    }

    public void Reset(RulesResults rulesResults, List<TriggerValue> triggerResults, DynamicGroup dynGroup,
        PeriodCashflows periodCf, IEnumerable<DynamicClass> payRuleClass)
    {
        _host.Reset(rulesResults, triggerResults, dynGroup, periodCf, payRuleClass);
    }

    public void ResetTrancheFormulas(DynamicTranche dynamicTranche, IRateProvider rateProvider, DateTime cfDate,
        IEnumerable<DynamicTranche> allTranches)
    {
        if (_ignoreFormulaReset)
            return;
        try
        {
            _host.ResetTrancheFormulas(dynamicTranche, rateProvider, cfDate, allTranches);
        }
        catch (Exception)
        {
            _ignoreFormulaReset = true;
            // do nothing, backwards compatibility (preserves the former executor's behavior)
        }
    }

    public double EvaluateDouble(string functionName)
    {
        var result = EvaluateUnknown(functionName);
        return result switch
        {
            double d => d,
            long l => l,
            null => throw new DealModelingException(_deal.DealName,
                $"Formula '{functionName}' produced no value where a number was required."),
            _ => Convert.ToDouble(result, CultureInfo.InvariantCulture)
        };
    }

    public object EvaluateUnknown(string functionName)
    {
        if (!_registry.TryGet(functionName, out var formula))
            throw new DealModelingException(_deal.DealName, $"Unable to execute rule {functionName}");

        if (formula.Shape == FormulaShape.StatementBody)
        {
            _interpreter.ExecuteStatements(formula.Statements!);
            return null;
        }

        return _interpreter.EvaluateExpression(formula.Expression!);
    }
}

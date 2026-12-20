using System.Collections.Concurrent;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.RulesEngine.Interpreter;

public enum FormulaShape
{
    /// <summary>A pay-rule / FORMULA_VOID body: one or more statements, evaluated for side effects.</summary>
    StatementBody,

    /// <summary>A single expression whose value is returned (condition / value / string / coupon).</summary>
    Expression
}

/// <summary>A parsed formula: the AST plus whether it is a statement body or a value expression.</summary>
public sealed class CompiledFormula
{
    private CompiledFormula(FormulaShape shape, IReadOnlyList<FormulaStmt>? statements, FormulaExpr? expression)
    {
        Shape = shape;
        Statements = statements;
        Expression = expression;
    }

    public FormulaShape Shape { get; }
    public IReadOnlyList<FormulaStmt>? Statements { get; }
    public FormulaExpr? Expression { get; }

    private static readonly ConcurrentDictionary<string, CompiledFormula> Cache = new();

    /// <summary>Parses (and caches) a formula. ASTs are immutable and keyed by shape+text, so the
    /// same formula string is parsed once across all deals.</summary>
    public static CompiledFormula Parse(string formula, FormulaShape shape)
    {
        return Cache.GetOrAdd($"{(int)shape}\u0001{formula}", _ => shape == FormulaShape.StatementBody
            ? new CompiledFormula(shape, FormulaParser.ParseStatements(formula), null)
            : new CompiledFormula(shape, null, FormulaParser.ParseExpression(formula)));
    }
}

/// <summary>
///     Maps each deal's generated rule / trigger / coupon name to its parsed formula. This is the
///     interpreter's analogue of the per-deal compiled assembly: the same pay-rule, trigger and
///     coupon inputs the removed Roslyn path concatenated into C#, parsed into ASTs instead. The
///     same empty-formula validation is applied here, with identical messages, so bad input is
///     still reported the same way.
/// </summary>
public sealed class FormulaRegistry
{
    private readonly IReadOnlyDictionary<string, CompiledFormula> _byName;

    private FormulaRegistry(IReadOnlyDictionary<string, CompiledFormula> byName) => _byName = byName;

    public bool TryGet(string name, out CompiledFormula formula) => _byName.TryGetValue(name, out formula!);

    public static FormulaRegistry Build(IDeal deal) =>
        Build(deal.PayRules, deal.DealTriggers, deal.Tranches);

    public static FormulaRegistry Build(IList<IPayRule> payRules, IList<IDealTrigger> triggers, IList<ITranche> tranches)
    {
        var map = new Dictionary<string, CompiledFormula>();

        foreach (var rule in payRules)
        {
            if (string.IsNullOrWhiteSpace(rule.Formula))
                throw new RulesCompilationException(
                    $"Pay rule '{rule.RuleName}' (class group '{rule.ClassGroupName}') has no formula. " +
                    "Provide a non-empty 'formula' expression for this rule.");
            Add(map, RulesBuilder.GetRuleName(rule), $"pay rule '{rule.RuleName}' (class group '{rule.ClassGroupName}')",
                CompiledFormula.Parse(rule.Formula, FormulaShape.StatementBody));
        }

        foreach (var trigger in triggers)
        {
            var isFormulaTrigger = trigger.TriggerType is "FORMULA_VOID" or "FORMULA_CONDITION"
                or "FORMULA_CONDITION_STICKY" or "FORMULA_VALUE" or "FORMULA_VALUE_STR";
            if (!isFormulaTrigger)
                continue;
            if (string.IsNullOrWhiteSpace(trigger.TriggerFormula))
                throw new RulesCompilationException(
                    $"Trigger '{trigger.TriggerName}' has triggerType='{trigger.TriggerType}' but no triggerFormula. " +
                    "Provide a 'triggerFormula' expression, or change the trigger type.");

            var shape = trigger.TriggerType == "FORMULA_VOID" ? FormulaShape.StatementBody : FormulaShape.Expression;
            Add(map, RulesBuilder.GetTriggerName(trigger), $"trigger '{trigger.TriggerName}'",
                CompiledFormula.Parse(trigger.TriggerFormula, shape));
        }

        foreach (var tranche in tranches.Where(t => t.CouponTypeEnum == CouponType.Formula))
        {
            if (string.IsNullOrWhiteSpace(tranche.CouponFormula))
                throw new RulesCompilationException(
                    $"Tranche '{tranche.TrancheName}' has couponType='Formula' but couponFormula is null/empty. " +
                    "Provide a 'couponFormula' expression, or change couponType " +
                    "(e.g. 'Fixed' with a 'fixedCoupon', 'Floating' with a floater index/spread, or 'TrancheWac').");
            Add(map, RulesBuilder.GetTrancheCpnFormulaName(tranche), $"tranche '{tranche.TrancheName}'",
                CompiledFormula.Parse(tranche.CouponFormula, FormulaShape.Expression));
        }

        return new FormulaRegistry(map);
    }

    /// <summary>
    ///     Two formulas whose names reduce to the same function name (they differ only in characters
    ///     the name drops, e.g. 'A-1' and 'A1') would otherwise overwrite each other, and the deal would
    ///     run the wrong formula without a word. The compiled path refused such a deal (a duplicate
    ///     method); so does this.
    /// </summary>
    private static void Add(Dictionary<string, CompiledFormula> map, string name, string what, CompiledFormula formula)
    {
        if (!map.TryAdd(name, formula))
            throw new RulesCompilationException(
                $"The {what} has the same formula name ('{name}') as another formula of the deal: their names " +
                "differ only in characters a formula name drops. Rename one of them.");
    }
}

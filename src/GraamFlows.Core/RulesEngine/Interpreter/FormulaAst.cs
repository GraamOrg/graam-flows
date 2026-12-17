namespace GraamFlows.RulesEngine.Interpreter;

// Abstract syntax tree for the waterfall formula DSL. The tree is a pure, immutable
// description of a formula; it holds no engine state and never generates or loads code.
// A FormulaInterpreter walks it against a RulesHost instance.

public abstract class FormulaExpr
{
}

/// <summary>A numeric literal. C# distinguishes int and double arithmetic (integer division
/// truncates); we carry both so the interpreter can reproduce C# numeric promotion exactly.</summary>
public sealed class NumberLiteral : FormulaExpr
{
    public NumberLiteral(double value, bool isIntegral, long integralValue)
    {
        Value = value;
        IsIntegral = isIntegral;
        IntegralValue = integralValue;
    }

    public double Value { get; }
    public bool IsIntegral { get; }
    public long IntegralValue { get; }
}

public sealed class StringLiteral : FormulaExpr
{
    public StringLiteral(string value) => Value = value;
    public string Value { get; }
}

public sealed class BoolLiteral : FormulaExpr
{
    public BoolLiteral(bool value) => Value = value;
    public bool Value { get; }
}

public sealed class NullLiteral : FormulaExpr
{
    public static readonly NullLiteral Instance = new();
}

/// <summary>A bare name: a RulesHost field/property (eff_wac, curr_year, sofr_30avg, ...).</summary>
public sealed class Identifier : FormulaExpr
{
    public Identifier(string name) => Name = name;
    public string Name { get; }
}

public sealed class UnaryExpr : FormulaExpr
{
    public UnaryExpr(string op, FormulaExpr operand)
    {
        Op = op;
        Operand = operand;
    }

    public string Op { get; }           // "-" or "!"
    public FormulaExpr Operand { get; }
}

public sealed class BinaryExpr : FormulaExpr
{
    public BinaryExpr(string op, FormulaExpr left, FormulaExpr right)
    {
        Op = op;
        Left = left;
        Right = right;
    }

    public string Op { get; }           // + - * / % < <= > >= == !=
    public FormulaExpr Left { get; }
    public FormulaExpr Right { get; }
}

/// <summary>Short-circuiting && / || — a separate node so evaluation never touches the
/// right operand when the left settles the result (C# short-circuit semantics).</summary>
public sealed class LogicalExpr : FormulaExpr
{
    public LogicalExpr(string op, FormulaExpr left, FormulaExpr right)
    {
        Op = op;
        Left = left;
        Right = right;
    }

    public string Op { get; }           // "&&" or "||"
    public FormulaExpr Left { get; }
    public FormulaExpr Right { get; }
}

public sealed class TernaryExpr : FormulaExpr
{
    public TernaryExpr(FormulaExpr condition, FormulaExpr whenTrue, FormulaExpr whenFalse)
    {
        Condition = condition;
        WhenTrue = whenTrue;
        WhenFalse = whenFalse;
    }

    public FormulaExpr Condition { get; }
    public FormulaExpr WhenTrue { get; }
    public FormulaExpr WhenFalse { get; }
}

/// <summary>A DSL function call, e.g. SINGLE('A'), SEQ(a, b), MIN(x, y). Dispatched to a
/// RulesHost method of the same name by the interpreter's overload resolver.</summary>
public sealed class CallExpr : FormulaExpr
{
    public CallExpr(string name, IReadOnlyList<FormulaExpr> args)
    {
        Name = name;
        Args = args;
    }

    public string Name { get; }
    public IReadOnlyList<FormulaExpr> Args { get; }
}

/// <summary>Member access on a call/identifier result, e.g. CLASS('A').cs — reads a public
/// field/property by name. Not emitted by the current generators, but part of the compiled
/// grammar, so supported for fidelity.</summary>
public sealed class MemberExpr : FormulaExpr
{
    public MemberExpr(FormulaExpr target, string name)
    {
        Target = target;
        Name = name;
    }

    public FormulaExpr Target { get; }
    public string Name { get; }
}

public abstract class FormulaStmt
{
}

public sealed class ExprStmt : FormulaStmt
{
    public ExprStmt(FormulaExpr expr) => Expr = expr;
    public FormulaExpr Expr { get; }
}

public sealed class IfStmt : FormulaStmt
{
    public IfStmt(FormulaExpr condition, FormulaStmt then, FormulaStmt? @else)
    {
        Condition = condition;
        Then = then;
        Else = @else;
    }

    public FormulaExpr Condition { get; }
    public FormulaStmt Then { get; }
    public FormulaStmt? Else { get; }
}

public sealed class BlockStmt : FormulaStmt
{
    public BlockStmt(IReadOnlyList<FormulaStmt> statements) => Statements = statements;
    public IReadOnlyList<FormulaStmt> Statements { get; }
}

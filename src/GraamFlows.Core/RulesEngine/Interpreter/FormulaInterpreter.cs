using System.Reflection;
using System.Runtime.CompilerServices;

namespace GraamFlows.RulesEngine.Interpreter;

/// <summary>
///     Evaluates a parsed formula AST against a <see cref="RulesHost" /> instance. It is a pure
///     tree-walker: arithmetic is performed on .NET <c>double</c>/<c>long</c> values matching C#
///     numeric promotion (integer division truncates; mixed int/double promotes to double), the
///     logical operators short-circuit, and every function call is dispatched to a RulesHost method
///     through <see cref="RulesHostDispatch" />. It never compiles, emits, or loads code.
/// </summary>
public sealed class FormulaInterpreter
{
    private readonly RulesHost _host;

    public FormulaInterpreter(RulesHost host) => _host = host;

    public void ExecuteStatements(IReadOnlyList<FormulaStmt> statements)
    {
        foreach (var s in statements)
            ExecuteStatement(s);
    }

    public object? EvaluateExpression(FormulaExpr expr) => Eval(expr);

    private void ExecuteStatement(FormulaStmt stmt)
    {
        switch (stmt)
        {
            case ExprStmt e:
                Eval(e.Expr);
                break;
            case IfStmt i:
                if (RequireBool(Eval(i.Condition), "if condition"))
                    ExecuteStatement(i.Then);
                else if (i.Else != null)
                    ExecuteStatement(i.Else);
                break;
            case BlockStmt b:
                foreach (var s in b.Statements)
                    ExecuteStatement(s);
                break;
            default:
                throw new FormulaRuntimeException($"Unsupported statement node {stmt.GetType().Name}.");
        }
    }

    private object? Eval(FormulaExpr expr)
    {
        switch (expr)
        {
            case NumberLiteral n:
                // Keep an integral literal boxed as long (a ternary here would promote both branches
                // to double and lose the int-ness needed to bind `int` parameters and do C# integer
                // division).
                if (n.IsIntegral)
                    return n.IntegralValue;
                return n.Value;
            case StringLiteral s:
                return s.Value;
            case BoolLiteral b:
                return b.Value;
            case NullLiteral:
                return null;
            case Identifier id:
                return ReadIdentifier(id.Name);
            case UnaryExpr u:
                return EvalUnary(u);
            case BinaryExpr bin:
                return EvalBinary(bin);
            case LogicalExpr log:
                return EvalLogical(log);
            case TernaryExpr t:
            {
                var taken = RequireBool(Eval(t.Condition), "ternary condition")
                    ? Eval(t.WhenTrue)
                    : Eval(t.WhenFalse);
                // C# types `c ? 1 : 0.5` as double, so the int branch comes back 1.0, not 1: a later
                // `/ 2` is then 0.5, not the integer division's 0.
                return taken is long l && TernaryIsReal(t) ? (double)l : taken;
            }
            case CallExpr c:
                return EvalCall(c);
            case MemberExpr m:
                return EvalMember(m);
            default:
                throw new FormulaRuntimeException($"Unsupported expression node {expr.GetType().Name}.");
        }
    }

    private object? EvalCall(CallExpr c)
    {
        var args = new object?[c.Args.Count];
        for (var i = 0; i < args.Length; i++)
            args[i] = Eval(c.Args[i]);
        if (MathFunctions.IsCall(c.Name))
            return MathFunctions.Invoke(c.Name, args);
        return RulesHostDispatch.Invoke(_host, c.Name, args);
    }

    private object? EvalUnary(UnaryExpr u)
    {
        var v = Eval(u.Operand);
        switch (u.Op)
        {
            case "-":
                return v switch
                {
                    long l => -l,
                    double d => -d,
                    _ => throw new FormulaRuntimeException("Unary '-' requires a numeric operand.")
                };
            case "!":
                return !RequireBool(v, "operand of '!'");
            default:
                throw new FormulaRuntimeException($"Unsupported unary operator '{u.Op}'.");
        }
    }

    private object EvalLogical(LogicalExpr log)
    {
        var left = RequireBool(Eval(log.Left), $"left operand of '{log.Op}'");
        if (log.Op == "&&")
            return left && RequireBool(Eval(log.Right), "right operand of '&&'");
        // ||
        return left || RequireBool(Eval(log.Right), "right operand of '||'");
    }

    private object EvalBinary(BinaryExpr bin)
    {
        var l = Eval(bin.Left);
        var r = Eval(bin.Right);

        switch (bin.Op)
        {
            case "+":
            case "-":
            case "*":
            case "/":
            case "%":
                return Arithmetic(bin.Op, l, r);
            case "<":
            case "<=":
            case ">":
            case ">=":
                return Compare(bin.Op, ToDouble(l, bin.Op), ToDouble(r, bin.Op));
            case "==":
                return AreEqual(l, r);
            case "!=":
                return !AreEqual(l, r);
            default:
                throw new FormulaRuntimeException($"Unsupported operator '{bin.Op}'.");
        }
    }

    private static object Arithmetic(string op, object? l, object? r)
    {
        // Both integral → C# integer arithmetic (integer division truncates, /0 throws).
        if (l is long ll && r is long rl)
            return op switch
            {
                "+" => ll + rl,
                "-" => ll - rl,
                "*" => ll * rl,
                "/" => ll / rl,
                "%" => ll % rl,
                _ => throw new FormulaRuntimeException($"Unsupported operator '{op}'.")
            };

        var dl = ToDouble(l, op);
        var dr = ToDouble(r, op);
        return op switch
        {
            "+" => dl + dr,
            "-" => dl - dr,
            "*" => dl * dr,
            "/" => dl / dr,     // IEEE: x/0 == Infinity, matching C# double
            "%" => dl % dr,
            _ => throw new FormulaRuntimeException($"Unsupported operator '{op}'.")
        };
    }

    private static bool Compare(string op, double l, double r) =>
        op switch
        {
            "<" => l < r,
            "<=" => l <= r,
            ">" => l > r,
            ">=" => l >= r,
            _ => throw new FormulaRuntimeException($"Unsupported operator '{op}'.")
        };

    private static bool AreEqual(object? l, object? r)
    {
        if (l is bool lb && r is bool rb) return lb == rb;
        if (l is string ls && r is string rs) return ls == rs;
        if (l == null || r == null) return ReferenceEquals(l, r);
        if (IsNumeric(l) && IsNumeric(r)) return ToD(l) == ToD(r);
        return Equals(l, r);
    }

    private object? ReadIdentifier(string name)
    {
        var prop = typeof(RulesHost).GetProperty(name,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (prop != null)
            return Normalize(prop.GetValue(_host));

        var field = typeof(RulesHost).GetField(name,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (field != null)
            return Normalize(field.GetValue(_host));

        throw new FormulaRuntimeException(
            $"Unknown identifier '{name}'. It is not a field or property of the finance library.");
    }

    private object? EvalMember(MemberExpr m)
    {
        if (m.Target is Identifier { Name: "Math" })
            return MathFunctions.TryConstant(m.Name, out var constant)
                ? constant
                : throw new FormulaRuntimeException($"'Math.{m.Name}' is not a Math constant (Math.PI, Math.E).");
        var target = Eval(m.Target);
        if (target == null)
            throw new FormulaRuntimeException($"Cannot read member '{m.Name}' of a null value.");
        var type = target.GetType();
        var prop = type.GetProperty(m.Name,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (prop != null)
            return Normalize(prop.GetValue(target));
        var field = type.GetField(m.Name,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (field != null)
            return Normalize(field.GetValue(target));
        throw new FormulaRuntimeException($"'{type.Name}' has no member '{m.Name}'.");
    }

    // ---- C#'s static type of a ternary ------------------------------------------------------

    private enum Kind
    {
        Unknown,
        Integral,
        Real,
        Other
    }

    private static readonly ConditionalWeakTable<TernaryExpr, StrongBox<bool>> TernaryReal = new();

    /// <summary>True when C# would type the ternary as double: one branch is double, the other int.</summary>
    private static bool TernaryIsReal(TernaryExpr t) =>
        TernaryReal.GetValue(t, x => new StrongBox<bool>(
            KindOf(x.WhenTrue) == Kind.Real || KindOf(x.WhenFalse) == Kind.Real)).Value;

    private static Kind KindOf(FormulaExpr e) =>
        e switch
        {
            NumberLiteral n => n.IsIntegral ? Kind.Integral : Kind.Real,
            Identifier id => KindOfType(MemberType(id.Name)),
            UnaryExpr { Op: "-" } u => KindOf(u.Operand),
            BinaryExpr { Op: "+" or "-" or "*" or "/" or "%" } b => Promote(KindOf(b.Left), KindOf(b.Right)),
            TernaryExpr t => Promote(KindOf(t.WhenTrue), KindOf(t.WhenFalse)),
            CallExpr c when MathFunctions.IsCall(c.Name) => c.Name switch
            {
                "Math.Min" or "Math.Max" or "Math.Abs" => c.Args.Select(KindOf).Aggregate(Kind.Integral, Promote),
                "Math.Sign" => Kind.Integral,
                _ => Kind.Real
            },
            CallExpr c => CallKind(c.Name),
            MemberExpr { Target: Identifier { Name: "Math" } } => Kind.Real,
            StringLiteral or BoolLiteral or NullLiteral or LogicalExpr or UnaryExpr or BinaryExpr => Kind.Other,
            _ => Kind.Unknown
        };

    // Integral with integral stays integral; any double makes it double; anything else is unknown.
    private static Kind Promote(Kind a, Kind b) =>
        a == Kind.Real || b == Kind.Real ? Kind.Real
        : a == Kind.Integral && b == Kind.Integral ? Kind.Integral
        : Kind.Unknown;

    private static Type? MemberType(string name)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        return typeof(RulesHost).GetProperty(name, flags)?.PropertyType
               ?? typeof(RulesHost).GetField(name, flags)?.FieldType;
    }

    private static Kind CallKind(string name)
    {
        var kinds = typeof(RulesHost)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(m => m.Name == name && m.DeclaringType == typeof(RulesHost))
            .Select(m => KindOfType(m.ReturnType))
            .Distinct()
            .ToList();
        return kinds.Count == 1 ? kinds[0] : Kind.Unknown;
    }

    private static Kind KindOfType(Type? t) =>
        t == null ? Kind.Unknown
        : t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(sbyte)
          || t == typeof(uint) ? Kind.Integral
        : t == typeof(double) || t == typeof(float) || t == typeof(decimal) ? Kind.Real
        : Kind.Other;

    // Normalises a boxed CLR value to the interpreter's numeric model: integral types → long,
    // floating types → double; bool/string/reference values pass through.
    private static object? Normalize(object? value) =>
        value switch
        {
            null => null,
            int i => (long)i,
            short sh => (long)sh,
            byte by => (long)by,
            sbyte sb => (long)sb,
            uint ui => (long)ui,
            long l => l,
            float f => (double)f,
            decimal de => (double)de,
            double d => d,
            _ => value
        };

    private static bool IsNumeric(object? v) => v is long or double;

    private static double ToD(object? v) =>
        v switch { long l => l, double d => d, _ => throw new FormulaRuntimeException("Expected a number.") };

    private static double ToDouble(object? v, string context) =>
        v switch
        {
            long l => l,
            double d => d,
            _ => throw new FormulaRuntimeException($"Expected a numeric operand for '{context}'.")
        };

    private static bool RequireBool(object? v, string context) =>
        v is bool b ? b : throw new FormulaRuntimeException($"Expected a boolean for {context}.");
}

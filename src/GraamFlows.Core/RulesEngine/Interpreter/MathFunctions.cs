namespace GraamFlows.RulesEngine.Interpreter;

/// <summary>
///     The <c>System.Math</c> functions a formula may call as <c>Math.Name(...)</c>, as it could when
///     formulas were compiled as C# (harmony writes <c>Math.Min(...)</c> for a capped per-borrower
///     servicing fee). Each one returns what the C# overload the compiler would have picked returns:
///     <c>Math.Min(int, int)</c> and <c>Math.Max</c>/<c>Math.Abs</c>/<c>Math.Sign</c> on ints stay
///     integral; anything with a double argument is computed in double. This is a fixed table of
///     pure functions; nothing else in .NET is reachable through it.
/// </summary>
public static class MathFunctions
{
    public const string Prefix = "Math.";

    private static readonly HashSet<string> Names = new(StringComparer.Ordinal)
    {
        "Min", "Max", "Abs", "Sign", "Pow", "Sqrt", "Exp", "Log", "Log10", "Floor", "Ceiling", "Truncate",
        "Round"
    };

    public static string Describe => "Math." + string.Join(", Math.", Names.Order());

    public static bool IsFunction(string name) => Names.Contains(name);

    public static bool IsCall(string callName) =>
        callName.StartsWith(Prefix, StringComparison.Ordinal) && IsFunction(callName[Prefix.Length..]);

    /// <summary>The <c>System.Math</c> constants a formula may read as <c>Math.PI</c> / <c>Math.E</c>.</summary>
    public static bool TryConstant(string name, out double value)
    {
        switch (name)
        {
            case "PI":
                value = Math.PI;
                return true;
            case "E":
                value = Math.E;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    public static object Invoke(string callName, object?[] args)
    {
        var name = callName[Prefix.Length..];
        switch (name)
        {
            case "Min":
            case "Max":
            {
                Arity(name, args, 2);
                if (args[0] is long a && args[1] is long b)
                    return name == "Min" ? Math.Min(a, b) : Math.Max(a, b);
                var x = D(name, args[0]);
                var y = D(name, args[1]);
                return name == "Min" ? Math.Min(x, y) : Math.Max(x, y);
            }
            case "Abs":
                Arity(name, args, 1);
                return args[0] is long l ? Math.Abs(l) : Math.Abs(D(name, args[0]));
            case "Sign":
                Arity(name, args, 1);
                return (long)(args[0] is long s ? Math.Sign(s) : Math.Sign(D(name, args[0])));
            case "Pow":
                Arity(name, args, 2);
                return Math.Pow(D(name, args[0]), D(name, args[1]));
            case "Sqrt":
                Arity(name, args, 1);
                return Math.Sqrt(D(name, args[0]));
            case "Exp":
                Arity(name, args, 1);
                return Math.Exp(D(name, args[0]));
            case "Log":
                if (args.Length == 2)
                    return Math.Log(D(name, args[0]), D(name, args[1]));
                Arity(name, args, 1);
                return Math.Log(D(name, args[0]));
            case "Log10":
                Arity(name, args, 1);
                return Math.Log10(D(name, args[0]));
            case "Floor":
                Arity(name, args, 1);
                return Math.Floor(D(name, args[0]));
            case "Ceiling":
                Arity(name, args, 1);
                return Math.Ceiling(D(name, args[0]));
            case "Truncate":
                Arity(name, args, 1);
                return Math.Truncate(D(name, args[0]));
            case "Round":
                // C#'s Math.Round(double[, int]): banker's rounding (MidpointRounding.ToEven).
                if (args.Length == 2)
                {
                    if (args[1] is not long digits)
                        throw new FormulaRuntimeException("Math.Round's second argument is a whole number of digits.");
                    return Math.Round(D(name, args[0]), checked((int)digits));
                }

                Arity(name, args, 1);
                return Math.Round(D(name, args[0]));
            default:
                throw new FormulaRuntimeException($"Unknown formula function '{callName}'.");
        }
    }

    private static void Arity(string name, object?[] args, int n)
    {
        if (args.Length != n)
            throw new FormulaRuntimeException($"Math.{name} takes {n} argument(s), not {args.Length}.");
    }

    private static double D(string name, object? v) =>
        v switch
        {
            long l => l,
            double d => d,
            _ => throw new FormulaRuntimeException($"Math.{name} takes numbers.")
        };
}

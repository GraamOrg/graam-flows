using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace GraamFlows.RulesEngine.Interpreter;

/// <summary>
///     The name→method dispatch table that exposes the <see cref="RulesHost" /> finance library to
///     the interpreter. It replaces compiled call targets: every DSL function in a formula is
///     resolved to one of RulesHost's own fixed methods (grouped by name, cached once) and invoked
///     with the already-evaluated argument values. No formula text is ever compiled or emitted; the
///     only code that runs is first-party RulesHost code.
///
///     The overload resolver reproduces C#'s choice for the RulesHost signatures — in particular it
///     prefers binding arguments to fixed parameters over absorbing them into a <c>params</c> array
///     (verified against the C# compiler: <c>PRORATA('A','B','C')</c> binds the three-string
///     overload, not <c>params string[]</c>), so semantics match the removed compiled path.
/// </summary>
public static class RulesHostDispatch
{
    private static readonly Lazy<IReadOnlyDictionary<string, MethodInfo[]>> Table =
        new(BuildTable, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly ConcurrentDictionary<MethodInfo, ParameterInfo[]> ParamCache = new();

    private static readonly ConcurrentDictionary<CallSignature, MethodInfo> Resolved = new();

    /// <summary>A call's function name and its arguments' runtime types (null for a null argument).</summary>
    private readonly struct CallSignature : IEquatable<CallSignature>
    {
        private readonly string _name;
        private readonly Type?[] _types;
        private readonly int _hash;

        public CallSignature(string name, object?[] args)
        {
            _name = name;
            _types = new Type?[args.Length];
            var h = new HashCode();
            h.Add(name, StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i++)
            {
                _types[i] = args[i]?.GetType();
                h.Add(_types[i]);
            }

            _hash = h.ToHashCode();
        }

        public bool Equals(CallSignature other)
        {
            if (_hash != other._hash || _types.Length != other._types.Length ||
                !string.Equals(_name, other._name, StringComparison.Ordinal))
                return false;
            for (var i = 0; i < _types.Length; i++)
                if (_types[i] != other._types[i])
                    return false;
            return true;
        }

        public override bool Equals(object? obj) => obj is CallSignature other && Equals(other);
        public override int GetHashCode() => _hash;
    }

    public static bool IsFunction(string name) => Table.Value.ContainsKey(name);

    public static object? Invoke(RulesHost host, string name, object?[] args)
    {
        if (!Table.Value.TryGetValue(name, out var candidates))
            throw new FormulaRuntimeException(
                $"Unknown formula function '{name}'. The finance library exposes no such function.");

        // The overload a call binds depends only on the name and its arguments' runtime types
        // (ConvCost reads nothing else), so it is resolved once per such signature. A call that
        // binds no overload, or is ambiguous, is never stored: it throws on every call, as before.
        var sig = new CallSignature(name, args);
        MethodInfo best;
        object?[] finalArgs;
        if (Resolved.TryGetValue(sig, out var cached))
        {
            best = cached;
            finalArgs = BuildCallArgs(cached, args);
        }
        else
        {
            best = Resolve(name, candidates, args, out finalArgs);
            Resolved.TryAdd(sig, best);
        }

        try
        {
            return best.Invoke(host, finalArgs);
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            // Preserve the finance library's own exceptions (e.g. DealModelingException) exactly as
            // the compiled path surfaced them.
            ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw; // unreachable
        }
    }

    private static MethodInfo Resolve(string name, MethodInfo[] candidates, object?[] args, out object?[] finalArgs)
    {
        Candidate? best = null;
        var ambiguous = false;

        foreach (var m in candidates)
        {
            var c = TryBind(m, args);
            if (c == null)
                continue;
            if (best == null || c.Value.CompareTo(best.Value) < 0)
            {
                best = c;
                ambiguous = false;
            }
            else if (c.Value.CompareTo(best.Value) == 0)
            {
                ambiguous = true;
            }
        }

        if (best == null)
            throw new FormulaRuntimeException(
                $"No overload of '{name}' accepts {args.Length} argument(s) of the given types " +
                $"({DescribeArgs(args)}).");
        if (ambiguous)
            throw new FormulaRuntimeException(
                $"The call to '{name}' with ({DescribeArgs(args)}) is ambiguous between overloads.");

        finalArgs = BuildCallArgs(best.Value.Method, args);
        return best.Value.Method;
    }

    private readonly struct Candidate : IComparable<Candidate>
    {
        public Candidate(MethodInfo method, int conversionCost, int paramsAbsorbed, int defaultsUsed, int objectBinds)
        {
            Method = method;
            ConversionCost = conversionCost;
            ParamsAbsorbed = paramsAbsorbed;
            DefaultsUsed = defaultsUsed;
            ObjectBinds = objectBinds;
        }

        public MethodInfo Method { get; }
        public int ConversionCost { get; }
        public int ParamsAbsorbed { get; }
        public int DefaultsUsed { get; }
        public int ObjectBinds { get; }

        // Lower is better. Mirrors C# betterness for the RulesHost signatures: cheapest conversions
        // first, then prefer binding to fixed params over a params array, then fewer omitted
        // optionals, then fewer object (boxing) binds.
        public int CompareTo(Candidate other)
        {
            if (ConversionCost != other.ConversionCost) return ConversionCost - other.ConversionCost;
            if (ParamsAbsorbed != other.ParamsAbsorbed) return ParamsAbsorbed - other.ParamsAbsorbed;
            if (DefaultsUsed != other.DefaultsUsed) return DefaultsUsed - other.DefaultsUsed;
            return ObjectBinds - other.ObjectBinds;
        }
    }

    private static Candidate? TryBind(MethodInfo m, object?[] args)
    {
        var ps = ParamCache.GetOrAdd(m, mi => mi.GetParameters());
        var hasParams = ps.Length > 0 && IsParamsArray(ps[^1]);

        if (!hasParams)
        {
            // Normal method: args may be fewer than params only when the trailing params are optional.
            if (args.Length > ps.Length)
                return null;
            var cost = 0;
            var objectBinds = 0;
            var defaults = 0;
            for (var i = 0; i < ps.Length; i++)
            {
                if (i < args.Length)
                {
                    var c = ConvCost(args[i], ps[i].ParameterType);
                    if (c < 0) return null;
                    cost += c;
                    if (ps[i].ParameterType == typeof(object)) objectBinds++;
                }
                else if (ps[i].IsOptional)
                {
                    defaults++;
                }
                else
                {
                    return null;
                }
            }

            return new Candidate(m, cost, 0, defaults, objectBinds);
        }

        // params method. Fixed parameters are all but the last.
        var fixedCount = ps.Length - 1;
        if (args.Length < fixedCount)
            return null;
        var cost2 = 0;
        var objectBinds2 = 0;
        for (var i = 0; i < fixedCount; i++)
        {
            var c = ConvCost(args[i], ps[i].ParameterType);
            if (c < 0) return null;
            cost2 += c;
            if (ps[i].ParameterType == typeof(object)) objectBinds2++;
        }

        var elementType = ps[^1].ParameterType.GetElementType()!;
        var absorbed = args.Length - fixedCount;
        for (var i = fixedCount; i < args.Length; i++)
        {
            var c = ConvCost(args[i], elementType);
            if (c < 0) return null;
            cost2 += c;
            if (elementType == typeof(object)) objectBinds2++;
        }

        return new Candidate(m, cost2, absorbed, 0, objectBinds2);
    }

    // Returns a per-argument conversion cost (0 = exact), or -1 if the value cannot bind to target.
    private static int ConvCost(object? value, Type target)
    {
        if (target == typeof(object))
            return 3; // boxing / least specific

        if (value == null)
            // null binds to any reference / nullable type; not to a value type.
            return IsReferenceOrNullable(target) ? 1 : -1;

        switch (value)
        {
            case bool:
                return target == typeof(bool) ? 0 : -1;
            case long:
                if (target == typeof(long)) return 0;
                if (target == typeof(int)) return 0;
                if (target == typeof(double)) return 1;  // widening int → double
                if (target == typeof(float)) return 1;
                return -1;
            case double:
                return target == typeof(double) ? 0 : target == typeof(float) ? 1 : -1;
            case string:
                return target == typeof(string) ? 0 : -1;
            default:
                return target.IsInstanceOfType(value) ? 0 : -1;
        }
    }

    private static object?[] BuildCallArgs(MethodInfo method, object?[] args)
    {
        var ps = ParamCache.GetOrAdd(method, mi => mi.GetParameters());
        var hasParams = ps.Length > 0 && IsParamsArray(ps[^1]);
        var result = new object?[ps.Length];

        if (!hasParams)
        {
            for (var i = 0; i < ps.Length; i++)
                result[i] = i < args.Length
                    ? Coerce(args[i], ps[i].ParameterType)
                    : ps[i].DefaultValue;
            return result;
        }

        var fixedCount = ps.Length - 1;
        for (var i = 0; i < fixedCount; i++)
            result[i] = Coerce(args[i], ps[i].ParameterType);

        var arrayType = ps[^1].ParameterType;
        var elementType = arrayType.GetElementType()!;
        var count = args.Length - fixedCount;
        var arr = NewArray(arrayType, count);
        if (arr is object?[] refs)
            // A reference-type array (string[], IPayable[], ...): stored directly, the array's own
            // covariance check standing in for SetValue's.
            for (var i = 0; i < count; i++)
                refs[i] = Coerce(args[fixedCount + i], elementType);
        else
            for (var i = 0; i < count; i++)
                arr.SetValue(Coerce(args[fixedCount + i], elementType), i);
        result[fixedCount] = arr;
        return result;
    }

    // A params array of its own type, made by a typed `new T[n]` compiled once per array type: a
    // reflection array allocation per call was a seventh of a large deal's run.
    private static readonly ConcurrentDictionary<Type, Func<int, Array>> ArrayFactories = new();

    private static Array NewArray(Type arrayType, int count) =>
        ArrayFactories.GetOrAdd(arrayType, t =>
            (Func<int, Array>)typeof(RulesHostDispatch)
                .GetMethod(nameof(TypedArray), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(t.GetElementType()!)
                .CreateDelegate(typeof(Func<int, Array>)))(count);

    private static Array TypedArray<T>(int count) => new T[count];

    private static object? Coerce(object? value, Type target)
    {
        if (target == typeof(object))
            return value;
        if (value == null)
            return null;
        if (target == typeof(double))
            return value is long l ? (double)l : (double)value;
        if (target == typeof(float))
            return value is long lf ? (float)lf : (float)(double)value;
        if (target == typeof(int))
            return value is long li ? checked((int)li) : (int)(double)value;
        if (target == typeof(long))
            return value is long ll ? ll : (long)(double)value;
        if (target == typeof(bool))
            return (bool)value;
        if (target == typeof(string))
            return (string)value;
        return value; // reference types already assignable
    }

    // Whether a parameter is a `params` array, read once per parameter: the attribute lookup is a
    // reflection metadata read, and the resolver asks it of every candidate on every call.
    private static readonly ConcurrentDictionary<ParameterInfo, bool> ParamsArrayCache = new();

    private static bool IsParamsArray(ParameterInfo p) =>
        ParamsArrayCache.GetOrAdd(p, q => q.ParameterType.IsArray && q.IsDefined(typeof(ParamArrayAttribute), false));

    private static bool IsReferenceOrNullable(Type t) =>
        !t.IsValueType || Nullable.GetUnderlyingType(t) != null;

    private static string DescribeArgs(object?[] args) =>
        string.Join(", ", args.Select(a => a switch
        {
            null => "null",
            bool b => b ? "true" : "false",
            long => "int",
            double d => d.ToString(CultureInfo.InvariantCulture),
            string => "string",
            _ => a.GetType().Name
        }));

    private static IReadOnlyDictionary<string, MethodInfo[]> BuildTable()
    {
        return typeof(RulesHost)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(m => m.DeclaringType == typeof(RulesHost) && !m.IsSpecialName)
            .GroupBy(m => m.Name)
            .ToDictionary(g => g.Key, g => g.ToArray());
    }
}

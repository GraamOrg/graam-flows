namespace GraamFlows.RulesEngine.Interpreter;

/// <summary>
///     Raised when a parsed formula cannot be evaluated against the finance library — an unknown
///     function, no matching overload, a type mismatch, or a member that does not exist. The
///     interpreter dispatches only to fixed, first-party <see cref="RulesHost" /> methods, so a
///     formula can never reach code outside that library; a request that names something outside
///     it fails here as data.
/// </summary>
public sealed class FormulaRuntimeException : Exception
{
    public FormulaRuntimeException(string message) : base(message)
    {
    }
}

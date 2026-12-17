namespace GraamFlows.RulesEngine.Interpreter;

/// <summary>
///     Raised when a formula cannot be lexed or parsed within the DSL grammar. Because the
///     interpreter never compiles or runs formula text as code, a malformed formula (including
///     one where a stray quote would once have broken out of a C# string literal) fails here as
///     plain data rather than becoming executable code.
/// </summary>
public sealed class FormulaParseException : Exception
{
    public FormulaParseException(string message) : base(message)
    {
    }
}

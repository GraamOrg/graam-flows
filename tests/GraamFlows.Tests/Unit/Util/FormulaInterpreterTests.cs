using FluentAssertions;
using GraamFlows.RulesEngine;
using GraamFlows.RulesEngine.Interpreter;
using Xunit;

namespace GraamFlows.Tests.Unit.Util;

/// <summary>
///     Unit tests for the formula DSL interpreter: lexing/parsing of the grammar, C#-faithful
///     numeric and boolean evaluation (including integer-vs-double division and short-circuit),
///     overload dispatch to the finance library, and — crucially — that request-shaped code can no
///     longer be compiled or executed (the RCE this interpreter closes).
/// </summary>
public class FormulaInterpreterTests
{
    private static object? Eval(string formula)
    {
        var expr = FormulaParser.ParseExpression(formula);
        return new FormulaInterpreter(new RulesHost()).EvaluateExpression(expr);
    }

    // ---- arithmetic fidelity (literal-only, no finance state) --------------------------------

    [Theory]
    [InlineData("2 + 3 * 4", 14.0)]
    [InlineData("(2 + 3) * 4", 20.0)]
    [InlineData("7.0 / 2", 3.5)]
    [InlineData("1200 * (1000000.0 * 0.0025 / 12) / 1000000", 0.25)]
    [InlineData("-5 + 3", -2.0)]
    [InlineData("1e-05 * 1000000", 10.0)]
    [InlineData(".5 + .5", 1.0)]
    [InlineData("10 % 3", 1.0)]
    [InlineData("2.5e2", 250.0)]
    public void Arithmetic_matches_csharp_double(string formula, double expected)
    {
        Convert.ToDouble(Eval(formula)).Should().Be(expected);
    }

    [Fact]
    public void Integer_division_truncates_like_csharp()
    {
        // Both operands are integer literals → C# integer division.
        Eval("7 / 2").Should().Be(3L);
        Eval("7 / 2").Should().BeOfType<long>();
    }

    [Fact]
    public void Real_division_by_zero_is_infinity_not_an_exception()
    {
        var v = (double)Eval("1.0 / 0")!;
        double.IsPositiveInfinity(v).Should().BeTrue();
    }

    [Fact]
    public void Integer_division_by_zero_throws_like_csharp()
    {
        var act = () => Eval("1 / 0");
        act.Should().Throw<DivideByZeroException>();
    }

    // ---- comparison, ternary, logical --------------------------------------------------------

    [Theory]
    [InlineData("2 < 3", true)]
    [InlineData("3 <= 3", true)]
    [InlineData("3 < 3", false)]
    [InlineData("2 == 2.0", true)]
    [InlineData("2 != 3", true)]
    [InlineData("5 > 2 && 1 < 2", true)]
    [InlineData("5 < 2 || 1 < 2", true)]
    [InlineData("!(5 < 2)", true)]
    public void Boolean_operators_match_csharp(string formula, bool expected)
    {
        Eval(formula).Should().Be(expected);
    }

    [Fact]
    public void Ternary_picks_the_taken_branch()
    {
        Convert.ToDouble(Eval("2 < 3 ? 10 : 20")).Should().Be(10.0);
        Convert.ToDouble(Eval("2 > 3 ? 10 : 20")).Should().Be(20.0);
    }

    [Fact]
    public void LogicalAnd_short_circuits_right_operand()
    {
        // The right operand would throw (integer divide by zero) if evaluated; && must not evaluate it.
        Eval("false && (1 / 0 == 0)").Should().Be(false);
    }

    [Fact]
    public void LogicalOr_short_circuits_right_operand()
    {
        Eval("true || (1 / 0 == 0)").Should().Be(true);
    }

    // ---- dispatch to the finance library (pure functions, no deal state) ---------------------

    [Theory]
    [InlineData("MIN(3, 5, 1)", 1.0)]
    [InlineData("MAX(3.5, 2)", 3.5)]
    [InlineData("MIN(MAX(6.4 + 1 * 4.3, 6.4), 10.8)", 10.7)]
    [InlineData("IF(2 < 3, 10, 20)", 10.0)]
    [InlineData("IF(2 > 3, 10, 20)", 20.0)]
    [InlineData("IF(2 > 3, 10)", 0.0)] // optional third arg defaults to 0
    public void Dispatch_resolves_pure_functions(string formula, double expected)
    {
        Convert.ToDouble(Eval(formula)).Should().BeApproximately(expected, 1e-12);
    }

    // ---- lexer escaping: a name is data, not structure ---------------------------------------

    [Fact]
    public void A_doubled_quote_is_a_literal_quote_in_a_string_arg()
    {
        // This is how WaterfallBuilder escapes a name that contains a quote: it cannot break out of
        // the literal, so it reaches the interpreter as the data string A'B.
        var expr = FormulaParser.ParseExpression("'A''B'");
        expr.Should().BeOfType<StringLiteral>();
        ((StringLiteral)expr).Value.Should().Be("A'B");
    }

    // ---- RCE closure: request-shaped code is not compiled or executed ------------------------

    [Fact]
    public void A_dotted_dotnet_call_does_not_parse_as_code()
    {
        // The classic exploit payload. It is not valid in the DSL grammar, so it fails as data —
        // it is never compiled or run.
        var act = () => Eval("System.Environment.GetEnvironmentVariable('SECRET')");
        act.Should().Throw<FormulaParseException>();
    }

    [Fact]
    public void An_unknown_function_is_refused_not_invoked()
    {
        // Even a payload shaped like a bare call reaches no code outside the finance library: it is
        // dispatched by name against RulesHost's fixed methods and refused when there is no match.
        var act = () => Eval("ReadAllText('/etc/passwd')");
        act.Should().Throw<FormulaRuntimeException>()
            .WithMessage("*Unknown formula function*");
    }

    [Fact]
    public void An_unknown_identifier_is_refused()
    {
        var act = () => Eval("Environment");
        act.Should().Throw<FormulaRuntimeException>()
            .WithMessage("*Unknown identifier*");
    }

    // ---- Math.<fn>: the System.Math calls a formula compiled as C# could make -----------------

    [Theory]
    [InlineData("Math.Min(3.0, 2.5)", 2.5)]
    [InlineData("Math.Max(-1.5, 2)", 2.0)]
    [InlineData("Math.Abs(-2.5)", 2.5)]
    [InlineData("Math.Pow(2, 10)", 1024.0)]
    [InlineData("Math.Round(2.5)", 2.0)]          // banker's rounding, as C#
    [InlineData("Math.Round(1.23456, 2)", 1.23)]
    [InlineData("Math.Floor(-1.5)", -2.0)]
    [InlineData("Math.Ceiling(1.2)", 2.0)]
    [InlineData("Math.Sqrt(16)", 4.0)]
    [InlineData("Math.Min(7.0, 2) / 4", 0.5)]      // a double argument: Min(double, double)
    public void Math_functions_match_csharp(string formula, double expected)
    {
        Convert.ToDouble(Eval(formula)).Should().Be(expected);
    }

    [Fact]
    public void Math_min_of_two_ints_stays_an_int_like_csharp()
    {
        // C# binds Math.Min(int, int), so the division after it is an integer division.
        Eval("Math.Min(7, 2) / 4").Should().Be(0L);
    }

    [Fact]
    public void A_capped_per_borrower_fee_as_harmony_writes_it_evaluates()
    {
        // graam-harmony fee_formula.py: Math.Min(units * monthly unit fee, the monthly rate cap).
        var v = Eval("Math.Min(500000000.0 / 750000000.00 * 129767.30, 500000000.0 * 0.0082 / 12)");
        v.Should().Be(Math.Min(500000000.0 / 750000000.00 * 129767.30, 500000000.0 * 0.0082 / 12));
    }

    [Fact]
    public void Math_constants_read()
    {
        Eval("Math.PI").Should().Be(Math.PI);
    }

    [Theory]
    [InlineData("Math.GetType()")]
    [InlineData("Environment.Exit(1)")]
    [InlineData("CLASS('A').ToString()")]
    public void Only_a_Math_function_can_be_called_through_a_dot(string formula)
    {
        var act = () => Eval(formula);
        act.Should().Throw<FormulaParseException>();
    }

    // ---- a ternary is typed as C# types it -----------------------------------------------------

    [Fact]
    public void A_ternary_with_an_int_and_a_double_branch_is_a_double()
    {
        // C# types `c ? 1 : 0.5` as double, so the division is real: 0.5, not 0.
        Eval("(true ? 1 : 0.5) / 2").Should().Be(0.5);
        Eval("(false ? 1 : 0.5) / 2").Should().Be(0.25);
    }

    [Fact]
    public void A_ternary_of_two_ints_stays_an_int()
    {
        Eval("(true ? 1 : 2) / 2").Should().Be(0L);
    }

    // ---- depth cap: one formula cannot overflow the stack ------------------------------------

    [Fact]
    public void Nesting_up_to_the_cap_parses()
    {
        var depth = FormulaParser.MaxDepth - 1;
        Convert.ToDouble(Eval(new string('(', depth) + "1.5" + new string(')', depth))).Should().Be(1.5);
    }

    [Theory]
    [InlineData(100_000)]
    [InlineData(FormulaParser.MaxDepth + 1)]
    public void Nesting_past_the_cap_is_refused(int depth)
    {
        var act = () => Eval(new string('(', depth) + "1" + new string(')', depth));
        act.Should().Throw<FormulaParseException>().WithMessage("*nests deeper*");
    }

    [Fact]
    public void A_chain_longer_than_the_cap_is_refused()
    {
        // Parsed in a loop, but evaluated one level per operator.
        var act = () => Eval(string.Join(" + ", Enumerable.Repeat("1", 100_000)));
        act.Should().Throw<FormulaParseException>().WithMessage("*nests deeper*");
    }

    [Fact]
    public void A_long_unary_run_is_refused()
    {
        var act = () => Eval(new string('-', 100_000) + "1");
        act.Should().Throw<FormulaParseException>().WithMessage("*nests deeper*");
    }
}

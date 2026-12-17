using System.Reflection;
using FluentAssertions;
using GraamFlows.Objects.DataObjects;
using GraamFlows.RulesEngine;
using GraamFlows.RulesEngine.Interpreter;
using Xunit;

namespace GraamFlows.Tests.Unit.Util;

/// <summary>
///     A regression guard over real production formula shapes harvested from graam-harmony
///     (coupon/trigger expressions using RulesHost fields, index rates, MIN/MAX/IF, ternary,
///     short-circuit logical, scientific-notation and leading-dot literals): every formula must
///     parse and evaluate to the right value type across a grid of states.
///
///     During migration these same formulas and states were diffed BIT-FOR-BIT against the legacy
///     Roslyn-compiled path and matched exactly; that compiled path has since been removed, so this
///     retains the corpus as a parse/evaluate regression guard. The exact-value fidelity check now
///     lives in the full golden suite (every golden was computed by the compiled path) plus the
///     spot-checks below.
/// </summary>
public class FormulaCorpusEquivalenceTests
{
    private static readonly string[] NumericFormulas =
    {
        "MIN(7.21, collat_net_wac)",
        "MIN(libor_1m + 2.65, collat_net_wac)",
        "MIN(sofr_30avg + 2.65, collat_net_wac)",
        "MAX(0, collat_net_wac - 0.4)",
        "collat_net_wac - IF(begin_balance > 0, 1200 * ((begin_balance * 0.0025 / 12)) / begin_balance, 0)",
        "(sofr_30avg <= 4.4 ? MIN(MAX(6.4 + 1 * sofr_30avg, 6.4), 10.8) : 0.0)",
        "IF(begin_balance > 0, MAX(0, collat_net_wac - net_wac), 0)",
        "begin_balance * 1.8e-05 / 12",
        "MIN(MAX(0.3 + 1 * sofr_30avg, 0.3), collat_net_wac - 0.4)",
        "eff_wac",
        "group_net_wac",
        "net_wac - .00029",
        "IF(begin_balance > 0, 0.79932, MIN(MAX(0.3 + 1 * sofr_30avg, 0.3), collat_net_wac - 0.4))",
    };

    private static readonly string[] BooleanFormulas =
    {
        "curr_year > 2029 || (curr_year == 2029 && curr_month >= 6)",
        "sofr_30avg <= 4.4",
        "ccl / ib < 0.035",
        "collat_net_wac - 0.4 > net_wac",
        "curr_year == 2029",
        "begin_balance > 0.01 * bal_at_issuance",
    };

    private sealed record State(double CollatNetWac, double NetWac, double EffWac, double GroupNetWac,
        double BeginBalance, double BalAtIssuance, double Ccl, double Ib, int CurrYear, int CurrMonth, double Rate);

    private static readonly State[] Grid =
    {
        new(0.0525, 0.0500, 0.0480, 0.0510, 120_000_000, 150_000_000, 3_000_000, 150_000_000, 2028, 3, 0.0440),
        new(0.0400, 0.0450, 0.0600, 0.0410, 10_000_000, 150_000_000, 9_000_000, 150_000_000, 2029, 6, 0.0510),
        new(0.1200, 0.0300, 0.0300, 0.1100, 75_000_000, 150_000_000, 1_000, 150_000_000, 2030, 1, 0.0000),
    };

    [Fact]
    public void Every_corpus_formula_parses_and_evaluates_to_its_value_type()
    {
        var numericExprs = NumericFormulas.Select(FormulaParser.ParseExpression).ToArray();
        var boolExprs = BooleanFormulas.Select(FormulaParser.ParseExpression).ToArray();

        foreach (var state in Grid)
        {
            var host = new RulesHost();
            ApplyState(host, state);
            var interp = new FormulaInterpreter(host);

            for (var i = 0; i < numericExprs.Length; i++)
            {
                var v = interp.EvaluateExpression(numericExprs[i]);
                (v is double or long).Should().BeTrue(
                    $"'{NumericFormulas[i]}' is a numeric expression (state {state})");
            }

            foreach (var e in boolExprs)
                interp.EvaluateExpression(e).Should().BeOfType<bool>();
        }
    }

    [Theory]
    // Exact, hand-verified values, pinning arithmetic/short-circuit/ternary/dispatch fidelity.
    [InlineData("MIN(7.21, collat_net_wac)", 0.0525)]        // min picks the field
    [InlineData("MAX(0, collat_net_wac - 0.4)", 0.0)]        // clamp at zero
    [InlineData("net_wac - .00029", 0.04971)]                // leading-dot literal
    [InlineData("sofr_30avg + 2.65", 2.694)]                 // index property read
    public void Spot_checks_are_exact(string formula, double expected)
    {
        var host = new RulesHost();
        ApplyState(host, Grid[0]); // collat_net_wac 0.0525, net_wac 0.05, rate 0.044
        var v = Convert.ToDouble(new FormulaInterpreter(host).EvaluateExpression(FormulaParser.ParseExpression(formula)));
        v.Should().BeApproximately(expected, 1e-12);
    }

    [Fact]
    public void Trigger_date_window_short_circuits_correctly()
    {
        var host = new RulesHost();
        ApplyState(host, Grid[1]); // curr_year 2029, curr_month 6
        var expr = FormulaParser.ParseExpression(
            "curr_year > 2029 || (curr_year == 2029 && curr_month >= 6)");
        new FormulaInterpreter(host).EvaluateExpression(expr).Should().Be(true);
    }

    private static void ApplyState(RulesHost host, State s)
    {
        SetField(host, "collat_net_wac", s.CollatNetWac);
        SetField(host, "net_wac", s.NetWac);
        SetField(host, "eff_wac", s.EffWac);
        SetField(host, "group_net_wac", s.GroupNetWac);
        SetField(host, "begin_balance", s.BeginBalance);
        SetField(host, "bal_at_issuance", s.BalAtIssuance);
        SetField(host, "ccl", s.Ccl);
        SetField(host, "ib", s.Ib);
        SetField(host, "curr_year", s.CurrYear);
        SetField(host, "curr_month", s.CurrMonth);
        // Index properties (sofr_30avg, libor_1m, ...) read a private rate provider + cf date.
        SetField(host, "_rateProvider", new ConstantRateProvider(s.Rate));
        SetField(host, "_cfDate", new DateTime(s.CurrYear, s.CurrMonth, 25));
    }

    private static void SetField(RulesHost host, string name, object value)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var f = typeof(RulesHost).GetField(name, flags);
        if (f != null)
        {
            f.SetValue(host, value);
            return;
        }

        var p = typeof(RulesHost).GetProperty(name, flags)
                ?? throw new InvalidOperationException($"RulesHost has no field or property '{name}'");
        p.SetValue(host, value);
    }
}

using FluentAssertions;
using GraamFlows.Domain;
using GraamFlows.Objects.DataObjects;
using GraamFlows.RulesEngine;
using GraamFlows.RulesEngine.Interpreter;
using Xunit;

namespace GraamFlows.Tests.Unit.Util;

/// <summary>
/// Guards on <see cref="FormulaRegistry.Build(System.Collections.Generic.IList{IPayRule},System.Collections.Generic.IList{IDealTrigger},System.Collections.Generic.IList{ITranche})"/>.
///
/// Context: a deal with a tranche <c>couponType="Formula"</c> but a null/empty <c>couponFormula</c>
/// (harmony cashflow_runs 165d985a / da0818de) used to dereference the missing formula and throw a
/// bare <see cref="System.NullReferenceException"/>, naming neither the tranche nor the field. The
/// registry that feeds the interpreter now raises a <see cref="RulesCompilationException"/> whose
/// message identifies the offending entity and field for every formula-bearing input (pay rule,
/// formula trigger, formula-coupon tranche), and a well-formed formula-coupon tranche still builds.
/// (These messages are unchanged from the removed Roslyn BuildCode.)
/// </summary>
public class RulesCompilationErrorTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Build_FormulaCouponTrancheWithoutFormula_ThrowsActionable(string? couponFormula)
    {
        var tranche = new Tranche
        {
            DealName = "TESTDEAL",
            TrancheName = "B3",
            CouponType = "Formula",
            CouponFormula = couponFormula,
        };

        var act = () => FormulaRegistry.Build(
            payRules: Array.Empty<IPayRule>(),
            triggers: Array.Empty<IDealTrigger>(),
            tranches: new ITranche[] { tranche });

        act.Should().Throw<RulesCompilationException>()
            .WithMessage("*B3*couponType*Formula*couponFormula*",
                because: "the message must name the tranche and the missing field so the deal can be fixed");
    }

    [Fact]
    public void Build_FormulaCouponTrancheWithFormula_Succeeds()
    {
        var tranche = new Tranche
        {
            DealName = "TESTDEAL",
            TrancheName = "B3",
            CouponType = "Formula",
            CouponFormula = "eff_wac",
        };

        var registry = FormulaRegistry.Build(
            payRules: Array.Empty<IPayRule>(),
            triggers: Array.Empty<IDealTrigger>(),
            tranches: new ITranche[] { tranche });

        registry.TryGet(RulesBuilder.GetTrancheCpnFormulaName(tranche), out _).Should().BeTrue(
            because: "a well-formed formula-coupon tranche is parsed into the registry");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Build_PayRuleWithoutFormula_ThrowsActionable(string? formula)
    {
        var payRule = new PayRule
        {
            DealName = "TESTDEAL",
            RuleName = "PayInterest",
            ClassGroupName = "GroupA",
            Formula = formula,
        };

        var act = () => FormulaRegistry.Build(
            payRules: new IPayRule[] { payRule },
            triggers: Array.Empty<IDealTrigger>(),
            tranches: Array.Empty<ITranche>());

        act.Should().Throw<RulesCompilationException>()
            .WithMessage("*PayInterest*formula*",
                because: "the message must name the pay rule and the missing field");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Build_FormulaTriggerWithoutFormula_ThrowsActionable(string? triggerFormula)
    {
        var trigger = new DealTrigger
        {
            DealName = "TESTDEAL",
            TriggerName = "DelinqTrigger",
            TriggerType = "FORMULA_CONDITION",
            GroupNum = "1",
            TriggerFormula = triggerFormula,
        };

        var act = () => FormulaRegistry.Build(
            payRules: Array.Empty<IPayRule>(),
            triggers: new IDealTrigger[] { trigger },
            tranches: Array.Empty<ITranche>());

        act.Should().Throw<RulesCompilationException>()
            .WithMessage("*DelinqTrigger*FORMULA_CONDITION*triggerFormula*",
                because: "the message must name the trigger, its type, and the missing field");
    }

    [Fact]
    public void Build_TwoFormulasWhoseNamesReduceToTheSameName_ThrowsActionable()
    {
        // 'A-1' and 'A1' both become trancheCpnFormula_TESTDEAL_A1. The compiled path refused the
        // deal (a duplicate method); silently keeping the second would run the wrong coupon.
        ITranche Coupon(string name, string formula) => new Tranche
        {
            DealName = "TESTDEAL", TrancheName = name, CouponType = "Formula", CouponFormula = formula
        };

        var act = () => FormulaRegistry.Build(
            payRules: Array.Empty<IPayRule>(),
            triggers: Array.Empty<IDealTrigger>(),
            tranches: new[] { Coupon("A-1", "eff_wac"), Coupon("A1", "net_wac") });

        act.Should().Throw<RulesCompilationException>().WithMessage("*'A1'*same formula name*");
    }
}

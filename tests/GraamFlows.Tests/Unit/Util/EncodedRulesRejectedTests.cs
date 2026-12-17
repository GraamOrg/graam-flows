using FluentAssertions;
using GraamFlows.Api.Models;
using GraamFlows.Domain;
using GraamFlows.RulesEngine;
using Xunit;

namespace GraamFlows.Tests.Unit.Util;

/// <summary>
///     Pins the decision on <c>deal.EncodedRules</c>: it used to load an arbitrary assembly from
///     deal/request bytes straight into the default load context — a remote-code-execution primitive
///     distinct from formula compilation. No API or CLI request DTO ever exposed it, so it is removed
///     rather than gated: a deal that carries encoded IL is refused instead of loaded.
/// </summary>
public class EncodedRulesRejectedTests
{
    [Fact]
    public void Executing_a_deal_that_carries_encoded_rule_il_is_refused()
    {
        var deal = new Deal("TESTDEAL", new DateTime(2025, 1, 1)) { EncodedRules = "any-bytes-at-all" };

        // Building the formula executor for the deal is where any EncodedRules would have been loaded.
        var act = () => new InterpreterExecutor(deal);

        act.Should().Throw<NotSupportedException>()
            .WithMessage("*EncodedRules*",
                because: "loading request-derived assembly bytes is an RCE risk and is no longer supported");
    }

    [Fact]
    public void No_request_dto_can_set_encoded_rules()
    {
        // The injection surface is the request body; EncodedRules must not be reachable from it.
        typeof(DealDto).GetProperty("EncodedRules").Should().BeNull(
            "a client must have no way to supply precompiled rule IL");
    }
}

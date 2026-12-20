using FluentAssertions;
using GraamFlows.RulesEngine;
using Xunit;

namespace GraamFlows.Tests.Unit.Util;

/// <summary>
///     Context: <c>RulesHost.cs</c> used to be excluded from the build and embedded as a resource,
///     then compiled at runtime by Roslyn with each deal's rule methods concatenated into its body —
///     the formula-compilation RCE. It is now a normally-compiled class in GraamFlows.Core and the
///     Roslyn path is gone entirely, so the old failure mode this test guarded (a <c>using</c> inside
///     the embedded source not resolving at runtime) cannot occur: the finance library is type-checked
///     at <c>dotnet build</c> time like any other code, and nothing compiles formulas at runtime.
/// </summary>
public class RulesHostRuntimeCompileTests
{
    [Fact]
    public void RulesHost_IsANormallyCompiledType()
    {
        // The finance library is a real compiled class now — no embedded resource, no runtime emit.
        typeof(RulesHost).IsClass.Should().BeTrue();
        typeof(RulesHost).Assembly.Should().BeSameAs(typeof(RulesBuilder).Assembly,
            because: "RulesHost is compiled into GraamFlows.Core, not emitted into a dynamic assembly");
    }
}

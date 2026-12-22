// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Reflection;

namespace Foundry.DaemonClient.Tests;

/// <summary>
/// Reference-rule smoke coverage for the <c>Foundry.DaemonClient</c> assembly.
/// This test asserts the assembly loads and that the client-side "no daemon
/// reference" rule holds.
/// </summary>
public class AssemblyMarkerTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void DaemonClientAssembly_LoadsWithExpectedName()
    {
        var assembly = typeof(Foundry.DaemonClient.DaemonClientServiceCollectionExtensions).Assembly;

        Assert.Equal("Foundry.DaemonClient", assembly.GetName().Name);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DaemonClientAssembly_DoesNotReference_FoundryDaemon()
    {
        // Catches accidental project-reference additions at runtime as well as
        // at csproj level — defence in depth on top of the static csproj scan
        // in Foundry.Daemon.Tests/ReferenceRulesTests.
        var assembly = typeof(Foundry.DaemonClient.DaemonClientServiceCollectionExtensions).Assembly;

        Assert.DoesNotContain(
            assembly.GetReferencedAssemblies(),
            a => string.Equals(a.Name, "Foundry.Daemon", StringComparison.Ordinal));
    }
}

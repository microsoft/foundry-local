// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;

namespace Foundry.Core.Tests.Daemon;

/// <summary>
/// Tiny RAII helper that snapshots and restores the <c>FOUNDRY_HOME</c>
/// environment variable around a test. The Daemon path tests need to flip
/// the variable to assert the override behaviour without permanently
/// affecting the test process.
/// </summary>
internal sealed class EnvironmentScope : IDisposable
{
    private readonly string? _previous;
    public string Home { get; }

    private EnvironmentScope(string? newValue, string resolvedHome)
    {
        _previous = Environment.GetEnvironmentVariable(DaemonPaths.HomeEnvironmentVariable);
        Environment.SetEnvironmentVariable(DaemonPaths.HomeEnvironmentVariable, newValue);
        Home = resolvedHome;
    }

    public static EnvironmentScope SetFoundryHome(string value)
        => new(value, !string.IsNullOrEmpty(value)
            ? value
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".foundry"));

    public static EnvironmentScope ClearFoundryHome()
        => new(null, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".foundry"));

    public void Dispose()
        => Environment.SetEnvironmentVariable(DaemonPaths.HomeEnvironmentVariable, _previous);
}

/// <summary>
/// xUnit collection that serializes any test that mutates process-global
/// environment variables. Without this, parallel test execution (the xUnit
/// default) lets concurrent tests stomp on each other's <c>FOUNDRY_HOME</c>
/// scope.
/// </summary>
[CollectionDefinition(nameof(EnvironmentCollection), DisableParallelization = true)]
public sealed class EnvironmentCollection
{
}

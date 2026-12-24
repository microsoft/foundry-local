// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Tests.Config;

using Foundry.Core.Config;

/// <summary>
/// In-memory <see cref="IEnvironmentReader"/> for tests. Implements the
/// dictionary indexer so test setup reads naturally:
/// <c>new FakeEnv { ["FOUNDRYLOCAL_SERVER_PORT"] = "5274" }</c>.
/// </summary>
internal sealed class FakeEnv : IEnvironmentReader
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);

    public string? this[string key]
    {
        get => _values.TryGetValue(key, out var v) ? v : null;
        set => _values[key] = value;
    }

    public string? Get(string variableName) =>
        _values.TryGetValue(variableName, out var v) ? v : null;
}

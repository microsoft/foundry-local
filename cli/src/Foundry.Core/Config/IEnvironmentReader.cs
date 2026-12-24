// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Config;

/// <summary>
/// Reads environment variables. Abstracted so tests can override individual
/// <c>FOUNDRYLOCAL_*</c> values without mutating the process environment
/// (which would race other tests in the same xUnit collection).
/// </summary>
public interface IEnvironmentReader
{
    /// <summary>Returns the value of <paramref name="variableName"/>, or <c>null</c> if not set.</summary>
    string? Get(string variableName);
}

/// <summary>
/// Default <see cref="IEnvironmentReader"/> backed by <see cref="Environment.GetEnvironmentVariable(string)"/>.
/// Singleton; safe to share across the process.
/// </summary>
public sealed class ProcessEnvironmentReader : IEnvironmentReader
{
    public static readonly ProcessEnvironmentReader Instance = new();

    public string? Get(string variableName) => Environment.GetEnvironmentVariable(variableName);
}

// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Tests.Platform.Noise;

/// <summary>
/// Noise-suppressor tests mutate process-global state (env vars, <see cref="Console.Out"/>,
/// stdio handles) and therefore must run serially. This collection serializes every
/// noise-related test class without forcing the whole assembly into single-threaded mode.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NoiseSuppressorCollection
{
    public const string Name = "NoiseSuppressor (process-global state)";
}

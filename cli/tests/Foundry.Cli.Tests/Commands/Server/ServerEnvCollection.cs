// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Tests.Commands.Server;

/// <summary>
/// xUnit collection that serializes tests mutating <c>FOUNDRY_HOME</c>.
/// </summary>
[CollectionDefinition(nameof(ServerEnvCollection), DisableParallelization = true)]
public sealed class ServerEnvCollection
{
}

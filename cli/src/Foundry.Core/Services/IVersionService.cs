// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Services;

/// <summary>
/// Provides version information for the CLI assembly.
/// </summary>
public interface IVersionService
{
    string GetVersion();
}

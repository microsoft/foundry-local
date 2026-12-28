// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Config;

/// <summary>
/// Canonical user-facing key names accepted by <see cref="IConfigService.Get"/>,
/// <see cref="IConfigService.Set"/>, and <see cref="IConfigService.Reset"/>.
/// These are the strings users type at the CLI (e.g. <c>foundry config set port 5274</c>).
/// </summary>
public static class ConfigKeys
{
    public const string Port = "port";
    public const string CacheDirectory = "cache-directory";
    public const string IdleTimeoutMinutes = "idle-timeout-minutes";
    public const string LogLevel = "log-level";

    /// <summary>All recognised keys, in display order. Used by <c>config show</c> and validation.</summary>
    public static readonly IReadOnlyList<string> All = new[] { Port, CacheDirectory, IdleTimeoutMinutes, LogLevel };
}

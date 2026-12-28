// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon;

/// <summary>
/// Logging verbosity for <c>foundrylocald</c>. Surfaced as the
/// <c>--log-level</c> CLI option and consumed by
/// <c>DaemonLogging</c> to filter sink output.
/// </summary>
public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error,
}

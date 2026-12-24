// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Config;

/// <summary>
/// Names of every <c>FOUNDRYLOCAL_*</c> environment variable the CLI honours.
/// Centralised so renames stay in lock-step with documentation.
/// </summary>
public static class EnvironmentVariables
{
    /// <summary>Overrides the location of the <c>~/.foundry</c> directory (and therefore <c>config.json</c>).</summary>
    public const string Home = "FOUNDRYLOCAL_HOME";

    /// <summary>Server port (overrides config file, overridden by CLI <c>--port</c>).</summary>
    public const string ServerPort = "FOUNDRYLOCAL_SERVER_PORT";

    /// <summary>Set to any value to disable ANSI colour output.</summary>
    public const string NoColor = "FOUNDRYLOCAL_NO_COLOR";

    /// <summary>Set to any value to force ANSI colour output, even on non-TTY.</summary>
    public const string ForceColor = "FOUNDRYLOCAL_FORCE_COLOR";
}

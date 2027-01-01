// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;

namespace Foundry.Core.Daemon;

/// <summary>Transfers caller-relative path overrides to a detached daemon.</summary>
public static class DaemonLaunchEnvironment
{
    private const string PathOverrideArgument = "--internal-path-override";
    private static readonly string[] PathVariables =
        [DaemonPaths.HomeEnvironmentVariable, EnvironmentVariables.Home, DaemonAddress.RuntimeDirectoryEnvironmentVariable];

    // ShellExecute on Windows cannot specify a child environment. Use a private argv
    // prefix on both platforms instead of mutating the CLI's process environment.
    public static void AddPathOverrides(IList<string> arguments, IEnvironmentReader environment, string userProfile)
    {
        foreach (var name in PathVariables)
        {
            if (OperatingSystem.IsWindows() && name == DaemonAddress.RuntimeDirectoryEnvironmentVariable)
            {
                continue;
            }

            var value = environment.Get(name);
            if (string.IsNullOrEmpty(value) ||
                (name == EnvironmentVariables.Home && string.IsNullOrWhiteSpace(value)))
            {
                if (name == DaemonAddress.RuntimeDirectoryEnvironmentVariable || Path.IsPathFullyQualified(userProfile))
                {
                    continue;
                }

                // Without an absolute profile, both default homes depend on the caller's directory.
                value = Path.Combine(userProfile, DefaultConfigPathProvider.DefaultDirectoryName);
            }
            if (Path.IsPathFullyQualified(value))
            {
                continue;
            }

            arguments.Add(PathOverrideArgument);
            arguments.Add(name);
            arguments.Add(Path.GetFullPath(value));
        }
    }

    public static string[] ApplyPathOverrides(string[] arguments, Action<string, string> setEnvironmentVariable)
    {
        var index = 0;
        while (index < arguments.Length && arguments[index] == PathOverrideArgument)
        {
            if (arguments.Length - index < 3 ||
                !PathVariables.Contains(arguments[index + 1], StringComparer.Ordinal) ||
                !Path.IsPathFullyQualified(arguments[index + 2]))
            {
                throw new ArgumentException("Invalid daemon launch path override.", nameof(arguments));
            }

            setEnvironmentVariable(arguments[index + 1], arguments[index + 2]);
            index += 3;
        }

        return index == 0 ? arguments : arguments[index..];
    }
}

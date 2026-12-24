// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Tests;

/// <summary>
/// Locates the repository root by walking up from the test binary's base
/// directory until it finds the solution file. Centralised so the
/// reference-rule tests don't each re-implement the walk.
/// </summary>
internal static class RepoLayout
{
    private const string SolutionFileName = "foundry-local-cli.sln";

    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, SolutionFileName)))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate {SolutionFileName} above {AppContext.BaseDirectory}.");
    }
}

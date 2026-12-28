// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.RegularExpressions;

namespace Foundry.Daemon.Tests;

/// <summary>
/// The WinML 2.0 build flavor (Microsoft.AI.Foundry.Local.WinML) must be
/// invisible to end-users: identical command surface, identical UX, identical
/// strings. The flavor selection lives only in MSBuild
/// (Directory.Build.props, Foundry.Daemon.csproj). Any leak of "WinML" or
/// "WindowsAppSDK" into shipped C# source is a regression because it can
/// surface as a user-visible string (help text, status output, logs, etc.).
/// </summary>
public sealed class WinMlInvisibilityTests
{
    private static readonly Regex ForbiddenStringPattern = new(
        @"WinML|WindowsAppSDK",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    [Trait("Category", "Unit")]
    public void SourceCode_DoesNotMentionWinMl_OrWindowsAppSdk()
    {
        var sourceRoot = Path.Combine(RepoLayout.Root, "src");
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
        {
            var lineNumber = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNumber++;
                if (ForbiddenStringPattern.IsMatch(line))
                {
                    offenders.Add($"{Path.GetRelativePath(RepoLayout.Root, file)}:{lineNumber}: {line.Trim()}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "WinML/WindowsAppSDK leaked into shipped C# source (must stay in MSBuild only):" +
            Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }
}

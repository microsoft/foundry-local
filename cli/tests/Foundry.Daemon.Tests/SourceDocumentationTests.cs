// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Tests;

public sealed class SourceDocumentationTests
{
    private static readonly System.Text.RegularExpressions.Regex PlanningReferencePattern = new(
        @"\bAMD-\d+\b|\bPhase\s+\d+(?:\.\d+)*\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    [Fact]
    [Trait("Category", "Unit")]
    public void SourceComments_DoNotReference_InternalPlanningIds()
    {
        var sourceRoot = Path.Combine(RepoLayout.Root, "src");
        var files = Directory.EnumerateFiles(sourceRoot, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var lineNumber = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNumber++;
                if (PlanningReferencePattern.IsMatch(line))
                {
                    offenders.Add($"{Path.GetRelativePath(RepoLayout.Root, file)}:{lineNumber}");
                }
            }
        }

        Assert.Empty(offenders);
    }
}

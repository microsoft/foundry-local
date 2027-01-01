// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Xml.Linq;

namespace Foundry.Daemon.Tests;

/// <summary>
/// Enforces production project-reference and SDK-package ownership rules.
/// </summary>
public class ReferenceRulesTests
{
    private static readonly string[] ShippedRids = ["win-x64", "win-arm64", "osx-arm64", "linux-x64", "linux-arm64"];

    private static string RepoRoot => RepoLayout.Root;

    private static string CsprojPath(string projectName, string subdir)
        => Path.Combine(RepoRoot, subdir, projectName, $"{projectName}.csproj");

    // --- Active rules (enforceable today) --------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void FoundryCli_DoesNotProjectReference_FoundryDaemon()
    {
        var refs = ReadProjectReferences(CsprojPath("Foundry.Cli", "src"));

        Assert.DoesNotContain("Foundry.Daemon", refs);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FoundryDaemonClient_DoesNotProjectReference_FoundryDaemon()
    {
        var refs = ReadProjectReferences(CsprojPath("Foundry.DaemonClient", "src"));

        Assert.DoesNotContain("Foundry.Daemon", refs);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FoundryDaemon_DoesNotProjectReference_FoundryCli()
    {
        var refs = ReadProjectReferences(CsprojPath("Foundry.Daemon", "src"));

        Assert.DoesNotContain("Foundry.Cli", refs);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FoundryDaemon_DoesNotProjectReference_FoundryDaemonClient()
    {
        var refs = ReadProjectReferences(CsprojPath("Foundry.Daemon", "src"));

        Assert.DoesNotContain("Foundry.DaemonClient", refs);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FoundryCore_DoesNotProjectReference_AnyOtherSrcProject()
    {
        var refs = ReadProjectReferences(CsprojPath("Foundry.Core", "src"));

        Assert.DoesNotContain("Foundry.Cli", refs);
        Assert.DoesNotContain("Foundry.Daemon", refs);
        Assert.DoesNotContain("Foundry.DaemonClient", refs);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FoundryDaemonClient_OnlyProjectReferences_FoundryCore()
    {
        var refs = ReadProjectReferences(CsprojPath("Foundry.DaemonClient", "src"));

        Assert.Equal(new[] { "Foundry.Core" }, refs);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FoundryDaemon_ReferencesCoreAndConditionallyTheCheckoutSdk()
    {
        var project = XDocument.Load(CsprojPath("Foundry.Daemon", "src"));
        var references = project.Descendants("ProjectReference").ToArray();

        Assert.Equal(2, references.Length);
        var sdk = Assert.Single(references, reference =>
            (string?)reference.Attribute("Include") == "../../../sdk/cs/src/Microsoft.AI.Foundry.Local.csproj");
        Assert.Equal("'$(FoundryLocalNativeBinDir)' != ''", (string?)sdk.Parent!.Attribute("Condition"));
        var core = Assert.Single(references.Except([sdk]));
        Assert.Equal(@"..\Foundry.Core\Foundry.Core.csproj", (string?)core.Attribute("Include"));
        Assert.Null(core.Parent!.Attribute("Condition"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FoundryCli_DoesNotTransitivelyReference_FoundrySdkNuGet()
    {
        AssertNoSdkLeak("Foundry.Cli");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FoundryDaemonClient_DoesNotTransitivelyReference_FoundrySdkNuGet()
    {
        AssertNoSdkLeak("Foundry.DaemonClient");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void LocalBuildPolicy_HasFiveRidsAndNoLegacyWinMlFlavor()
    {
        Assert.Contains(
            "$([System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier)",
            Read("Directory.Build.props"),
            StringComparison.Ordinal);
        Assert.Contains(
            $"SUPPORTED_RIDS = ({string.Join(", ", ShippedRids.Select(rid => $"\"{rid}\""))})",
            Read("build.py"),
            StringComparison.Ordinal);

        string[] surfaces =
        [
            "Directory.Build.props", "Directory.Packages.props", "build.py",
            "src/Foundry.Daemon/Foundry.Daemon.csproj", "packaging/windows/package.py",
            "packaging/PACKAGING.md", "docs/CLI-REFERENCE.md", "docs/CONTRIBUTING.md",
        ];
        string[] retiredMarkers =
        [
            "win_x64_" + "winml", "win_arm64_" + "winml", "Use" + "WinML",
            "--" + "winml", "--" + "flavor", "-" + "winml",
        ];
        foreach (var surface in surfaces)
        {
            Assert.All(retiredMarkers, marker =>
                Assert.DoesNotContain(marker, Read(surface), StringComparison.OrdinalIgnoreCase));
        }

    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProductionAdapters_UseSdk2TypedSessionSurface()
    {
        var sources = Read("src/Foundry.Daemon/Sdk/ChatService.cs") +
            Read("src/Foundry.Daemon/Sdk/SdkAudioBackend.cs");
        Assert.All(new[]
        {
            "ChatSession", "AudioSession", "new Request()", "RequestOptions",
            "MessageItem", "AudioItem", "SpeechSegmentItem", "SpeechResultItem",
        }, symbol => Assert.Contains(symbol, sources, StringComparison.Ordinal));
        Assert.All(new[]
        {
            "GetChat" + "ClientAsync", "GetAudio" + "ClientAsync", "OpenAI" + "AudioClient",
            "LiveAudio" + "TranscriptionSession", "Betalgo.Ranul." + "OpenAI",
        }, symbol => Assert.DoesNotContain(symbol, sources, StringComparison.Ordinal));
    }

    private static string Read(string relativePath) => File.ReadAllText(
        Path.Combine(RepoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    private static void AssertNoSdkLeak(string projectName)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var sdkPackages = FindSdkPackages(projectName, visited);

        Assert.Empty(sdkPackages);
    }

    // --- Helpers ---------------------------------------------------------

    /// <summary>
    /// Returns the bare project names (e.g. <c>Foundry.Core</c>) referenced by
    /// the given .csproj's <c>&lt;ProjectReference Include="..."/&gt;</c> items.
    /// </summary>
    private static string[] ReadProjectReferences(string csprojPath)
    {
        Assert.True(File.Exists(csprojPath), $"csproj not found: {csprojPath}");

        var doc = XDocument.Load(csprojPath);

        // .csproj files in this repo do not declare a default namespace, so
        // we can match elements by local name without prefix gymnastics.
        return doc.Descendants("ProjectReference")
            .Select(e => (string?)e.Attribute("Include"))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => Path.GetFileNameWithoutExtension(s!.Replace('\\', '/')))
            .ToArray();
    }

    private static string[] FindSdkPackages(string projectName, HashSet<string> visited)
    {
        if (!visited.Add(projectName))
        {
            return Array.Empty<string>();
        }

        var csprojPath = CsprojPath(projectName, "src");
        var directPackages = ReadPackageReferences(csprojPath)
            .Where(IsFoundrySdkPackage)
            .Select(p => $"{projectName}:{p}");

        var transitivePackages = ReadProjectReferences(csprojPath)
            .SelectMany(child => FindSdkPackages(child, visited));

        return directPackages.Concat(transitivePackages).ToArray();
    }

    private static string[] ReadPackageReferences(string csprojPath)
    {
        Assert.True(File.Exists(csprojPath), $"csproj not found: {csprojPath}");

        var doc = XDocument.Load(csprojPath);
        return doc.Descendants("PackageReference")
            .Select(e => (string?)e.Attribute("Include"))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToArray();
    }

    private static bool IsFoundrySdkPackage(string packageId) =>
        packageId.Equals("Microsoft.AI.Foundry.Local", StringComparison.OrdinalIgnoreCase) ||
        packageId.Equals("Microsoft.AI.Foundry.Local.Runtime", StringComparison.OrdinalIgnoreCase);
}

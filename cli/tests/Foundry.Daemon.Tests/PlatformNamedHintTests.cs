// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.RegularExpressions;

namespace Foundry.Daemon.Tests;

/// <summary>
/// Scans <c>src/</c> for OS-named phrases that would leak into user-visible
/// strings (error messages, hints, slash-command help, etc.). Mirrors
/// <see cref="SourceDocumentationTests"/>: a single regex sweep, a small
/// allow-list of legitimate exemptions (class names, XML docs, P/Invoke
/// platform attributes), and a snapshot-style assertion that lists every
/// remaining offender.
/// </summary>
/// <remarks>
/// <para>
/// The goal of this audit is uniform UX across published RIDs: the same
/// binary, run on macOS or Linux, should never tell the user to "run on
/// Windows" or "this isn't supported on macOS" — the wording should be
/// platform-neutral and route the user to a working alternative.
/// </para>
/// <para>
/// The allow-list intentionally exempts the
/// <see cref="Foundry.Cli.Commands.Transcribe.Input.WindowsRawConsoleKeyEventReader"/>
/// class name and its XML doc since the name itself is correct (it is the
/// Windows-only key reader) and the doc is informational. Other exemptions
/// are line-level: a file path qualifies a line if its substring matches.
/// </para>
/// </remarks>
public sealed class PlatformNamedHintTests
{
    // OS-named phrases that should never appear in user-facing strings.
    // Each is a complete phrase so substrings ("on macOS" inside "based on macOS conventions")
    // still trip and need explicit allow-listing.
    private static readonly Regex BlacklistedPhrases = new(
        @"\b(?:Windows|macOS|Linux)\s+console\b|" +
        @"\bRun\s+on\s+(?:Windows|macOS|Linux)\b|" +
        @"\bnot\s+supported\s+on\s+(?:Windows|macOS|Linux)\b|" +
        @"\bonly\s+on\s+(?:Windows|macOS|Linux)\b|" +
        @"\bRun\s+in\s+an\s+interactive\s+Windows\s+console\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Files whose entire contents are exempt — these contain legitimate
    // Windows references (class name, XML doc describing Windows behaviour)
    // that are not user-visible string literals.
    private static readonly string[] ExemptFilePathSuffixes = new[]
    {
        // WindowsRawConsoleKeyEventReader's name and xmldoc legitimately
        // mention "Windows" — exempted by spec.
        Path.Combine("Foundry.Cli", "Commands", "Transcribe", "Input", "WindowsRawConsoleKeyEventReader.cs"),
        // Sibling abstraction whose xmldoc cross-references the Windows reader.
        Path.Combine("Foundry.Cli", "Commands", "Transcribe", "Input", "IKeyEventReader.cs"),
    };

    [Fact]
    [Trait("Category", "Unit")]
    public void UserVisibleStrings_DoNotNameOperatingSystems()
    {
        var sourceRoot = Path.Combine(RepoLayout.Root, "src");
        var files = Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories);

        var offenders = new List<string>();
        foreach (var file in files)
        {
            if (IsExempt(file))
            {
                continue;
            }

            var lineNumber = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNumber++;
                if (IsCommentLine(line))
                {
                    continue;
                }

                if (ContainsBlacklistedPhraseInStringLiteral(line))
                {
                    offenders.Add($"{Path.GetRelativePath(RepoLayout.Root, file)}:{lineNumber}: {line.Trim()}");
                }
            }
        }

        Assert.Empty(offenders);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Scanner_DetectsBlacklistedPhrase_InSyntheticString()
    {
        // Regression guard: prove the scanner actually fires when a
        // forbidden phrase appears in a string literal, and that it skips
        // identical wording in a code comment.
        const string violatingLiteral = "    hint: \"Run in an interactive Windows console, or use /add.\";";
        const string macOsViolation = "    message: \"Microphone recording is not supported on macOS yet.\";";
        const string linuxViolation = "    hint: \"Run on Linux to use this feature.\";";
        const string commentMentionOk = "    // Windows console encoding is OEM by default.";
        const string acceptableLiteral = "    msg: \"Live microphone recording isn't available in this build.\";";

        Assert.True(ContainsBlacklistedPhraseInStringLiteral(violatingLiteral));
        Assert.True(ContainsBlacklistedPhraseInStringLiteral(macOsViolation));
        Assert.True(ContainsBlacklistedPhraseInStringLiteral(linuxViolation));
        Assert.False(ContainsBlacklistedPhraseInStringLiteral(commentMentionOk));
        Assert.False(ContainsBlacklistedPhraseInStringLiteral(acceptableLiteral));
    }

    private static bool IsCommentLine(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("*", StringComparison.Ordinal);
    }

    private static bool ContainsBlacklistedPhraseInStringLiteral(string line)
    {
        // Walk the line and pull out each "..." segment. Escaped quotes (\")
        // and verbatim strings (@"...") are handled approximately: we treat
        // any "..." region between unescaped quotes as a candidate. False
        // positives here would only over-flag and force the allow-list to
        // grow, which is the safer failure mode.
        var inString = false;
        var literal = new System.Text.StringBuilder();
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"' && (i == 0 || line[i - 1] != '\\'))
            {
                if (inString)
                {
                    if (BlacklistedPhrases.IsMatch(literal.ToString()))
                    {
                        return true;
                    }
                    literal.Clear();
                }
                inString = !inString;
                continue;
            }

            if (inString)
            {
                literal.Append(c);
            }
        }

        return false;
    }

    private static bool IsExempt(string fullPath)
    {
        foreach (var suffix in ExemptFilePathSuffixes)
        {
            if (fullPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}

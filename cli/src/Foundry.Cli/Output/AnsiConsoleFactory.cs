// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Spectre.Console;

namespace Foundry.Cli.Output;

/// <summary>
/// Builds the <see cref="IAnsiConsole"/> used by <c>TextRenderer</c> and
/// <c>SpectrePromptService</c>, honouring the <c>FOUNDRYLOCAL_NO_COLOR</c> /
/// <c>FOUNDRYLOCAL_FORCE_COLOR</c> environment variables.
/// </summary>
/// <remarks>
/// <para>
/// Precedence (first match wins):
/// <list type="number">
///   <item><c>FOUNDRYLOCAL_NO_COLOR</c> set to any value (including empty) →
///         colours OFF, ANSI sequences suppressed.</item>
///   <item><c>FOUNDRYLOCAL_FORCE_COLOR</c> set to any value → colours ON
///         (true-colour) and ANSI ON, even when the host console is not a TTY.
///         This is what enables coloured output to be captured into pipes from
///         tests and CI logs that opt in.</item>
///   <item>Otherwise → Spectre auto-detects from the host console.</item>
/// </list>
/// </para>
/// <para>
/// Returning a freshly-built <see cref="IAnsiConsole"/> (rather than mutating
/// <see cref="AnsiConsole.Console"/>) keeps env-var handling local to the DI
/// composition root; tests can inject a Spectre <c>TestConsole</c> directly.
/// </para>
/// </remarks>
internal static class AnsiConsoleFactory
{
    internal const string NoColorEnvVar = "FOUNDRYLOCAL_NO_COLOR";
    internal const string ForceColorEnvVar = "FOUNDRYLOCAL_FORCE_COLOR";

    /// <summary>
    /// Builds an <see cref="IAnsiConsole"/> for the given output writer using
    /// the current process environment.
    /// </summary>
    public static IAnsiConsole Create(TextWriter? output = null)
    {
        return Create(
            output ?? Console.Out,
            Environment.GetEnvironmentVariable(NoColorEnvVar),
            Environment.GetEnvironmentVariable(ForceColorEnvVar));
    }

    /// <summary>
    /// Pure builder used by tests so the env-var precedence can be exercised
    /// without mutating the process environment (which would race other tests).
    /// </summary>
    internal static IAnsiConsole Create(TextWriter output, string? noColor, string? forceColor)
    {
        ArgumentNullException.ThrowIfNull(output);

        var settings = new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(output),
        };

        if (noColor is not null)
        {
            // Any value (even empty string) disables colour, mirroring no-color.org.
            settings.ColorSystem = ColorSystemSupport.NoColors;
            settings.Ansi = AnsiSupport.No;
        }
        else if (forceColor is not null)
        {
            settings.ColorSystem = ColorSystemSupport.TrueColor;
            settings.Ansi = AnsiSupport.Yes;
        }
        else
        {
            settings.ColorSystem = ColorSystemSupport.Detect;
            settings.Ansi = AnsiSupport.Detect;
        }

        return AnsiConsole.Create(settings);
    }
}

// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform.Process;

/// <summary>
/// Result of running a child process to completion.
/// </summary>
internal sealed record ProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError);

/// <summary>
/// Test seam wrapping <see cref="System.Diagnostics.Process"/>. All platform services route
/// their shell-outs through this interface so unit tests can substitute deterministic
/// fakes via NSubstitute.
/// </summary>
internal interface IProcessRunner
{
    /// <summary>
    /// Runs <paramref name="fileName"/> with <paramref name="arguments"/> to completion.
    /// Writes <paramref name="stdin"/> to the process's standard input when provided.
    /// </summary>
    /// <returns>
    /// A <see cref="ProcessRunResult"/> describing exit code, stdout and stderr.
    /// </returns>
    /// <exception cref="FileNotFoundException">The helper could not be resolved.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">The resolved helper could not be started.</exception>
    ProcessRunResult Run(
        string fileName,
        IReadOnlyList<string> arguments,
        string? stdin = null,
        int timeoutMs = 10_000);

    /// <summary>
    /// Same as <see cref="Run"/> but returns <c>null</c> when the executable cannot be
    /// found or started instead of throwing. Used by callers that probe for optional
    /// helpers (e.g. <c>xclip</c>/<c>xsel</c>/<c>wl-copy</c> on Linux).
    /// </summary>
    ProcessRunResult? TryRun(
        string fileName,
        IReadOnlyList<string> arguments,
        string? stdin = null,
        int timeoutMs = 10_000);

    /// <summary>
    /// Spawns <paramref name="fileName"/> detached; does not wait for exit. Used for
    /// fire-and-forget side effects like opening the browser or file explorer.
    /// </summary>
    /// <param name="useShellExecute">
    /// When <c>true</c>, lets the OS resolve the handler for a target such as a URL.
    /// </param>
    /// <exception cref="FileNotFoundException">Direct launch could not resolve the helper.</exception>
    void Start(
        string fileName,
        IReadOnlyList<string> arguments,
        bool useShellExecute = false);
}

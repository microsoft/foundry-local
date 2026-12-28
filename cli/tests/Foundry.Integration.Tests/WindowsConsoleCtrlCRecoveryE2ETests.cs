// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace Foundry.Integration.Tests;

/// <summary>
/// Exercises Program.InvokeAsync and the production command tree in a dedicated
/// executable attached to a real Windows console. The host substitutes only the
/// existing command-composition service seam; System.CommandLine, ChatCommandTree,
/// ChatLoop, console event delivery, and externally typed stdin are all real.
/// </summary>
[Trait("Category", "E2E")]
public sealed class WindowsConsoleCtrlCRecoveryE2ETests
{
    [Theory]
    [InlineData("active")]
    [InlineData("run-chat")]
    public async Task ProgramInteractiveChat_ActiveCancelRecoveryThenIdleCtrlC_ExitsWithoutReplay(
        string mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var host = StartHost(mode);

        await host.WaitForOutputAsync("PROMPT_READY:1", TimeSpan.FromSeconds(10));
        await host.WriteLineAsync("Write a long response that will be cancelled");
        await host.WaitForOutputAsync("PROMPT_READY:2", TimeSpan.FromSeconds(10));

        var outputAfterCancellation = host.CapturedOutput.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains(
            "partial response that must not commit\nINFO:Response cancelled.\nPROMPT_READY:2",
            outputAfterCancellation);

        // System.CommandLine's production timeout is five seconds. Remaining
        // alive beyond seven proves that the same CTRL_C_EVENT did not retain a
        // second invocation-lifetime owner after ChatLoop recovered.
        await Task.Delay(TimeSpan.FromSeconds(7.25));
        Assert.False(host.Process.HasExited, host.Diagnostics);

        await host.WriteLineAsync("Reply with exactly: RECOVERY_OK");
        await host.WaitForOutputAsync("RECOVERY_OK", TimeSpan.FromSeconds(10));
        await host.WaitForOutputAsync("PROMPT_READY:3", TimeSpan.FromSeconds(10));
        await host.WaitForExitAsync(TimeSpan.FromSeconds(10));

        var output = await host.ReadRemainingOutputAsync();
        Assert.True(host.Process.ExitCode == 0, host.Diagnostics);
        Assert.Contains("INFO:Response cancelled.", output);
        Assert.Contains("PROGRAM_EXIT:0", output);
        Assert.Contains("CTRL_C_EVENTS:1", output);
        Assert.Contains("IDLE_CTRL_C_KEYS:1", output);
        Assert.Contains("GENERATION_CALLS:2", output);
        Assert.Contains("GENERATION_PROMPT:1:Write a long response that will be cancelled", output);
        Assert.Contains("GENERATION_PROMPT:2:Reply with exactly: RECOVERY_OK", output);
        Assert.Contains("CANCELLED_MESSAGES:1", output);
        Assert.DoesNotContain("GENERATION_STARTED:3:", output);
    }

    [Fact]
    public async Task ProgramChat_CtrlCEventWhileIdle_ExitsReplCleanly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var host = StartHost("idle");

        await host.WaitForOutputAsync("PROMPT_READY:1", TimeSpan.FromSeconds(10));
        var exit = Stopwatch.StartNew();
        await host.WaitForOutputAsync("CTRL_C_EVENT_SENT", TimeSpan.FromSeconds(10));
        await host.WaitForExitAsync(TimeSpan.FromSeconds(10));
        exit.Stop();

        var output = await host.ReadRemainingOutputAsync();
        Assert.True(host.Process.ExitCode == 0, host.Diagnostics);
        Assert.True(exit.Elapsed < TimeSpan.FromSeconds(3),
            "idle chat should handle CTRL_C_EVENT as a clean REPL exit, not wait for the five-second process-termination timeout");
        Assert.Contains("PROGRAM_EXIT:0", output);
        Assert.Contains("CTRL_C_EVENTS:1", output);
        Assert.Contains("GENERATION_CALLS:0", output);
    }

    [Theory]
    [InlineData("noninteractive")]
    [InlineData("noninteractive-file")]
    public async Task ProgramOneShot_CtrlCEvent_RetainsNormalBoundedProcessTermination(string mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var host = StartHost(mode);

        await host.WaitForOutputAsync("NONINTERACTIVE_OPERATION_WAITING", TimeSpan.FromSeconds(10));
        var termination = Stopwatch.StartNew();
        await host.WaitForOutputAsync("CTRL_C_EVENT_SENT", TimeSpan.FromSeconds(10));
        await host.WaitForExitAsync(TimeSpan.FromSeconds(10));
        termination.Stop();

        Assert.True(host.Process.ExitCode != 0, host.Diagnostics);
        Assert.True(termination.Elapsed < TimeSpan.FromSeconds(8), host.Diagnostics);
    }

    [Theory]
    [InlineData("line-redirected")]
    [InlineData("run-line-redirected")]
    [InlineData("line-non-ansi")]
    public async Task ProgramLineInput_CtrlCWhileStdinStaysOpen_ExitsWithoutNewline(string mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var host = StartHost(mode);
        await host.WaitForOutputAsync("LINE_INPUT_WAITING", TimeSpan.FromSeconds(10));
        await host.WaitForOutputAsync("CTRL_C_EVENT_SENT", TimeSpan.FromSeconds(10));
        await host.WaitForExitAsync(TimeSpan.FromSeconds(3));

        var output = await host.ReadRemainingOutputAsync();
        Assert.True(host.Process.ExitCode == 0, host.Diagnostics);
        Assert.Contains("PROGRAM_EXIT:0", output);
        Assert.Contains("CTRL_C_EVENTS:1", output);
        Assert.Contains("GENERATION_CALLS:0", output);
    }

    [Fact]
    public async Task ProgramChat_CtrlCDuringModelPicker_ExitsWithoutAnotherKey()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var host = StartHost("picker");
        await host.WaitForOutputAsync("PICKER_WAITING", TimeSpan.FromSeconds(10));
        await host.WaitForOutputAsync("CTRL_C_EVENT_SENT", TimeSpan.FromSeconds(10));
        await host.WaitForExitAsync(TimeSpan.FromSeconds(3));

        var output = await host.ReadRemainingOutputAsync();
        Assert.True(host.Process.ExitCode == 130, host.Diagnostics);
        Assert.Contains("PROGRAM_EXIT:130", output);
        Assert.Contains("CTRL_C_EVENTS:1", output);
        Assert.Contains("GENERATION_CALLS:0", output);
    }

    [Theory]
    [InlineData("transcribe-key-fallback")]
    [InlineData("transcribe-key-raw")]
    public async Task ProgramTranscribe_KeyReader_CtrlCWhileIdle_ExitsWithoutAnotherKey(string mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var host = StartHost(mode);
        await host.WaitForOutputAsync("TRANSCRIBE_KEY_FALLBACK_WAITING", TimeSpan.FromSeconds(10));
        await host.WaitForOutputAsync("CTRL_C_EVENT_SENT", TimeSpan.FromSeconds(10));
        await host.WaitForExitAsync(TimeSpan.FromSeconds(3));

        var output = await host.ReadRemainingOutputAsync();
        Assert.True(host.Process.ExitCode == 0, host.Diagnostics);
        Assert.Contains("PROGRAM_EXIT:0", output);
        Assert.Contains("CTRL_C_EVENTS:1", output);
        Assert.Contains("INFO:Transcription session ended.", output);
    }

    [Fact]
    public async Task ProgramRunSpeech_CtrlCEvent_ExitsSessionCleanly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var host = StartHost("run-speech");

        await host.WaitForOutputAsync("TRANSCRIBE_INPUT_READY", TimeSpan.FromSeconds(10));
        var exit = Stopwatch.StartNew();
        await host.WaitForOutputAsync("CTRL_C_EVENT_SENT", TimeSpan.FromSeconds(10));
        await host.WaitForExitAsync(TimeSpan.FromSeconds(10));
        exit.Stop();

        var output = await host.ReadRemainingOutputAsync();
        Assert.True(host.Process.ExitCode == 0, host.Diagnostics);
        Assert.True(exit.Elapsed < TimeSpan.FromSeconds(3),
            "run's speech branch must retain a command-owned Ctrl+C handler and complete cleanup");
        Assert.Contains("TRANSCRIBE_INPUT_DISPOSED", output);
        Assert.Contains("INFO:Transcription session ended.", output);
        Assert.Contains("PROGRAM_EXIT:0", output);
        Assert.Contains("CTRL_C_EVENTS:1", output);
        Assert.Contains("GENERATION_CALLS:0", output);
    }

    [Fact]
    public async Task ProgramTranscribeStandalone_CtrlCEventDuringSummarize_CancelsTurnAndSurvivesTerminationTimeout()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var host = StartHost("transcribe");

        // The scripted key reader types `/summarize`; the host chat service
        // streams one chunk, emits this marker, then fires a single CTRL_C_EVENT.
        await host.WaitForOutputAsync("SUMMARIZE_STREAM_CHUNK_OBSERVED", TimeSpan.FromSeconds(15));
        // Single-owner cancellation cancels only the post-processing turn...
        await host.WaitForOutputAsync("/summarize cancelled.", TimeSpan.FromSeconds(10));
        // ...and the transcribe session returns to its prompt instead of exiting.
        await host.WaitForOutputAsync("TRANSCRIBE_PROMPT_RECOVERED", TimeSpan.FromSeconds(10));

        // System.CommandLine's former process-termination timeout is five seconds.
        // Remaining alive beyond seven proves standalone transcribe is the single
        // Ctrl+C owner: the same CTRL_C_EVENT did not also retain an
        // invocation-lifetime owner that force-terminates after the timeout.
        await Task.Delay(TimeSpan.FromSeconds(7.25));
        Assert.False(host.Process.HasExited, host.Diagnostics);

        await host.WriteLineAsync("EXIT");
        await host.WaitForExitAsync(TimeSpan.FromSeconds(10));

        var output = await host.ReadRemainingOutputAsync();
        Assert.True(host.Process.ExitCode == 0, host.Diagnostics);
        Assert.Contains("PROGRAM_EXIT:0", output);
        Assert.Contains("CTRL_C_EVENTS:1", output);
        Assert.Contains("INFO:Transcription session ended.", output);
        Assert.Contains("TRANSCRIBE_INPUT_DISPOSED", output);
    }

    [Fact]
    public async Task ProgramChat_QuitCommandAfterActiveCancel_ExitsReplCleanly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var host = StartHost("active");

        await host.WaitForOutputAsync("PROMPT_READY:1", TimeSpan.FromSeconds(10));
        await host.WriteLineAsync("FIRST");
        // Ctrl+C cancelled the active generation and returned to the prompt
        // (behaviour 1). `/quit` is an explicit clean exit, exactly like `/exit`
        // (behaviour 3) — proven through the real command path, not a mock.
        await host.WaitForOutputAsync("PROMPT_READY:2", TimeSpan.FromSeconds(10));
        await host.WriteLineAsync("/quit");
        await host.WaitForExitAsync(TimeSpan.FromSeconds(10));

        var output = await host.ReadRemainingOutputAsync();
        Assert.True(host.Process.ExitCode == 0, host.Diagnostics);
        Assert.Contains("PROGRAM_EXIT:0", output);
        Assert.Contains("CTRL_C_EVENTS:1", output);
        // The active turn was cancelled, not replayed, before the explicit /quit.
        Assert.Contains("GENERATION_CALLS:1", output);
        Assert.DoesNotContain("GENERATION_STARTED:2:", output);
    }

    private static ConsoleHostProcess StartHost(string mode)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FindHostExecutable(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(mode);

        return new ConsoleHostProcess(
            Process.Start(startInfo)
                ?? throw new InvalidOperationException("Unable to start the console-control host."));
    }

    private static string FindHostExecutable()
    {
        // The path is emitted at build time by Foundry.Integration.Tests.csproj
        // (see EmitConsoleCtrlCRecoveryHostPath). Reading it back avoids guessing
        // the artifacts folder layout or inferring the configuration from the
        // test output directory — both of which silently broke on a clean
        // Release solution build. If the metadata is absent or the file does not
        // exist we fail loudly: the host must be built as a dependency before the
        // E2E runs with --no-build; we never rebuild or fall back to a stale copy.
        var attribute = typeof(WindowsConsoleCtrlCRecoveryE2ETests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => string.Equals(a.Key, "ConsoleCtrlCRecoveryHostPath", StringComparison.Ordinal));

        if (attribute is null || string.IsNullOrWhiteSpace(attribute.Value))
        {
            throw new InvalidOperationException(
                "The console-control host path was not emitted into the test assembly. " +
                "Foundry.Integration.Tests must build the ConsoleCtrlCRecoveryHost project reference " +
                "(EmitConsoleCtrlCRecoveryHostPath) before the E2E suite runs.");
        }

        if (!File.Exists(attribute.Value))
        {
            throw new FileNotFoundException(
                "The console-control host was not built as an integration-test dependency. " +
                "Run a full solution build (Debug or Release) before the E2E suite so the host " +
                "exists at its recorded location; the E2E must not rebuild during a --no-build run.",
                attribute.Value);
        }

        return attribute.Value;
    }

    private sealed class ConsoleHostProcess : IAsyncDisposable
    {
        private readonly StringBuilder _stdout = new();
        private readonly Task<string> _stderr;

        public ConsoleHostProcess(Process process)
        {
            Process = process;
            Process.StandardInput.AutoFlush = true;
            _stderr = Process.StandardError.ReadToEndAsync();
        }

        public Process Process { get; }

        public string CapturedOutput => _stdout.ToString();

        public string Diagnostics =>
            $"{Environment.NewLine}stdout:{Environment.NewLine}{_stdout}" +
            $"{Environment.NewLine}stderr:{Environment.NewLine}{(_stderr.IsCompletedSuccessfully ? _stderr.Result : "<pending>")}";

        public async Task WaitForOutputAsync(string marker, TimeSpan timeout)
        {
            using var cancellation = new CancellationTokenSource(timeout);
            while (true)
            {
                var line = await Process.StandardOutput.ReadLineAsync(cancellation.Token);
                if (line is null)
                {
                    throw new InvalidOperationException(
                        $"Console-control host exited before emitting '{marker}'.{Diagnostics}");
                }

                _stdout.AppendLine(line);
                if (line.Contains(marker, StringComparison.Ordinal))
                {
                    return;
                }
            }
        }

        public Task WriteLineAsync(string line) => Process.StandardInput.WriteLineAsync(line);

        public async Task WaitForExitAsync(TimeSpan timeout)
        {
            using var cancellation = new CancellationTokenSource(timeout);
            try
            {
                await Process.WaitForExitAsync(cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw new TimeoutException($"Console-control host did not exit.{Diagnostics}");
            }
        }

        public async Task<string> ReadRemainingOutputAsync()
        {
            _stdout.Append(await Process.StandardOutput.ReadToEndAsync());
            _ = await _stderr;
            return _stdout.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
                await Process.WaitForExitAsync();
            }

            Process.Dispose();
        }
    }
}

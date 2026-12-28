// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using Foundry.Cli.Cli;
using Foundry.Cli.Commands.Cache;
using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Config;
using Foundry.Cli.Commands.Diagnostics;
using Foundry.Cli.Commands.Embed;
using Foundry.Cli.Commands.Index;
using Foundry.Cli.Commands.Models;
using Foundry.Cli.Commands.Predictive;
using Foundry.Cli.Commands.Run;
using Foundry.Cli.Commands.Server;
using Foundry.Cli.Errors;
using Foundry.Cli.Output;
using Foundry.Cli.Prompts;
using Foundry.Cli.Sdk;
using Foundry.Core.Config;
using Foundry.Core.Errors;
using Foundry.Core.LocalIndex;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Services;
using Foundry.DaemonClient;
using Foundry.DaemonClient.Progress;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli;

/// <summary>
/// CLI entry point.
///
/// CLI entry point responsibilities:
/// - System.CommandLine root + global options (--output, plus built-in --help / --version).
/// - Fully wired command groups for model, cache, config, chat, completion,
///   run, transcribe, server, diagnostics, and support reports.
/// - Centralised unknown-command handling with Levenshtein-based "did you mean?" hints,
///   driven by the parser's own <see cref="ParseResult"/> rather than raw token scanning.
/// - Composition-time DI with platform-conditional <see cref="IPlatformService"/> registration,
///   built lazily so <c>--help</c>/<c>--version</c>/unknown-command paths don't pay for it.
/// - Centralised error-handler middleware: parser errors and unhandled exceptions
///   are funneled through <see cref="ErrorClassifier"/> and rendered by
///   <see cref="ConsoleErrorRenderer"/> with structured exit codes.
///
/// </summary>
public static class Program
{
    /// <summary>
    /// Global <c>--output</c>/<c>-o</c> option. Exposed internally so tests can parse
    /// argument arrays and assert the bound value.
    /// </summary>
    internal static readonly Option<OutputMode> OutputOption = new("--output", "-o")
    {
        Description = "Output format (text|json). Defaults to text.",
        DefaultValueFactory = _ => OutputMode.Text,
        HelpName = "format",
        // Recursive so the flag parses whether placed before or after the
        // subcommand (e.g. `foundry --output json model list` and
        // `foundry model list --output json` both work). Without this,
        // System.CommandLine treats it as root-only and rejects post-subcommand
        // placement with "Unrecognized command or argument '--output'".
        Recursive = true,
    };

    /// <summary>
    /// Global diagnostics switch. Generation commands use it for truthful
    /// client-observed timing; list commands use it for their additional
    /// metadata columns.
    /// </summary>
    internal static readonly Option<bool> VerboseOption = new("--verbose", "-v")
    {
        Description = "Show additional diagnostics or command-specific details.",
        Recursive = true,
    };

    public static Task<int> Main(string[] args)
    {
        // Force UTF-8 on stdout/stderr. Default Windows console encoding is the
        // OEM code page (CP437/CP850/CP1252 depending on locale), which has no
        // mapping for the glyphs we ship in tables (●, box-drawing, em-dash) —
        // .NET would silently replace them with '?'. UTF-8 has been a Windows
        // console first-class encoding since the Windows Terminal era and is a
        // no-op on macOS/Linux where it's already the default.
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch (System.IO.IOException)
        {
            // Some hosts (sandboxed/redirected consoles) reject the change —
            // we'd rather lose the glyphs than fail to start.
        }

        return InvokeAsync(args, ConsoleErrorProxy.Instance);
    }

    /// <summary>
    /// Delegating <see cref="TextWriter"/> that forwards every call to whatever
    /// <see cref="Console.Error"/> currently is.
    /// <para>
    /// Required because <see cref="Foundry.Core.Platform.Noise.WindowsNoiseSuppressor"/>
    /// may swap <c>Console.Error</c> with a fresh writer mid-invocation. CRT
    /// <c>_dup2(NUL, 2)</c> closes the kernel handle that <c>Console.Error</c>'s
    /// underlying <c>WindowsConsoleStream</c> caches, so the suppressor reinstalls
    /// a fresh writer wrapping the restored <c>STD_ERROR_HANDLE</c> on dispose.
    /// Capturing <c>Console.Error</c> by value at process start (the natural-feeling
    /// pattern) would freeze the broken writer in place — error rendering after
    /// the SDK's noisy EP-download path would crash with
    /// <c>System.IO.IOException("The handle is invalid")</c>. This proxy defers
    /// every call to the current <c>Console.Error</c>, so a refresh is picked up
    /// transparently by the centralized error renderer.
    /// </para>
    /// </summary>
    private sealed class ConsoleErrorProxy : TextWriter
    {
        public static readonly ConsoleErrorProxy Instance = new();

        public override System.Text.Encoding Encoding => Console.Error.Encoding;
        public override IFormatProvider FormatProvider => Console.Error.FormatProvider;
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string NewLine
        {
            get => Console.Error.NewLine;
            set => Console.Error.NewLine = value;
        }

        public override void Write(char value) => Console.Error.Write(value);
        public override void Write(string? value) => Console.Error.Write(value);
        public override void Write(char[]? buffer) => Console.Error.Write(buffer);
        public override void Write(char[] buffer, int index, int count) =>
            Console.Error.Write(buffer, index, count);
        public override void Write(ReadOnlySpan<char> buffer) => Console.Error.Write(buffer);
        public override void WriteLine() => Console.Error.WriteLine();
        public override void WriteLine(string? value) => Console.Error.WriteLine(value);
        public override void WriteLine(ReadOnlySpan<char> buffer) => Console.Error.WriteLine(buffer);
        public override void Flush() => Console.Error.Flush();
    }

    /// <summary>
    /// Test-friendly entry point. Same wiring as <see cref="Main"/>, but takes an
    /// explicit stderr writer so unit tests can capture output without the
    /// process-global <see cref="Console.Error"/> redirect dance. Optionally
    /// accepts a pre-built <paramref name="rootCommand"/> so middleware tests
    /// can register synthetic throwing commands without touching production wiring.
    /// </summary>
    internal static async Task<int> InvokeAsync(
        string[] args,
        TextWriter errorWriter,
        RootCommand? rootCommand = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(errorWriter);

        rootCommand ??= BuildRootCommand();
        var configuration = new CommandLineConfiguration(rootCommand)
        {
            // We own exception handling — the centralized handler below classifies
            // and renders. Without this flag, System.CommandLine would print its
            // own (often raw) stack trace before we get a chance.
            EnableDefaultExceptionHandler = false,
            // Positional arguments can contain user text, not response files or option bundles.
            ResponseFileTokenReplacer = null,
            EnablePosixBundling = false,
            // Enables System.CommandLine's SIGINT/SIGTERM handler, which links
            // process termination to the token supplied to async command actions.
            ProcessTerminationTimeout = TimeSpan.FromSeconds(5),
        };
        var parseResult = rootCommand.Parse(args, configuration);
        if (UsesInteractiveConsoleCancellation(parseResult))
        {
            // Interactive sessions own Ctrl+C; a second owner would terminate
            // a recovered session after the invocation's five-second timeout.
            configuration.ProcessTerminationTimeout = null;
        }

        // Pick the renderer once per invocation, before any error path can run,
        // so `--output json` errors come out as the structured envelope
        // instead of the legacy two-line text format.
        // Note: GetValue throws InvalidOperationException when --output's
        // bound value failed to convert (e.g. `--output yaml`). In that case
        // we fall back to text so the parser-error path below can render the
        // *real* error using a working renderer. We narrowly catch only
        // InvalidOperationException so unexpected exceptions still propagate
        // to the centralized handler instead of being silently swallowed.
        OutputMode outputMode;
        try
        {
            outputMode = parseResult.GetValue(OutputOption);
        }
        catch (InvalidOperationException)
        {
            outputMode = OutputMode.Text;
        }
        var errorRenderer = CreateErrorRenderer(outputMode, errorWriter);

        // ---------------------------------------------------------------------
        // Centralized error-handler middleware.
        //
        // All paths funnel through ErrorClassifier + IOutputRenderer so that:
        //   - users never see a raw stack trace,
        //   - exit codes stay consistent across commands,
        //   - the unknown-command "did you mean?" path shares one renderer,
        //   - --output json produces the structured error envelope.
        // ---------------------------------------------------------------------
        try
        {
            // Unknown top-level command → throw, then render via the same path.
            // Checked BEFORE parser-error escalation so that a typed-typo positional
            // (which the parser also reports as "Required command was not provided")
            // gets our friendlier "Did you mean?" output instead of the parser's
            // generic message.
            if (TryDetectUnknownTopLevelCommand(parseResult, out var attempted, out var suggestion))
            {
                throw new UnknownCommandException(attempted, suggestion);
            }

            // Parser-level errors that the parser itself decided to escalate (i.e.
            // it routed the invocation to a ParseErrorAction). We deliberately
            // DON'T blanket-check `parseResult.Errors.Count > 0` because the parser
            // also surfaces advisory errors (e.g. "Required command was not provided")
            // even when a directive like --version or --help is the real intent —
            // those have non-ParseErrorAction matched actions and should still run.
            if (parseResult.Action is ParseErrorAction)
            {
                throw new InvalidArgumentsException(parseResult.Errors);
            }

            return await parseResult.InvokeAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            var classified = ErrorClassifier.Classify(ex);
            errorRenderer.RenderError(classified);
            return classified.ExitCode;
        }
    }

    private static bool UsesInteractiveConsoleCancellation(ParseResult parseResult) =>
        parseResult.CommandResult.Parent is CommandResult { Command: RootCommand } &&
        parseResult.CommandResult.Command.Name switch
        {
            "chat" or "run" => true,
            "transcribe" => Commands.Transcribe.TranscribeCommandTree.IsInteractiveInvocation(parseResult),
            _ => false,
        };

    /// <summary>
    /// Builds the renderer used by the error-handler middleware. Lives outside
    /// <see cref="ConfigureServices"/> because errors must render even when DI
    /// composition itself fails (e.g. <see cref="PlatformNotSupportedException"/>
    /// from <see cref="PlatformServiceFactory"/>).
    /// </summary>
    internal static IOutputRenderer CreateErrorRenderer(OutputMode mode, TextWriter writer) =>
        mode == OutputMode.Json
            ? new JsonRenderer(writer)
            // For the text path we deliberately don't reuse the production
            // AnsiConsoleFactory here because errors target an arbitrary writer
            // (Console.Error in production, a StringWriter in tests). The
            // factory honours FOUNDRYLOCAL_NO_COLOR / FORCE_COLOR for that
            // writer, so behaviour is identical to stdout rendering.
            : new TextRenderer(AnsiConsoleFactory.Create(writer), writer);

    /// <summary>
    /// Builds the DI container at composition time. All registrations are explicit
    /// (no assembly scanning) so the graph is fully visible to the AOT trimmer.
    /// </summary>
    internal static ServiceProvider ConfigureServices() => ConfigureServices(OutputMode.Text);

    /// <summary>
    /// Test-friendly overload. The chosen <see cref="IOutputRenderer"/> singleton
    /// reflects the global <c>--output</c> selection — picked once at composition
    /// so handlers see exactly one implementation.
    /// </summary>
    internal static ServiceProvider ConfigureServices(OutputMode outputMode)
    {
        var serviceCollection = new ServiceCollection();

        // Platform-conditional singleton — chosen at composition, not at resolution,
        // so the container only ever sees one concrete type per process.
        var platformService = PlatformServiceFactory.Create();
        serviceCollection.AddSingleton<IPlatformService>(platformService);

        // Noise suppressor. Same composition-time selection as
        // IPlatformService: registered as a singleton but never *invoked* here, so
        // --help / --version / config paths don't pay for any native interop.
        var noiseSuppressor = NoiseSuppressorFactory.Create();
        serviceCollection.AddSingleton<INoiseSuppressor>(noiseSuppressor);

        // Microphone capture. Composition-time selection (winmm-backed on Windows,
        // AudioToolbox AudioQueue-backed on macOS, unsupported on Linux). The
        // constructor is side-effect-free: native interop is deferred to the
        // first StartAsync call so paths that never record (--help, config,
        // model commands) pay no cost.
        var microphoneCapture = Foundry.Core.Platform.Audio.MicrophoneCaptureFactory.Create();
        serviceCollection.AddSingleton<Foundry.Core.Platform.Audio.IMicrophoneCapture>(microphoneCapture);

        // Output mode selection. One concrete renderer per process,
        // chosen by --output. JsonRenderer for `--output json`, TextRenderer
        // (Spectre-backed, env-var aware) for everything else.
        if (outputMode == OutputMode.Json)
        {
            serviceCollection.AddSingleton<IOutputRenderer>(_ => new JsonRenderer());
        }
        else
        {
            serviceCollection.AddSingleton<IOutputRenderer>(_ => new TextRenderer());
        }

        // Interactive prompts. Production uses Spectre;
        // command tests substitute TestPromptService at the composition root.
        serviceCollection.AddSingleton<IPromptService, SpectrePromptService>();

        // SDK-backed services are reached through the per-user daemon. The
        // daemon client is lazy: resolving services does not start the daemon;
        // commands start it on the first SDK-backed operation.
        serviceCollection.AddSingleton<IEpDownloadProgressReporter, NullEpDownloadProgressReporter>();
        serviceCollection.AddSingleton<IModelDownloadProgressReporter, NullModelDownloadProgressReporter>();
        serviceCollection.AddFoundryDaemonClient();

        // Override the default null EP-download reporter with a Spectre-backed
        // one for text mode so first-run EP downloads render a progress widget.
        // JSON mode keeps the null reporter — intermediate progress would
        // corrupt the response envelope.
        if (outputMode != OutputMode.Json)
        {
            serviceCollection.AddSingleton<IEpDownloadProgressReporter, Foundry.Cli.Sdk.SpectreEpDownloadProgressReporter>();
            serviceCollection.AddSingleton<IModelDownloadProgressReporter, SpectreModelDownloadProgressReporter>();
            serviceCollection.AddSingleton<IDaemonStartupProgressReporter, DaemonStartupProgressReporterAdapter>();
        }

        serviceCollection.AddSingleton<IEnvironmentReader>(ProcessEnvironmentReader.Instance);
        serviceCollection.AddSingleton<IConfigPathProvider, DefaultConfigPathProvider>();
        serviceCollection.AddSingleton<IConfigService>(sp => new ConfigService(
            sp.GetRequiredService<IConfigPathProvider>(), message => ConsoleErrorProxy.Instance.WriteLine($"Warning: {message}")));
        serviceCollection.AddSingleton<IConfigResolver, ConfigResolver>();
        serviceCollection.AddSingleton<IVersionService>(_ => new VersionService(typeof(Program).Assembly));
        serviceCollection.AddSingleton<LocalIndexService>();
        serviceCollection.AddSingleton<TimeProvider>(TimeProvider.System);
        serviceCollection.AddSingleton(_ => new GenerationMetricsWriter(ConsoleErrorProxy.Instance));

        return serviceCollection.BuildServiceProvider();
    }

    /// <summary>
    /// Builds the root command tree and wires each command to its handler.
    /// </summary>
    internal static RootCommand BuildRootCommand() => BuildRootCommand(ConfigureServices);

    /// <summary>
    /// Test-friendly overload accepting an explicit DI factory so subcommand
    /// handlers can be exercised against substituted services. The factory is
    /// invoked per subcommand invocation — each leaf action owns its container's
    /// lifetime via <c>await using</c>.
    /// </summary>
    internal static RootCommand BuildRootCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var rootCommand = new RootCommand(
            "Run generative AI models locally, privately, and offline.\n\n" +
            "Command groups:\n" +
            "  Model:  model, cache\n" +
            "  Run:    run, chat, complete, transcribe, embed, rank, decide\n" +
            "  Search: index\n" +
            "  Server: server\n" +
            "  Setup:  config\n" +
            "  Help:   status, report");

        // Bare `foundry` (no subcommand, no flags) renders the same help screen
        // as `foundry --help` and exits 0. Without this default action,
        // System.CommandLine routes through ParseErrorAction with a generic
        // "Required command was not provided" message — a poor first-run UX
        // for users typing the binary name to discover what it does.
        rootCommand.SetAction(parseResult => new HelpAction().Invoke(parseResult));

        rootCommand.Add(OutputOption);
        rootCommand.Add(VerboseOption);

        // `foundry model ...` subtree.
        rootCommand.Add(ModelCommandTree.Build(serviceFactory));

        // Interactive chat + one-shot completion subtree.
        rootCommand.Add(ChatCommandTree.Build(serviceFactory));
        rootCommand.Add(CompleteCommandTree.Build(serviceFactory));
        rootCommand.Add(EmbedCommandTree.Build(serviceFactory));
        rootCommand.Add(PredictiveCommandTree.BuildRank(serviceFactory));
        rootCommand.Add(PredictiveCommandTree.BuildDecide(serviceFactory));
        rootCommand.Add(IndexCommandTree.Build(serviceFactory));

        // Smart router — `foundry run <model>` dispatches to chat or
        // transcribe based on the resolved model type.
        rootCommand.Add(RunCommandTree.Build(serviceFactory));

        // `foundry server ...` subtree.
        rootCommand.Add(ServerCommandTree.Build(serviceFactory));

        // `foundry cache ...` and `foundry config ...` subtrees.
        rootCommand.Add(CacheCommandTree.Build(serviceFactory));
        rootCommand.Add(ConfigCommandTree.Build(serviceFactory));

        // Top-level diagnostics and support report commands.
        rootCommand.Add(StatusCommandTree.Build(serviceFactory));
        rootCommand.Add(ReportCommandTree.Build(serviceFactory));

        // `foundry transcribe` — interactive speech-to-text.
        rootCommand.Add(Foundry.Cli.Commands.Transcribe.TranscribeCommandTree.Build(serviceFactory));

        return rootCommand;
    }

    /// <summary>
    /// Detects an unknown top-level positional command in <paramref name="parseResult"/>.
    /// Returns <c>true</c> with the offending token (and optional fuzzy suggestion)
    /// when the centralized error handler should throw an <see cref="UnknownCommandException"/>.
    /// </summary>
    /// <remarks>
    /// We deliberately return <c>false</c> when:
    /// <list type="bullet">
    ///   <item>The user landed on a real subcommand (e.g. <c>foundry model bogus</c>) —
    ///     subcommand-scoped fuzzy matching can be added later.</item>
    ///   <item>An option-shaped token is unmatched (e.g. <c>foundry --bogus mdoel</c>) —
    ///     the parser's "Unrecognized option" message (surfaced through
    ///     <see cref="InvalidArgumentsException"/>) is the more useful error.</item>
    ///   <item>No positional is unmatched at all (e.g. bare <c>foundry</c>,
    ///     <c>--help</c>, <c>--version</c>, <c>--output yaml</c>).</item>
    /// </list>
    /// </remarks>
    internal static bool TryDetectUnknownTopLevelCommand(
        ParseResult parseResult,
        out string attempted,
        out string? suggestion)
    {
        ArgumentNullException.ThrowIfNull(parseResult);

        attempted = string.Empty;
        suggestion = null;

        if (parseResult.CommandResult.Command is not RootCommand rootCommand)
        {
            return false;
        }

        string? positional = null;
        foreach (var token in parseResult.UnmatchedTokens)
        {
            // An unknown option in the mix means the parser already has a clearer
            // story to tell — let it (it'll be surfaced via parseResult.Errors).
            if (token.Length > 0 && token[0] == '-')
            {
                return false;
            }

            positional ??= token;
        }

        if (positional is null)
        {
            return false;
        }

        attempted = positional;
        suggestion = CommandSuggestion.FindClosest(positional, GetTopLevelCommandNames(rootCommand));
        return true;
    }

    /// <summary>
    /// Enumerates the names (and aliases) of registered top-level subcommands.
    /// </summary>
    internal static IReadOnlyList<string> GetTopLevelCommandNames(RootCommand rootCommand)
    {
        ArgumentNullException.ThrowIfNull(rootCommand);

        var names = new List<string>();
        foreach (var sub in rootCommand.Subcommands)
        {
            names.Add(sub.Name);
            foreach (var alias in sub.Aliases)
            {
                names.Add(alias);
            }
        }

        return names;
    }
}

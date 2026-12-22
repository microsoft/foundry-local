// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Lifecycle.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.Daemon.Lifecycle;

/// <summary>
/// Orchestrates the daemon startup sequence.
/// <para>Order is fixed and the IPC bind is the singleton guard :</para>
/// <list type="number">
///   <item>Bind IPC (Bootstrap). Bind contention → exit <see cref="DaemonExitCodes.AlreadyRunning"/>.</item>
/// <item>Start heartbeat publisher (~5s cadence).</item>
///   <item>Activate noise suppression.</item>
///   <item>SDK <c>CreateAsync</c> (transition Bootstrap → Initializing).</item>
///   <item>SDK <c>DownloadAndRegisterEpsAsync</c> with progress.</item>
///   <item>SDK <c>StartWebServiceAsync</c>.</item>
///   <item>Write <c>daemon.json</c>; transition → Ready; stop heartbeat.</item>
/// </list>
/// <para>
/// Failure path: the <see cref="StartupFailure"/> diagnostic is captured on
/// the state machine for replay (<c>daemon.startup.subscribe</c>
/// op reads it from there). Cleanup undoes everything performed up to the
/// failure point and returns <see cref="DaemonExitCodes.StartupFailed"/>.
/// </para>
/// </summary>
internal sealed class DaemonStartup
{
    private readonly DaemonStateMachine _state;
    private readonly IIpcServerHost _ipc;
    private readonly IHeartbeatPublisher _heartbeat;
    private readonly INoiseSuppressorHost _noise;
    private readonly ISdkBootstrap _sdk;
    private readonly IDaemonDiscoveryWriter _discovery;
    private readonly ILogger<DaemonStartup> _logger;
    private readonly DaemonStartupOptions _options;

    public DaemonStartup(
        DaemonStateMachine state,
        IIpcServerHost ipc,
        IHeartbeatPublisher heartbeat,
        INoiseSuppressorHost noise,
        ISdkBootstrap sdk,
        IDaemonDiscoveryWriter discovery,
        ILogger<DaemonStartup>? logger = null,
        DaemonStartupOptions? options = null)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _ipc = ipc ?? throw new ArgumentNullException(nameof(ipc));
        _heartbeat = heartbeat ?? throw new ArgumentNullException(nameof(heartbeat));
        _noise = noise ?? throw new ArgumentNullException(nameof(noise));
        _sdk = sdk ?? throw new ArgumentNullException(nameof(sdk));
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        _logger = logger ?? NullLogger<DaemonStartup>.Instance;
        _options = options ?? new DaemonStartupOptions();
    }

    /// <summary>
    /// Runs the startup sequence. Returns <see cref="DaemonExitCodes.Success"/>
    /// when the state machine reaches <see cref="DaemonState.Ready"/>; otherwise
    /// returns the appropriate non-zero exit code and the state machine ends in
    /// <see cref="DaemonState.Failed"/>.
    /// </summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (_state.Current != DaemonState.Bootstrap)
        {
            throw new InvalidOperationException(
                $"DaemonStartup.RunAsync expects the state machine in Bootstrap; was {_state.Current}.");
        }

        // ---- Step 1: bind IPC (Bootstrap). Special-case bind contention. ----
        try
        {
            _logger.LogInformation("Binding IPC server");
            await _ipc.BindAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DaemonBindContentionException ex)
        {
            _logger.LogWarning(ex,
                "IPC bind contention — another daemon already owns the per-user address; exiting with AlreadyRunning ({ExitCode})",
                DaemonExitCodes.AlreadyRunning);
            return DaemonExitCodes.AlreadyRunning;
        }
        catch (Exception ex)
        {
            FailAt("ipc.bind", ex, noiseToken: null, heartbeatStarted: false, ipcBound: false);
            return DaemonExitCodes.StartupFailed;
        }

        bool heartbeatStarted = false;
        IDisposable? noiseToken = null;
        bool discoveryWritten = false;
        string currentStep = "init";

        try
        {
            // ---- Step 2: heartbeat publisher ----
            currentStep = "heartbeat.start";
            _logger.LogInformation("Starting heartbeat publisher (cadence={Cadence})", _options.HeartbeatCadence);
            _heartbeat.Start(_options.HeartbeatCadence);
            heartbeatStarted = true;

            // ---- Step 3: noise suppression ----
            currentStep = "noise.activate";
            _logger.LogInformation("Activating noise suppressor");
            noiseToken = _noise.Activate();

            // ---- Step 4: SDK CreateAsync (Bootstrap → Initializing) ----
            _state.Transition(DaemonState.Initializing);
            currentStep = "sdk.create";
            _logger.LogInformation("Calling FoundryLocalManager.CreateAsync");
            await _sdk.CreateAsync(cancellationToken).ConfigureAwait(false);

            // ---- Step 5: EP discovery ----
            currentStep = "sdk.eps";
#if FOUNDRY_CHECKOUT_SDK
            // The test archive already contains the required runtime; don't fetch optional providers.
            if (Environment.GetEnvironmentVariable("FOUNDRY_CLI_SMOKE") != "1")
#endif
            {
                _logger.LogInformation("Downloading and registering EPs");
                await _sdk.DownloadAndRegisterEpsAsync(_options.StartupEvents, cancellationToken).ConfigureAwait(false);
            }

            // ---- Step 6: web service ----
            currentStep = "sdk.web-service";
            _logger.LogInformation("Starting SDK web service");
            await _sdk.StartWebServiceAsync(cancellationToken).ConfigureAwait(false);

            // ---- Step 7: discovery write + Ready ----
            currentStep = "discovery.write";
            var sdkPackageVersion = _sdk.SdkPackageVersion;
            var runtimePackageVersion = _sdk.RuntimePackageVersion;
            var ortPackageVersion = _sdk.OrtPackageVersion;
            var ortGenAiPackageVersion = _sdk.OrtGenAiPackageVersion;
            var nativeRuntimeVersion = _sdk.NativeRuntimeVersion;
            var nativeOrtVersion = _sdk.NativeOrtVersion;
            var info = new DaemonDiscoveryInfo(
                Pid: Environment.ProcessId,
                WebUrls: _sdk.GetWebUrls(),
                ProtocolVersion: _options.ProtocolVersion,
                DaemonVersion: _options.DaemonVersion,
                PackageVersion: _options.PackageVersion,
                SdkVersion: sdkPackageVersion,
                StartedAt: _options.Now(),
                LogFile: _options.LogFile,
                SdkPackageVersion: sdkPackageVersion,
                RuntimePackageVersion: runtimePackageVersion,
                OrtPackageVersion: ortPackageVersion,
                OrtGenAiPackageVersion: ortGenAiPackageVersion,
                NativeRuntimeVersion: nativeRuntimeVersion,
                NativeOrtVersion: nativeOrtVersion,

                // Legacy aliases stay package-valued so they never leak into the
                // canonical native fields the CLI reads back.
                FoundryLocalCoreVersion: runtimePackageVersion,
                OrtVersion: ortPackageVersion,
                OrtGenAiVersion: ortGenAiPackageVersion,
                FoundryLocalRuntimeVersion: runtimePackageVersion);

            _logger.LogInformation("Writing daemon discovery file ({WebUrls} URLs)", info.WebUrls.Length);
            await _discovery.WriteAsync(info, cancellationToken).ConfigureAwait(false);
            discoveryWritten = true;

            currentStep = "ready";
            _state.Transition(DaemonState.Ready);

            // Heartbeat publisher's job ends once Ready is announced — late
            // subscribers get the cached startup result, not the heartbeat tick.
            await _heartbeat.StopAsync().ConfigureAwait(false);

            _logger.LogInformation("Daemon Ready");
            return DaemonExitCodes.Success;
        }
        catch (Exception ex)
        {
            FailAt(
                currentStep,
                ex,
                noiseToken: noiseToken,
                heartbeatStarted: heartbeatStarted,
                ipcBound: true,
                discoveryWritten: discoveryWritten);
            return DaemonExitCodes.StartupFailed;
        }
    }

    private void FailAt(
        string step,
        Exception ex,
        IDisposable? noiseToken,
        bool heartbeatStarted,
        bool ipcBound,
        bool discoveryWritten = false)
    {
        var diagnostic = new StartupFailure(step, ex.Message, ex.GetType().FullName ?? ex.GetType().Name, ex.StackTrace);
        _logger.LogError(ex, "Daemon startup failed at step {Step}", step);

        // Move to Failed before cleanup so observers see the terminal state
        // even if cleanup itself throws. TransitionToFailed is legal from
        // Bootstrap and Initializing (the only non-terminal states we can
        // reach in this method).
        if (_state.Current is DaemonState.Bootstrap or DaemonState.Initializing)
        {
            try { _state.TransitionToFailed(diagnostic); } catch { /* state may have raced to Stopping */ }
        }

        // Use a fresh CT for cleanup so we don't skip teardown when the caller
        // is shutting us down.
        var cleanupCt = new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token;

        if (heartbeatStarted)
        {
            try { _heartbeat.StopAsync().GetAwaiter().GetResult(); }
            catch (Exception cleanupEx) { _logger.LogWarning(cleanupEx, "Heartbeat stop failed during failure cleanup"); }
        }

        if (noiseToken is not null)
        {
            try { noiseToken.Dispose(); }
            catch (Exception cleanupEx) { _logger.LogWarning(cleanupEx, "Noise suppressor dispose failed during failure cleanup"); }
        }

        if (discoveryWritten)
        {
            try { _discovery.DeleteAsync(cleanupCt).GetAwaiter().GetResult(); }
            catch (Exception cleanupEx) { _logger.LogWarning(cleanupEx, "Discovery delete failed during failure cleanup"); }
        }

        if (ipcBound)
        {
            try { _ipc.StopAsync(TimeSpan.FromSeconds(2), cleanupCt).GetAwaiter().GetResult(); }
            catch (Exception cleanupEx) { _logger.LogWarning(cleanupEx, "IPC stop failed during failure cleanup"); }
        }
    }
}

/// <summary>
/// Configuration for <see cref="DaemonStartup"/>. Sensible defaults; tests
/// override what they need.
/// </summary>
internal sealed class DaemonStartupOptions
{
    /// <summary>Heartbeat cadence.</summary>
    public TimeSpan HeartbeatCadence { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>IPC protocol version persisted in <c>daemon.json</c>.</summary>
    public int ProtocolVersion { get; init; } = Foundry.Core.Daemon.Ipc.ProtocolVersion.Current;

    /// <summary>Semantic version of the daemon binary; defaults to "0.0.0-dev".</summary>
    public string DaemonVersion { get; init; } = "0.0.0-dev";

    /// <summary>Marketing/package version (CLI bundle); defaults to "0.0.0-dev".</summary>
    public string PackageVersion { get; init; } = "0.0.0-dev";

    /// <summary>Path to the active log file, recorded in <c>daemon.json</c> for the CLI's logs command.</summary>
    public string LogFile { get; init; } = "";

    /// <summary>Clock seam for the discovery file's <c>StartedAt</c> field.</summary>
    public Func<DateTimeOffset> Now { get; init; } = static () => DateTimeOffset.UtcNow;

    /// <summary>Startup event sink used for EP-progress relay.</summary>
    public IProgress<Foundry.Core.Daemon.Ipc.Contracts.DaemonStartupEvent> StartupEvents { get; init; } = new NullProgress();

    private sealed class NullProgress : IProgress<Foundry.Core.Daemon.Ipc.Contracts.DaemonStartupEvent>
    {
        public void Report(Foundry.Core.Daemon.Ipc.Contracts.DaemonStartupEvent value) { /* discard */ }
    }
}

// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Daemon.Lifecycle.Contracts;
using Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Ipc;

/// <summary>
/// Production <see cref="IIpcServer"/> implementation.
/// </summary>
/// <remarks>
/// <para>
/// Binds the per-user IPC address (<see cref="DaemonAddress.ForCurrentUser"/>):
/// a NamedPipeServerStream on Windows or a Unix domain socket on Unix.
/// Per-connection work is delegated to <see cref="IpcConnectionHandler"/>.
/// </para>
/// <para>
/// An endpoint lifetime lock is the daemon-singleton guard — a second
/// daemon process attempting to bind the same address fails fast at
/// <see cref="StartAsync"/>, and that's how callers know "another daemon
/// is already running." On Windows this applies across logon sessions,
/// matching the per-user pipe.
/// </para>
/// </remarks>
public sealed class IpcServer : IIpcServer
{
    private readonly IpcDispatcher _dispatcher;
    private readonly string _serverAppVersion;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ILogger<IpcServer>? _logger;
    private readonly SemaphoreSlim _connectionSlots;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly List<Task> _activeConnections = new();
    private readonly object _connectionsLock = new();

    private Task? _acceptLoop;
    private Socket? _unixListener;
    private FileStream? _unixSingleton;
    private Mutex? _windowsSingletonMutex;
    private bool _started;
    private bool _disposed;

    internal TimeSpan HandshakeTimeout { get; init; } = IpcConnectionHandler.DefaultHandshakeTimeout;

    public IpcServer(
        DaemonAddress address,
        IpcDispatcher dispatcher,
        string serverAppVersion,
        int maxConcurrency = 16,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrEmpty(serverAppVersion);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);

        Address = address;
        _dispatcher = dispatcher;
        _serverAppVersion = serverAppVersion;
        MaxConcurrency = maxConcurrency;
        _connectionSlots = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        _loggerFactory = loggerFactory;
        _logger = loggerFactory?.CreateLogger<IpcServer>();
    }

    /// <inheritdoc />
    public DaemonAddress Address { get; }

    /// <inheritdoc />
    public int MaxConcurrency { get; }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
        {
            throw new InvalidOperationException("IpcServer has already been started.");
        }
        _started = true;

        // Bind synchronously (in StartAsync rather than the accept loop) so
        // the "address busy" failure surfaces deterministically as a
        // StartAsync exception, not as a silent background failure.
        if (OperatingSystem.IsWindows())
        {
            AcquireWindowsSingleton();

            // Require a new pipe at startup: an older daemon may already have bound
            // it without the cross-session mutex. Later instances omit this check
            // so the daemon can accept new connections while commands are active.
            NamedPipeServerStream firstInstance;
            try
            {
                firstInstance = CreateWindowsPipeInstance(firstInstance: true);
            }
            catch (IOException ex)
            {
                ReleaseWindowsSingleton();
                throw new DaemonBindContentionException(
                    $"Another daemon already owns named pipe '{Address.Value}'.", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                ReleaseWindowsSingleton();
                throw new DaemonBindContentionException(
                    $"Could not bind named pipe '{Address.Value}' (already in use or access denied).", ex);
            }
            catch
            {
                ReleaseWindowsSingleton();
                throw;
            }
            // Always run the loop so it closes the first instance even on immediate shutdown.
            var shutdownToken = _shutdownCts.Token;
            _acceptLoop = Task.Run(() => RunWindowsAcceptLoopAsync(firstInstance, shutdownToken), CancellationToken.None);
        }
        else
        {
            AcquireUnixSingleton();
            try
            {
                _unixListener = BindUnixSocket(Address.Value);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _unixSingleton?.Dispose();
                throw new DaemonBindContentionException(
                    $"Another daemon already owns Unix socket '{Address.Value}'.", ex);
            }
            catch
            {
                _unixSingleton?.Dispose();
                throw;
            }
            _acceptLoop = Task.Run(() => RunUnixAcceptLoopAsync(_unixListener, _shutdownCts.Token), _shutdownCts.Token);
        }

        _logger?.LogInformation("IPC server listening at {Address}.", Address.Value);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!_started || _disposed)
        {
            return;
        }

        _logger?.LogInformation("IPC server stopping (drain timeout {Timeout}).", timeout);

        // Stop accepting new connections.
        try
        {
            await _shutdownCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // already cancelled / disposed
        }

        try
        {
            _unixListener?.Close();
        }
        catch
        {
            // best-effort
        }

        // Wait for the accept loop to exit.
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger?.LogWarning("IPC accept loop did not exit within {Timeout}.", timeout);
            }
            catch (OperationCanceledException)
            {
                // expected on accept-loop cancellation
            }
        }

        // Drain in-flight connections.
        Task[] inflight;
        lock (_connectionsLock)
        {
            inflight = _activeConnections.ToArray();
        }

        if (inflight.Length > 0)
        {
            try
            {
                await Task.WhenAll(inflight).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger?.LogWarning(
                    "{Count} IPC connection(s) still active after {Timeout}; forcing teardown.",
                    inflight.Length, timeout);
            }
            catch (OperationCanceledException)
            {
                // expected
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Error while draining IPC connections.");
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

        await StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        _disposed = true;
        ReleaseWindowsSingleton();

        _shutdownCts.Dispose();
        _connectionSlots.Dispose();

        try
        {
            _unixListener?.Dispose();
        }
        catch
        {
            // best-effort
        }
        finally
        {
            _unixSingleton?.Dispose();
        }
    }

    // ---- Windows: NamedPipeServerStream accept loop --------------------

    [SupportedOSPlatform("windows")]
    private NamedPipeServerStream CreateWindowsPipeInstance(bool firstInstance = false)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("Unable to determine the daemon's Windows user SID.");
        // CurrentUserOnly uses the token owner, which can be a group on elevated Windows.
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            pipeName: Address.Value,
            direction: PipeDirection.InOut,
            maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
            transmissionMode: PipeTransmissionMode.Byte,
            options: PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity: security);
    }

    private void AcquireWindowsSingleton()
    {
        var mutexName = BuildWindowsSingletonMutexName(Address.Value);
        // The pipe name is already user-specific; use the same user SID for access
        // and a session-independent namespace. The handle, not thread ownership, is the lock.
        var scope = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false };
        Mutex mutex;
        bool createdNew;
        try
        {
            mutex = new Mutex(initiallyOwned: false, mutexName, scope, out createdNew);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            throw new DaemonBindContentionException(
                $"Could not acquire the lifetime lock for named pipe '{Address.Value}'.", ex);
        }

        if (!createdNew)
        {
            mutex.Dispose();
            throw new DaemonBindContentionException(
                $"Another daemon already owns named pipe '{Address.Value}'.");
        }

        _windowsSingletonMutex = mutex;
    }

    private void ReleaseWindowsSingleton()
    {
        var mutex = _windowsSingletonMutex;
        if (mutex is null)
        {
            return;
        }

        _windowsSingletonMutex = null;
        mutex.Dispose();
    }

    internal static string BuildWindowsSingletonMutexName(string pipeName)
    {
        // Pipe names are case-insensitive; names in the mutex namespace are not.
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(pipeName.ToUpperInvariant()));
        var hash = Convert.ToHexString(bytes);
        return $"FoundryLocalCliDaemon-{hash}";
    }

    private async Task RunWindowsAcceptLoopAsync(NamedPipeServerStream firstInstance, CancellationToken cancellationToken)
    {
        System.Diagnostics.Debug.Assert(OperatingSystem.IsWindows());

        // First iteration uses the pre-bound instance from StartAsync so the
        // singleton guard already fired synchronously up there.
        var pipe = firstInstance;
        while (true)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                var stream = pipe;
                pipe = null!; // ownership transferred to handler
                await DispatchConnectionAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                pipe?.Dispose();
                return;
            }
            catch (IOException ex)
            {
                _logger?.LogWarning(ex, "Pipe accept failed; retrying.");
                pipe?.Dispose();
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Unrecoverable pipe accept error; aborting accept loop.");
                pipe?.Dispose();
                return;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                pipe = CreateWindowsPipeInstance();
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to create next pipe instance; aborting accept loop.");
                return;
            }
        }
    }

    // ---- Unix: domain socket accept loop -------------------------------

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private void AcquireUnixSingleton()
    {
        var path = Address.Value + ".lock";
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            // Keep the lock file on disk: deleting it would let another process lock a different inode.
            _unixSingleton = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        }
        catch (IOException ex)
        {
            throw new DaemonBindContentionException($"Could not acquire the lifetime lock for '{Address.Value}'.", ex);
        }
    }

    private static Socket BindUnixSocket(string socketPath)
    {
        var endpoint = new UnixDomainSocketEndPoint(socketPath);
        if (File.Exists(socketPath))
        {
            // A daemon started by an older CLI may still own the socket without the lock.
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            probe.Blocking = false;
            try
            {
                probe.Connect(endpoint);
                throw new SocketException((int)SocketError.AddressAlreadyInUse);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                File.Delete(socketPath);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.WouldBlock or SocketError.InProgress)
            {
                throw new SocketException((int)SocketError.AddressAlreadyInUse);
            }
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(endpoint);
            listener.Listen(backlog: 64);

            TrySetSocketFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    private static void TrySetSocketFileMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            // No filesystem mode bits on Windows; pipe ACL handled separately.
            return;
        }
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch
        {
            // best-effort — running platforms that don't support
            // SetUnixFileMode (e.g. Windows) silently no-op.
        }
    }

    private async Task RunUnixAcceptLoopAsync(Socket listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket? client = null;
            try
            {
                client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                var stream = new NetworkStream(client, ownsSocket: true);
                client = null; // ownership transferred to handler / stream
                await DispatchConnectionAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                client?.Dispose();
                return;
            }
            catch (ObjectDisposedException)
            {
                // listener closed during shutdown
                return;
            }
            catch (SocketException ex)
            {
                _logger?.LogWarning(ex, "Socket accept failed; retrying.");
                client?.Dispose();
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Unrecoverable socket accept error; aborting accept loop.");
                client?.Dispose();
                return;
            }
        }
    }

    private async Task DispatchConnectionAsync(Stream stream, CancellationToken cancellationToken)
    {
        // Acquire a concurrency slot. If we can't get one immediately the
        // accept loop pauses here — that IS the back-pressure mechanism.
        // We release the slot when the per-connection task completes.
        try
        {
            await _connectionSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        var connectionTask = Task.Run(async () =>
        {
            try
            {
                var handlerLogger = _loggerFactory?.CreateLogger<IpcConnectionHandler>();
                var handler = new IpcConnectionHandler(stream, ownsStream: true, _dispatcher, _serverAppVersion, handlerLogger)
                {
                    HandshakeTimeout = HandshakeTimeout,
                };
                await handler.RunAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _connectionSlots.Release();
            }
        }, CancellationToken.None);

        TrackConnection(connectionTask);
    }

    private void TrackConnection(Task connectionTask)
    {
        lock (_connectionsLock)
        {
            _activeConnections.Add(connectionTask);
        }
        // Untrack on completion — keep the active list bounded.
        connectionTask.ContinueWith(t =>
        {
            lock (_connectionsLock)
            {
                _activeConnections.Remove(t);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}

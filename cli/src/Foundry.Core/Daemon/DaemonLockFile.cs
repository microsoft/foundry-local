// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;

namespace Foundry.Core.Daemon;

/// <summary>
/// CLI-side cross-platform exclusive lock used to serialize the
/// "daemon is missing — spawn one" race. Only one CLI process at a
/// time may pass through the spawn flow; everyone else either re-tries the
/// connect (if a sibling spawned successfully) or waits for the lock.
/// </summary>
/// <remarks>
/// <para>
/// <b>The daemon never acquires this lock.</b> the daemon-singleton
/// guard is the IPC server bind itself: a second daemon that tries to bind
/// the same address fails immediately and exits. This file's only job is to
/// stop two simultaneously-launched CLI processes from each spawning their
/// own daemon.
/// </para>
/// <para>
/// Implementation: a <see cref="FileStream"/> opened with
/// <see cref="FileShare.None"/>. On Windows that is the kernel-level
/// exclusive-share semantics; on POSIX .NET maps it to an advisory
/// <c>fcntl</c> lock. Either way, holding the <see cref="FileStream"/> is
/// the lock — disposing it releases it. We additionally write the holder's
/// PID to the file so abandoned-process recovery can detect a dead holder
/// and bypass the wait.
/// </para>
/// </remarks>
public static class DaemonLockFile
{
    /// <summary>
    /// Disposable handle representing an acquired lock. Disposing releases
    /// the underlying file handle (and therefore the lock); the lock file
    /// itself is left on disk so abandoned-process recovery has a PID to
    /// inspect.
    /// </summary>
    public sealed class Handle : IDisposable
    {
        private readonly FileStream _stream;
        private bool _disposed;

        internal Handle(FileStream stream)
        {
            _stream = stream;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _stream.Dispose();
        }
    }

    /// <summary>
    /// Attempts to acquire the spawn lock at the well-known path
    /// (<see cref="DaemonPaths.GetLockFilePath"/>) within
    /// <paramref name="timeout"/>. Returns <c>null</c> on timeout; throws on
    /// unexpected I/O failure.
    /// </summary>
    public static Task<Handle?> TryAcquireAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => TryAcquireAsync(DaemonPaths.GetLockFilePath(), timeout, cancellationToken);

    /// <summary>
    /// Attempts to acquire the lock at <paramref name="path"/>. Test seam.
    /// </summary>
    /// <remarks>
    /// Polls every <see cref="PollIntervalMilliseconds"/> ms — small enough
    /// to keep CLI start-up responsive (typical contention window is the few
    /// hundred ms a daemon spawn takes), large enough to avoid burning CPU.
    /// </remarks>
    public static async Task<Handle?> TryAcquireAsync(string path, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be non-negative.");
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (TryAcquireOnce(path) is { } handle)
            {
                return handle;
            }

            // The lock is held by someone else. If the recorded PID isn't
            // running, treat the file as abandoned and remove it so the next
            // poll cycle can claim a fresh handle.
            if (IsHolderDead(path))
            {
                TryDeleteAbandoned(path);
                continue;
            }

            if (Environment.TickCount64 >= deadline)
            {
                return null;
            }

            try
            {
                await Task.Delay(PollIntervalMilliseconds, cancellationToken).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }
    }

    /// <summary>Polling cadence while waiting for contention to clear (ms).</summary>
    internal const int PollIntervalMilliseconds = 25;

    private static Handle? TryAcquireOnce(string path)
    {
        FileStream? stream = null;
        try
        {
            stream = new FileStream(
                path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 4096,
                options: FileOptions.None);

            // Truncate any prior content and stamp our PID so abandoned-process
            // recovery has something to inspect. We deliberately don't depend
            // on this PID for correctness — the FileShare.None lock is the
            // contract — but it makes recovery cheap and observable.
            stream.SetLength(0);
            var pidBytes = System.Text.Encoding.UTF8.GetBytes(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            stream.Write(pidBytes, 0, pidBytes.Length);
            stream.Flush();

            return new Handle(stream);
        }
        catch (IOException)
        {
            // Sharing violation — someone else holds the lock. Caller will
            // retry after the poll interval.
            stream?.Dispose();
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            stream?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Best-effort check: read the PID from <paramref name="path"/> (if any)
    /// and probe whether that process is still alive. Returns <c>true</c>
    /// only when we can positively prove the holder is dead.
    /// </summary>
    private static bool IsHolderDead(string path)
    {
        try
        {
            // Open with FileShare.ReadWrite so we can peek at the PID even
            // though another process holds the FileShare.None handle.
            // (FileShare.None on the writer DOES NOT prevent a reader opening
            // with appropriate share modes on POSIX, but Windows treats both
            // ends symmetrically — so this read may itself fail. That's fine:
            // it just means we can't prove death and we'll wait out the poll.)
            using var reader = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            Span<byte> buffer = stackalloc byte[32];
            var read = reader.Read(buffer);
            if (read <= 0)
            {
                return false;
            }

            var pidText = System.Text.Encoding.UTF8.GetString(buffer[..read]).Trim();
            if (!int.TryParse(pidText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var pid))
            {
                // Garbage in the file — treat as abandoned.
                return true;
            }

            try
            {
                using var process = Process.GetProcessById(pid);
                // Process exists; we can't prove it's the original holder
                // (PID reuse is possible) but conservatively treat it as live.
                return process.HasExited;
            }
            catch (ArgumentException)
            {
                // No process with that PID — definitively dead.
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteAbandoned(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Another waiter likely beat us to it; the next poll iteration
            // will see the file (re)created or successfully claim it.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

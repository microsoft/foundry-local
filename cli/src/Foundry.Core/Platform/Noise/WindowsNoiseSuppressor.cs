// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Foundry.Core.Platform.Noise;

/// <summary>
/// Windows <see cref="INoiseSuppressor"/>. Implements four of the five
/// noise-suppression layers (layer 4 — SDK-init handle redirect — is performed by
/// the SDK factory, which composes around this scope):
/// <list type="number">
///   <item>Sets <c>ORT_LOG_LEVEL=4</c> and <c>ORTGENAI_LOG_ORT_LIB=1</c> for the scope.</item>
///   <item>CRT redirect — <c>_dup</c>/<c>_dup2</c> via <c>ucrtbase.dll</c> sends fd 1 and
///     fd 2 to <c>NUL</c>; original fds are restored on dispose.</item>
///   <item>Win32 redirect — <c>SetStdHandle</c> points <c>STD_OUTPUT_HANDLE</c> /
///     <c>STD_ERROR_HANDLE</c> at a freshly-opened <c>NUL</c> handle.</item>
///   <item>(Layer 4: SDK init suppression — out of scope here.)</item>
///   <item>Managed filter — wraps <see cref="Console.Out"/> and <see cref="Console.Error"/>
///     with <see cref="NoOpTextWriter.Instance"/> so any .NET-side writes are dropped.</item>
/// </list>
///
/// <para>
/// The returned <see cref="IDisposable"/> restores every layer in reverse order. The
/// suppressor itself is stateless — multiple <see cref="SuppressNativeOutput"/> calls
/// each return their own scope.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsNoiseSuppressor : INoiseSuppressor
{
    private const int STD_OUTPUT_HANDLE = -11;
    private const int STD_ERROR_HANDLE = -12;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint OPEN_EXISTING = 3;
    private const int O_WRONLY = 1;
    private const uint DUPLICATE_SAME_ACCESS = 0x00000002;

    private static readonly IntPtr InvalidHandle = new(-1);
    // Win32 GetCurrentProcess always returns this pseudo-handle, so we hard-code it
    // rather than P/Invoke for what is effectively a constant.
    private static readonly IntPtr CurrentProcessPseudoHandle = new(-1);

    public IDisposable SuppressNativeOutput() => new Scope(NoiseSuppressionLayers.All);

    public IDisposable SuppressNativeOutput(NoiseSuppressionLayers layers) => new Scope(layers);

    private sealed class Scope : IDisposable
    {
        private readonly NoiseSuppressionLayers _layers;

        // Layer 1
        private readonly string? _origOrtLogLevel;
        private readonly string? _origOrtgenaiLogOrtLib;

        // Layer 2 (CRT)
        private int _savedStdoutFd = -1;
        private int _savedStderrFd = -1;
        private int _nulFd = -1;

        // Layer 3 (Win32)
        private IntPtr _origStdoutHandle = InvalidHandle;
        private IntPtr _origStderrHandle = InvalidHandle;
        // Long-lived duplicates of the original kernel handles. CRT _dup2 (Layer 2)
        // closes whatever kernel handle fd 1 / fd 2 currently own, and on Windows
        // those handles are also the targets of GetStdHandle(STD_*_HANDLE) AND the
        // values .NET caches inside Console.Out / Console.Error's WindowsConsoleStream.
        // After CRT runs, restoring SetStdHandle to the captured _origStd*Handle would
        // install a *closed* handle and any subsequent WriteFile (e.g. error rendering
        // through Console.Error after a noisy SDK call) crashes with EBADF. We
        // duplicate the kernel handle BEFORE _dup2 runs so a still-valid handle
        // survives for restore + Console refresh.
        private IntPtr _origStdoutHandleDup = InvalidHandle;
        private IntPtr _origStderrHandleDup = InvalidHandle;
        private IntPtr _nulHandle = InvalidHandle;

        // True once the CRT _dup2 has actually executed (and thus closed the
        // original kernel handle that GetStdHandle / .NET were referencing).
        // Drives the "use the duplicate, refresh Console.*" path on dispose.
        private bool _stdoutHandleClosedByCrt;
        private bool _stderrHandleClosedByCrt;
        private bool _stdoutSetToNul;
        private bool _stderrSetToNul;

        // Layer 5 (managed)
        private readonly TextWriter _origOut;
        private readonly TextWriter _origError;
        private readonly Encoding _origInputEncoding;

        private bool _disposed;

        public Scope(NoiseSuppressionLayers layers)
        {
            _layers = layers;

            // ---- Layer 1: env vars (best-effort) ----
            // Restricted/sandboxed environments may forbid Environment.SetEnvironmentVariable;
            // env vars are a best-effort layer per INoiseSuppressor's failure semantics, so
            // failures here are logged via Trace and activation continues.
            _origOrtLogLevel = Environment.GetEnvironmentVariable("ORT_LOG_LEVEL");
            _origOrtgenaiLogOrtLib = Environment.GetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB");
            if ((_layers & NoiseSuppressionLayers.EnvVars) != 0)
            {
                try
                {
                    Environment.SetEnvironmentVariable("ORT_LOG_LEVEL", "4");
                    Environment.SetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB", "1");
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        "WindowsNoiseSuppressor: layer 1 (env var) setup failed: {0}", ex);
                }
            }

            // ---- Layer 5 prep (capture before any redirects so restore is exact) ----
            _origOut = Console.Out;
            _origError = Console.Error;
            _origInputEncoding = Console.InputEncoding;

            try
            {
                if ((_layers & NoiseSuppressionLayers.NativeStdio) == 0)
                {
                    // No native layers requested — nothing else to do for layers 2/3.
                    MaybeApplyManagedLayer();
                    return;
                }

                // Capture the *original* std handles before any other layer runs. The CRT's
                // _dup2 (Layer 2) mutates STD_OUTPUT_HANDLE / STD_ERROR_HANDLE as a side
                // effect, so capturing inside Layer 3 below would snapshot the NUL handle
                // CRT just installed instead of whatever the caller had set up.
                var redirectStdout = (_layers & NoiseSuppressionLayers.NativeStdout) != 0;
                var redirectStderr = (_layers & NoiseSuppressionLayers.NativeStderr) != 0;
                if (redirectStdout) _origStdoutHandle = GetStdHandle(STD_OUTPUT_HANDLE);
                if (redirectStderr) _origStderrHandle = GetStdHandle(STD_ERROR_HANDLE);

                // Duplicate the original kernel handles so a valid copy survives the
                // CRT _dup2 below. This is what the dispose path restores via SetStdHandle
                // (and what a refreshed Console.Out / Console.Error wraps) instead of the
                // now-closed _origStd*Handle. We do this BEFORE Layer 2 so the duplicate
                // is created from a live handle.
                if (redirectStdout && IsValidHandle(_origStdoutHandle))
                {
                    if (!DuplicateHandle(
                            CurrentProcessPseudoHandle,
                            _origStdoutHandle,
                            CurrentProcessPseudoHandle,
                            out _origStdoutHandleDup,
                            0,
                            false,
                            DUPLICATE_SAME_ACCESS))
                    {
                        _origStdoutHandleDup = InvalidHandle;
                    }
                }
                if (redirectStderr && IsValidHandle(_origStderrHandle))
                {
                    if (!DuplicateHandle(
                            CurrentProcessPseudoHandle,
                            _origStderrHandle,
                            CurrentProcessPseudoHandle,
                            out _origStderrHandleDup,
                            0,
                            false,
                            DUPLICATE_SAME_ACCESS))
                    {
                        _origStderrHandleDup = InvalidHandle;
                    }
                }

                // ---- Layer 2: CRT fd redirect (best-effort) ----
                // The CRT layer is best-effort; layer 3 (Win32 SetStdHandle) is the
                // primary mechanism. We log via Trace so failures remain observable
                // in diagnostic builds without breaking the rest of activation.
                //
                // Stdout vs stderr redirection is independent: NoiseSuppressionLayers
                // .NativeOnly only sets NativeStderr so a live UI rendering through
                // Console.Out (e.g. a Spectre progress widget) keeps working while
                // ORT/cpuinfo's stderr API-version warnings get silenced.
                try
                {
                    _nulFd = Open("NUL", O_WRONLY);
                    if (_nulFd >= 0)
                    {
                        if (redirectStdout)
                        {
                            RedirectCrtFd(
                                fd: 1,
                                savedFd: ref _savedStdoutFd,
                                preservedHandle: _origStdoutHandleDup,
                                closedOriginalHandle: ref _stdoutHandleClosedByCrt,
                                streamName: "stdout");
                        }
                        if (redirectStderr)
                        {
                            RedirectCrtFd(
                                fd: 2,
                                savedFd: ref _savedStderrFd,
                                preservedHandle: _origStderrHandleDup,
                                closedOriginalHandle: ref _stderrHandleClosedByCrt,
                                streamName: "stderr");
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        "WindowsNoiseSuppressor: layer 2 (CRT fd redirect) setup failed: {0}", ex);
                }

                // ---- Layer 3: Win32 SetStdHandle (primary) ----
                // No catch — failure here defeats the whole point of the suppressor,
                // so let the exception propagate to the caller. The outer constructor
                // catch disposes partial native state before rethrowing.
                _nulHandle = CreateFile(
                    "NUL",
                    GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (_nulHandle == InvalidHandle)
                {
                    throw new System.ComponentModel.Win32Exception(
                        Marshal.GetLastWin32Error(),
                        "WindowsNoiseSuppressor: failed to open NUL device for layer 3 (Win32 SetStdHandle).");
                }

                if (redirectStdout && !SetStdHandle(STD_OUTPUT_HANDLE, _nulHandle))
                {
                    throw new System.ComponentModel.Win32Exception(
                        Marshal.GetLastWin32Error(),
                        "WindowsNoiseSuppressor: failed to redirect STD_OUTPUT_HANDLE for layer 3 (Win32 SetStdHandle).");
                }
                _stdoutSetToNul = redirectStdout;

                if (redirectStderr && !SetStdHandle(STD_ERROR_HANDLE, _nulHandle))
                {
                    throw new System.ComponentModel.Win32Exception(
                        Marshal.GetLastWin32Error(),
                        "WindowsNoiseSuppressor: failed to redirect STD_ERROR_HANDLE for layer 3 (Win32 SetStdHandle).");
                }
                _stderrSetToNul = redirectStderr;

                MaybeApplyManagedLayer();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void MaybeApplyManagedLayer()
        {
            // ---- Layer 5: managed Console wrappers ----
            if ((_layers & NoiseSuppressionLayers.ManagedConsole) == 0) return;
            Console.SetOut(NoOpTextWriter.Instance);
            Console.SetError(NoOpTextWriter.Instance);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            // Reverse order — but with Layer 2 (CRT) restored *before* Layer 3 (Win32).
            // The CRT's _dup2 restore can internally re-call SetStdHandle to point at
            // the original system stdout, so we let it run first and then have Layer 3
            // explicitly put back whatever the std handle was when we activated. This
            // matters when a caller (e.g. an integration test) had pointed STD_OUTPUT_HANDLE
            // somewhere bespoke before activating the suppressor — we must restore *that*,
            // not whatever fd 1 happens to map to natively.

            // Layer 5 — managed (only if we actually swapped it)
            if ((_layers & NoiseSuppressionLayers.ManagedConsole) != 0)
            {
                TryRestore("Console.Out", () => Console.SetOut(_origOut));
                TryRestore("Console.Error", () => Console.SetError(_origError));
                TryRestore("Console.InputEncoding", () => Console.InputEncoding = _origInputEncoding);
            }

            // Layer 2 — CRT (run first so any SetStdHandle side effect is overwritten below).
            // Each fd is saved independently based on the NativeStdout / NativeStderr flags;
            // -1 means we never touched it, so skip the restore.
            TryRestore("CRT fd restore", () =>
            {
                if (_savedStdoutFd >= 0)
                {
                    if (Dup2(_savedStdoutFd, 1) != 0)
                    {
                        System.Diagnostics.Trace.TraceWarning(
                            "WindowsNoiseSuppressor: CRT _dup2(saved stdout, 1) failed during dispose: {0}",
                            Marshal.GetLastWin32Error());
                    }
                    Close(_savedStdoutFd);
                }
                if (_savedStderrFd >= 0)
                {
                    if (Dup2(_savedStderrFd, 2) != 0)
                    {
                        System.Diagnostics.Trace.TraceWarning(
                            "WindowsNoiseSuppressor: CRT _dup2(saved stderr, 2) failed during dispose: {0}",
                            Marshal.GetLastWin32Error());
                    }
                    Close(_savedStderrFd);
                }
                if (_nulFd >= 0) Close(_nulFd);
            });

            // Layer 3 — Win32 (explicit restore is the final word). We restore
            // STD_*_HANDLE to the *duplicate* of the original kernel handle (created
            // before Layer 2 ran) when CRT _dup2 closed the original. The original
            // handle value is invalid by now — installing it would leave callers
            // (.NET's Console.OpenStandardError, future GetStdHandle consumers) holding
            // a closed handle that fails on first WriteFile with EBADF.
            // When CRT _dup2 was NOT applied (best-effort path failed earlier) the
            // original handle is still alive and is the correct restore target —
            // close the unused duplicate to avoid leaking it.
            var stdoutRestored = !_stdoutSetToNul;
            var stderrRestored = !_stderrSetToNul;

            if (_stdoutHandleClosedByCrt && IsValidHandle(_origStdoutHandleDup))
            {
                stdoutRestored = TrySetStdHandle(
                    "STD_OUTPUT_HANDLE restore",
                    STD_OUTPUT_HANDLE,
                    _origStdoutHandleDup);
                if (!stdoutRestored) TryCloseHandle("stdout duplicate", _origStdoutHandleDup);
            }
            else if (IsValidHandle(_origStdoutHandle))
            {
                stdoutRestored = TrySetStdHandle(
                    "STD_OUTPUT_HANDLE restore",
                    STD_OUTPUT_HANDLE,
                    _origStdoutHandle);
                if (IsValidHandle(_origStdoutHandleDup)) TryCloseHandle("stdout duplicate", _origStdoutHandleDup);
            }
            else if (IsValidHandle(_origStdoutHandleDup))
            {
                TryCloseHandle("stdout duplicate", _origStdoutHandleDup);
            }

            if (_stderrHandleClosedByCrt && IsValidHandle(_origStderrHandleDup))
            {
                stderrRestored = TrySetStdHandle(
                    "STD_ERROR_HANDLE restore",
                    STD_ERROR_HANDLE,
                    _origStderrHandleDup);
                if (!stderrRestored) TryCloseHandle("stderr duplicate", _origStderrHandleDup);
            }
            else if (IsValidHandle(_origStderrHandle))
            {
                stderrRestored = TrySetStdHandle(
                    "STD_ERROR_HANDLE restore",
                    STD_ERROR_HANDLE,
                    _origStderrHandle);
                if (IsValidHandle(_origStderrHandleDup)) TryCloseHandle("stderr duplicate", _origStderrHandleDup);
            }
            else if (IsValidHandle(_origStderrHandleDup))
            {
                TryCloseHandle("stderr duplicate", _origStderrHandleDup);
            }

            var nulHandleStillInstalled =
                (_stdoutSetToNul && !stdoutRestored) ||
                (_stderrSetToNul && !stderrRestored);
            if (IsValidHandle(_nulHandle) && !nulHandleStillInstalled)
            {
                TryCloseHandle("NUL handle", _nulHandle);
            }
            else if (nulHandleStillInstalled)
            {
                System.Diagnostics.Trace.TraceWarning(
                    "WindowsNoiseSuppressor: leaving NUL handle open because a std handle restore failed.");
            }

            // Refresh Console.Out / Console.Error if CRT _dup2 invalidated their cached
            // kernel handles. Without this step the .NET runtime keeps using the
            // closed handle value and the next write (e.g. error rendering after a
            // SDK call that triggered noise suppression) crashes with
            // System.IO.IOException("The handle is invalid"). We only swap when the
            // current writer is *still* the one we captured at activation — tests
            // and diagnostic harnesses that installed their own writer must keep
            // theirs untouched.
            if (_stdoutHandleClosedByCrt && stdoutRestored)
            {
                TryRestore("Refresh Console.Out", () =>
                {
                    if (ReferenceEquals(Console.Out, _origOut))
                    {
                        var fresh = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                        Console.SetOut(TextWriter.Synchronized(fresh));
                    }
                });
            }
            if (_stderrHandleClosedByCrt && stderrRestored)
            {
                TryRestore("Refresh Console.Error", () =>
                {
                    if (ReferenceEquals(Console.Error, _origError))
                    {
                        var fresh = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
                        Console.SetError(TextWriter.Synchronized(fresh));
                    }
                });
            }

            // Layer 1 — env (only if we set them)
            if ((_layers & NoiseSuppressionLayers.EnvVars) != 0)
            {
                TryRestore("ORT_LOG_LEVEL restore",
                    () => Environment.SetEnvironmentVariable("ORT_LOG_LEVEL", _origOrtLogLevel));
                TryRestore("ORTGENAI_LOG_ORT_LIB restore",
                    () => Environment.SetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB", _origOrtgenaiLogOrtLib));
            }
        }

        private void RedirectCrtFd(
            int fd,
            ref int savedFd,
            IntPtr preservedHandle,
            ref bool closedOriginalHandle,
            string streamName)
        {
            if (!IsValidHandle(preservedHandle))
            {
                System.Diagnostics.Trace.TraceWarning(
                    "WindowsNoiseSuppressor: skipping CRT {0} redirect because the original handle could not be duplicated.",
                    streamName);
                return;
            }

            try
            {
                savedFd = Dup(fd);
                if (savedFd < 0)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        "WindowsNoiseSuppressor: CRT _dup({0}) failed for {1}: {2}",
                        fd,
                        streamName,
                        Marshal.GetLastWin32Error());
                    return;
                }

                if (Dup2(_nulFd, fd) == 0)
                {
                    closedOriginalHandle = true;
                    return;
                }

                System.Diagnostics.Trace.TraceWarning(
                    "WindowsNoiseSuppressor: CRT _dup2(NUL, {0}) failed for {1}: {2}",
                    fd,
                    streamName,
                    Marshal.GetLastWin32Error());

                Close(savedFd);
                savedFd = -1;
            }
            catch
            {
                if (!closedOriginalHandle && savedFd >= 0)
                {
                    Close(savedFd);
                    savedFd = -1;
                }
                throw;
            }
        }

        private static bool TrySetStdHandle(string label, int stdHandle, IntPtr handle)
        {
            try
            {
                if (SetStdHandle(stdHandle, handle)) return true;

                System.Diagnostics.Trace.TraceWarning(
                    "WindowsNoiseSuppressor: {0} failed during dispose: Win32 error {1}",
                    label,
                    Marshal.GetLastWin32Error());
                return false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(
                    "WindowsNoiseSuppressor: {0} failed during dispose: {1}", label, ex);
                return false;
            }
        }

        private static void TryCloseHandle(string label, IntPtr handle)
        {
            try
            {
                if (!CloseHandle(handle))
                {
                    System.Diagnostics.Trace.TraceWarning(
                        "WindowsNoiseSuppressor: closing {0} failed during dispose: Win32 error {1}",
                        label,
                        Marshal.GetLastWin32Error());
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(
                    "WindowsNoiseSuppressor: closing {0} failed during dispose: {1}", label, ex);
            }
        }

        private static void TryRestore(string label, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(
                    "WindowsNoiseSuppressor: {0} failed during dispose: {1}", label, ex);
            }
        }

        private static bool IsValidHandle(IntPtr handle) => handle != InvalidHandle && handle != IntPtr.Zero;
    }

    // -----------------------------------------------------------------------------
    // P/Invoke — all via [LibraryImport] for source-generated, AOT-safe marshalling.
    // -----------------------------------------------------------------------------

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GetStdHandle(int nStdHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    [LibraryImport(
        "kernel32.dll",
        EntryPoint = "CreateFileW",
        StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    private static partial IntPtr CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    [LibraryImport("ucrtbase.dll", EntryPoint = "_dup", SetLastError = true)]
    private static partial int Dup(int fd);

    [LibraryImport("ucrtbase.dll", EntryPoint = "_dup2", SetLastError = true)]
    private static partial int Dup2(int fd1, int fd2);

    [LibraryImport("ucrtbase.dll", EntryPoint = "_close", SetLastError = true)]
    private static partial int Close(int fd);

    [LibraryImport(
        "ucrtbase.dll",
        EntryPoint = "_open",
        StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true)]
    private static partial int Open(string path, int flags);
}

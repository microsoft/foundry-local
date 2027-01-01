// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Foundry.Core.Platform;
using Foundry.Core.Platform.Noise;

namespace Foundry.Core.Tests.Platform.Noise;

/// <summary>
/// Integration tests for <see cref="WindowsNoiseSuppressor"/>'s native handle redirect
/// (layer 3). These tests verify that the suppressor really does redirect the process's
/// <c>STD_OUTPUT_HANDLE</c> away from its caller-supplied target while active, and
/// restores it on dispose.
///
/// <para>
/// The test installs its own temp-file handle via <c>SetStdHandle</c> first, then
/// activates the suppressor, then asserts that the suppressor swapped the std handle
/// out from under the temp file. After dispose, the temp file's contents prove that
/// writes routed through <c>WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), ...)</c> while
/// the suppressor was active never reached our temp file.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(NoiseSuppressorCollection.Name)]
public partial class WindowsNoiseSuppressorIntegrationTests
{
    private const int STD_OUTPUT_HANDLE = -11;
    private const int STD_ERROR_HANDLE = -12;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 1;
    private const uint FILE_SHARE_WRITE = 2;
    private const uint CREATE_ALWAYS = 2;

    [Fact]
    [Trait("Category", "Integration")]
    public void Suppress_NativeWritesDuringScope_DoNotReachOriginalHandle()
    {
        if (!OperatingSystem.IsWindows()) return;

        var tempPath = Path.Combine(Path.GetTempPath(), $"noise-suppressor-{Guid.NewGuid():N}.log");
        var originalStdout = GetStdHandle(STD_OUTPUT_HANDLE);

        IntPtr tempHandle = IntPtr.Zero;
        try
        {
            tempHandle = CreateFile(
                tempPath,
                GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                CREATE_ALWAYS,
                0,
                IntPtr.Zero);
            Assert.NotEqual(new IntPtr(-1), tempHandle);

            // Point std-out at the temp file so we can observe what reaches it.
            Assert.True(SetStdHandle(STD_OUTPUT_HANDLE, tempHandle));

            WriteToStdout("BEFORE\n");

            using (new WindowsNoiseSuppressor().SuppressNativeOutput())
            {
                // Inside the scope std-out should NOT be the temp file any more —
                // suppressor redirected it to NUL.
                var insideHandle = GetStdHandle(STD_OUTPUT_HANDLE);
                Assert.NotEqual(tempHandle, insideHandle);

                WriteToStdout("DURING\n");
            }

            // After dispose std-out should be RESTORED to a writable handle that
            // points at the same file as tempHandle. The suppressor restores via a
            // duplicate of tempHandle (created before CRT _dup2 closed the original)
            // so the handle value differs but writes still land on the temp file.
            // Functional check: writing through the restored std-out reaches the file.
            WriteToStdout("AFTER\n");

            // Capture the duplicate handle the suppressor installed so we can close
            // it explicitly — SetStdHandle below only changes what GetStdHandle
            // returns, the duplicate kernel handle would otherwise stay open and
            // hold a write-lock on the temp file, blocking File.ReadAllText below.
            var dup = GetStdHandle(STD_OUTPUT_HANDLE);

            // Restore the *original* process std-out before opening the file for read,
            // so any teardown logging by the test runner doesn't write into our file.
            Assert.True(SetStdHandle(STD_OUTPUT_HANDLE, originalStdout));
            if (dup != IntPtr.Zero && dup != new IntPtr(-1) && dup != tempHandle)
            {
                CloseHandle(dup);
            }
            CloseHandle(tempHandle);
            tempHandle = IntPtr.Zero;

            var contents = ReadAllTextShared(tempPath);
            Assert.Contains("BEFORE", contents);
            Assert.Contains("AFTER", contents);
            Assert.DoesNotContain("DURING", contents);
        }
        finally
        {
            // Defensive cleanup if an assertion exploded mid-flight.
            try { SetStdHandle(STD_OUTPUT_HANDLE, originalStdout); } catch { }
            if (tempHandle != IntPtr.Zero && tempHandle != new IntPtr(-1)) CloseHandle(tempHandle);
            try { File.Delete(tempPath); } catch { }
        }
    }

    /// <summary>
    /// Regression for the "handle is invalid" crash that surfaced when the SDK's EP
    /// download wrapped its noisy native call in a NativeOnly suppression scope and
    /// the command later tried to render an error through <see cref="Console.Error"/>.
    ///
    /// <para>
    /// CRT <c>_dup2(NUL, 2)</c> closes the kernel handle that fd 2 currently owns —
    /// which on Windows is also the value <c>GetStdHandle(STD_ERROR_HANDLE)</c>
    /// returned and the value <see cref="Console.Error"/>'s <c>WindowsConsoleStream</c>
    /// caches. Restoring <c>STD_ERROR_HANDLE</c> to that captured-but-now-closed
    /// handle on dispose left the std handle table holding an invalid handle and
    /// any subsequent <c>WriteFile</c> against it crashed the process with
    /// <c>System.IO.IOException("The handle is invalid")</c>.
    ///
    /// This test asserts that, after a NativeOnly stderr-only suppression scope has
    /// disposed, <c>STD_ERROR_HANDLE</c> still points at a writable kernel handle.
    /// The implementation guarantees this by duplicating the original kernel handles
    /// before the CRT layer runs and restoring via the duplicate, then refreshing
    /// <see cref="Console.Out"/> / <see cref="Console.Error"/> if they were the writers
    /// the CRT close invalidated.
    /// </para>
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void Dispose_AfterNativeStderrSuppression_LeavesStdErrorHandleWritable()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Capture the writers before the suppression scope so we can restore them
        // unconditionally — Console.SetError refresh (the production fix) installs
        // a new wrapper that shouldn't leak into other tests via process-global state.
        var origConsoleError = Console.Error;
        var origConsoleOut = Console.Out;
        var originalStderr = GetStdHandle(STD_ERROR_HANDLE);
        var tempPath = Path.Combine(Path.GetTempPath(), $"noise-suppressor-console-error-{Guid.NewGuid():N}.log");
        IntPtr tempHandle = IntPtr.Zero;
        try
        {
            tempHandle = CreateFile(
                tempPath,
                GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                CREATE_ALWAYS,
                0,
                IntPtr.Zero);
            Assert.NotEqual(new IntPtr(-1), tempHandle);

            Assert.True(SetStdHandle(STD_ERROR_HANDLE, tempHandle));
            Console.SetError(TextWriter.Synchronized(
                new StreamWriter(Console.OpenStandardError()) { AutoFlush = true }));

            using (new WindowsNoiseSuppressor().SuppressNativeOutput(
                       NoiseSuppressionLayers.NativeStderr | NoiseSuppressionLayers.EnvVars))
            {
                // Inside the scope the std error handle is redirected to NUL.
            }

            // After dispose the std handle must be a valid, writable handle. Without
            // the duplicate-and-restore fix this is a closed handle and WriteFile
            // returns false (and any TextWriter wrapping it raises IOException).
            var afterStdError = GetStdHandle(STD_ERROR_HANDLE);
            Assert.NotEqual(IntPtr.Zero, afterStdError);
            Assert.NotEqual(new IntPtr(-1), afterStdError);

            var bytes = System.Text.Encoding.UTF8.GetBytes(string.Empty);
            var ok = WriteFile(afterStdError, bytes, 0, out _, IntPtr.Zero);
            Assert.True(
                ok,
                $"STD_ERROR_HANDLE must be writable after suppressor disposal; WriteFile failed (Win32 error {Marshal.GetLastWin32Error()}).");

            Console.Error.WriteLine("AFTER");
            Console.Error.Flush();

            var restoredStderr = GetStdHandle(STD_ERROR_HANDLE);
            Assert.True(SetStdHandle(STD_ERROR_HANDLE, originalStderr));
            if (restoredStderr != IntPtr.Zero && restoredStderr != new IntPtr(-1) && restoredStderr != tempHandle)
            {
                CloseHandle(restoredStderr);
            }
            if (tempHandle != IntPtr.Zero && tempHandle != new IntPtr(-1))
            {
                CloseHandle(tempHandle);
                tempHandle = IntPtr.Zero;
            }

            var contents = ReadAllTextShared(tempPath);
            Assert.Contains("AFTER", contents);
        }
        finally
        {
            try { SetStdHandle(STD_ERROR_HANDLE, originalStderr); } catch { }
            // Restore the captured TextWriters so subsequent tests see the writers
            // they expect (the noise suppressor's Console.SetError refresh leaves a
            // new wrapper installed by design).
            Console.SetError(origConsoleError);
            Console.SetOut(origConsoleOut);
            if (tempHandle != IntPtr.Zero && tempHandle != new IntPtr(-1)) CloseHandle(tempHandle);
            try { File.Delete(tempPath); } catch { }
        }
    }

    private static void WriteToStdout(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var handle = GetStdHandle(STD_OUTPUT_HANDLE);
        WriteFile(handle, bytes, (uint)bytes.Length, out _, IntPtr.Zero);
    }

    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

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
    private static partial bool WriteFile(
        IntPtr hFile,
        [In] byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);
}

// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Foundry.Core.Platform.Noise;

namespace Foundry.Core.Tests.Platform.Noise;

/// <summary>
/// Per-layer tests for <see cref="WindowsNoiseSuppressor"/>. The integration test in
/// <c>WindowsNoiseSuppressorIntegrationTests</c> covers Layer 3 (Win32) for stdout;
/// these tests cover the remaining layers individually so a regression in any one
/// surfaces as a focused failure.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(NoiseSuppressorCollection.Name)]
public partial class WindowsNoiseSuppressorLayersTests
{
    private const int STD_OUTPUT_HANDLE = -11;
    private const int STD_ERROR_HANDLE = -12;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 1;
    private const uint FILE_SHARE_WRITE = 2;
    private const uint CREATE_ALWAYS = 2;

    [Fact]
    [Trait("Category", "Unit")]
    public void Suppress_SetsOrtEnvVars_RestoresOnDispose()
    {
        if (!OperatingSystem.IsWindows()) return;

        var origLog = Environment.GetEnvironmentVariable("ORT_LOG_LEVEL");
        var origGenai = Environment.GetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB");
        try
        {
            Environment.SetEnvironmentVariable("ORT_LOG_LEVEL", "test-sentinel");
            Environment.SetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB", null);

            using (new WindowsNoiseSuppressor().SuppressNativeOutput())
            {
                Assert.Equal("4", Environment.GetEnvironmentVariable("ORT_LOG_LEVEL"));
                Assert.Equal("1", Environment.GetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB"));
            }

            Assert.Equal("test-sentinel", Environment.GetEnvironmentVariable("ORT_LOG_LEVEL"));
            Assert.Null(Environment.GetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORT_LOG_LEVEL", origLog);
            Environment.SetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB", origGenai);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Suppress_WrapsConsoleStreams_RestoresOnDispose()
    {
        if (!OperatingSystem.IsWindows()) return;

        var origOut = Console.Out;
        var origError = Console.Error;

        try
        {
            using (new WindowsNoiseSuppressor().SuppressNativeOutput())
            {
                Assert.NotSame(origOut, Console.Out);
                Assert.NotSame(origError, Console.Error);
            }

            // After dispose Layer 5 restores the captured Console.Out/Error first,
            // but the suppressor then replaces them with FRESH wrappers because
            // CRT _dup2 closed the kernel handle the original streams cached.
            // Functional invariant: the post-dispose writers must be usable —
            // Spectre's error renderer writes through Console.Error after the
            // suppressor disposes and that path must not throw.
            Console.Error.Write(string.Empty);
            Console.Out.Write(string.Empty);
        }
        finally
        {
            // Restore the originals so other tests see the writers they expect.
            Console.SetOut(origOut);
            Console.SetError(origError);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Suppress_NativeOnly_LeavesConsoleStreamsAloneDuringScope()
    {
        if (!OperatingSystem.IsWindows()) return;

        var origOut = Console.Out;
        var origError = Console.Error;

        try
        {
            using (new WindowsNoiseSuppressor().SuppressNativeOutput(Foundry.Core.Platform.NoiseSuppressionLayers.NativeOnly))
            {
                // NativeOnly must not swap Console.Out/Error DURING the scope —
                // that's the whole point: a Spectre live UI rendering through
                // Console.Out keeps painting.
                Assert.Same(origOut, Console.Out);
                Assert.Same(origError, Console.Error);
            }

            // Console.Out is untouched (NativeOnly does not redirect stdout).
            Assert.Same(origOut, Console.Out);

            // Console.Error IS replaced on dispose with a fresh wrapper because the
            // CRT layer 2 close-on-_dup2 invalidated the kernel handle that the
            // original Console.Error's WindowsConsoleStream cached. The new writer
            // must be functional — without it, the centralized error handler would
            // crash with "The handle is invalid" on the next render.
            Console.Error.Write(string.Empty);
        }
        finally
        {
            Console.SetError(origError);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Suppress_NativeOnly_LeavesStdoutHandleUntouched()
    {
        if (!OperatingSystem.IsWindows()) return;

        var origStdout = GetStdHandle(STD_OUTPUT_HANDLE);

        using (new WindowsNoiseSuppressor().SuppressNativeOutput(Foundry.Core.Platform.NoiseSuppressionLayers.NativeOnly))
        {
            // STD_OUTPUT_HANDLE must not change — only stderr is redirected in NativeOnly.
            Assert.Equal(origStdout, GetStdHandle(STD_OUTPUT_HANDLE));
        }

        Assert.Equal(origStdout, GetStdHandle(STD_OUTPUT_HANDLE));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Suppress_StderrWritesDuringScope_DoNotReachOriginalHandle()
    {
        if (!OperatingSystem.IsWindows()) return;

        var tempPath = Path.Combine(Path.GetTempPath(), $"noise-suppressor-stderr-{Guid.NewGuid():N}.log");
        var originalStderr = GetStdHandle(STD_ERROR_HANDLE);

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

            WriteToHandle(GetStdHandle(STD_ERROR_HANDLE), "BEFORE\n");

            using (new WindowsNoiseSuppressor().SuppressNativeOutput())
            {
                var insideHandle = GetStdHandle(STD_ERROR_HANDLE);
                Assert.NotEqual(tempHandle, insideHandle);
                WriteToHandle(GetStdHandle(STD_ERROR_HANDLE), "DURING\n");
            }

            // After dispose STD_ERROR_HANDLE is restored to a *duplicate* of
            // tempHandle (we duplicate before CRT _dup2 closes the original),
            // so the handle VALUE differs but writes still land on the temp
            // file. Verify that functionally rather than asserting handle equality.
            WriteToHandle(GetStdHandle(STD_ERROR_HANDLE), "AFTER\n");

            // Capture the suppressor's installed duplicate so we can close it
            // explicitly — SetStdHandle below only swaps the value GetStdHandle
            // returns; the duplicate kernel handle stays open and would hold a
            // write-lock on the temp file otherwise.
            var dup = GetStdHandle(STD_ERROR_HANDLE);
            Assert.True(SetStdHandle(STD_ERROR_HANDLE, originalStderr));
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
            try { SetStdHandle(STD_ERROR_HANDLE, originalStderr); } catch { }
            if (tempHandle != IntPtr.Zero && tempHandle != new IntPtr(-1)) CloseHandle(tempHandle);
            try { File.Delete(tempPath); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Suppress_CrtFdWritesDuringScope_DoNotReachOriginalStdHandle()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Install a temp std-out handle, then activate suppressor and write to fd 1
        // and fd 2 via ucrtbase _write. Layer 2 redirects fd 1/2 to NUL and Layer 3
        // redirects the std-out/err Win32 handles to NUL — so our temp file must not
        // see anything written during the scope.
        var tempPath = Path.Combine(Path.GetTempPath(), $"noise-suppressor-crt-{Guid.NewGuid():N}.log");
        var originalStdout = GetStdHandle(STD_OUTPUT_HANDLE);
        var originalStderr = GetStdHandle(STD_ERROR_HANDLE);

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

            // Re-point both std handles at our temp file so any leak is observable.
            Assert.True(SetStdHandle(STD_OUTPUT_HANDLE, tempHandle));
            Assert.True(SetStdHandle(STD_ERROR_HANDLE, tempHandle));

            WriteToHandle(tempHandle, "BEFORE\n");

            using (new WindowsNoiseSuppressor().SuppressNativeOutput())
            {
                // Write via CRT _write to fd 1 and fd 2. If Layer 2 worked, these
                // go to NUL via the CRT side; if it didn't but Layer 3 did, they
                // still land on the swapped Win32 handle (NUL) — either way they
                // must NOT reach our tempHandle.
                WriteCrt(1, "CRT_FD_1\n");
                WriteCrt(2, "CRT_FD_2\n");
            }

            // After dispose, std handles are restored to *duplicates* of tempHandle
            // (the suppressor preserves access via DuplicateHandle to survive CRT
            // _dup2 closing the original). The handle values differ but writes
            // still reach the temp file — verify functionally.
            WriteToHandle(GetStdHandle(STD_OUTPUT_HANDLE), "AFTER\n");

            // Capture the suppressor's installed duplicates so we can close them
            // explicitly — SetStdHandle below only swaps the value GetStdHandle
            // returns; the duplicate kernel handles stay open and would hold a
            // write-lock on the temp file otherwise.
            var dupOut = GetStdHandle(STD_OUTPUT_HANDLE);
            var dupErr = GetStdHandle(STD_ERROR_HANDLE);

            // Restore the originals before reading the temp file.
            Assert.True(SetStdHandle(STD_OUTPUT_HANDLE, originalStdout));
            Assert.True(SetStdHandle(STD_ERROR_HANDLE, originalStderr));
            if (dupOut != IntPtr.Zero && dupOut != new IntPtr(-1) && dupOut != tempHandle) CloseHandle(dupOut);
            if (dupErr != IntPtr.Zero && dupErr != new IntPtr(-1) && dupErr != tempHandle && dupErr != dupOut) CloseHandle(dupErr);
            CloseHandle(tempHandle);
            tempHandle = IntPtr.Zero;

            var contents = ReadAllTextShared(tempPath);
            Assert.Contains("BEFORE", contents);
            Assert.Contains("AFTER", contents);
            Assert.DoesNotContain("CRT_FD_1", contents);
            Assert.DoesNotContain("CRT_FD_2", contents);
        }
        finally
        {
            try { SetStdHandle(STD_OUTPUT_HANDLE, originalStdout); } catch { }
            try { SetStdHandle(STD_ERROR_HANDLE, originalStderr); } catch { }
            if (tempHandle != IntPtr.Zero && tempHandle != new IntPtr(-1)) CloseHandle(tempHandle);
            try { File.Delete(tempPath); } catch { }
        }
    }

    private static void WriteToHandle(IntPtr handle, string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        WriteFile(handle, bytes, (uint)bytes.Length, out _, IntPtr.Zero);
    }

    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static unsafe void WriteCrt(int fd, string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        fixed (byte* p = bytes)
        {
            CrtWrite(fd, (IntPtr)p, (uint)bytes.Length);
        }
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

    [LibraryImport("ucrtbase.dll", EntryPoint = "_write", SetLastError = true)]
    private static partial int CrtWrite(int fd, IntPtr buffer, uint count);
}

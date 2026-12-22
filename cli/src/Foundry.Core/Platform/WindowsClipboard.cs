// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Foundry.Core.Platform;

internal static partial class WindowsClipboard
{
    private const uint UnicodeTextFormat = 13;
    private const int OpenAttempts = 5;

    public static string? TryReadText()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return TryReadText(WindowsClipboardNative.Instance, Thread.Sleep);
    }

    internal static string? TryReadText(
        IWindowsClipboardNative native,
        Action<int> sleep)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(sleep);

        for (var attempt = 0; attempt < OpenAttempts; attempt++)
        {
            if (native.OpenClipboard(nint.Zero))
            {
                try
                {
                    var memory = native.GetClipboardData(UnicodeTextFormat);
                    if (memory == nint.Zero)
                    {
                        return null;
                    }

                    var pointer = native.GlobalLock(memory);
                    if (pointer == nint.Zero)
                    {
                        var errorCode = native.GetLastError();
                        var cause = new Win32Exception(errorCode);
                        throw new PlatformNotSupportedException(
                            $"Unable to lock Windows clipboard data. {cause.Message} " +
                            $"(Win32 error {errorCode}).",
                            cause);
                    }

                    try
                    {
                        return Marshal.PtrToStringUni(pointer);
                    }
                    finally
                    {
                        _ = native.GlobalUnlock(memory);
                    }
                }
                finally
                {
                    _ = native.CloseClipboard();
                }
            }

            sleep(10);
        }

        throw new PlatformNotSupportedException("Unable to open the Windows clipboard after retrying.");
    }
}

internal interface IWindowsClipboardNative
{
    bool OpenClipboard(nint newOwner);

    bool CloseClipboard();

    nint GetClipboardData(uint format);

    nint GlobalLock(nint memory);

    bool GlobalUnlock(nint memory);

    int GetLastError();
}

internal sealed partial class WindowsClipboardNative : IWindowsClipboardNative
{
    public static readonly WindowsClipboardNative Instance = new();

    public int GetLastError() => Marshal.GetLastPInvokeError();

    public bool OpenClipboard(nint newOwner) => OpenClipboardNative(newOwner);

    public bool CloseClipboard() => CloseClipboardNative();

    public nint GetClipboardData(uint format) => GetClipboardDataNative(format);

    public nint GlobalLock(nint memory) => GlobalLockNative(memory);

    public bool GlobalUnlock(nint memory) => GlobalUnlockNative(memory);

    [LibraryImport("user32.dll", EntryPoint = "OpenClipboard", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboardNative(nint newOwner);

    [LibraryImport("user32.dll", EntryPoint = "CloseClipboard", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboardNative();

    [LibraryImport("user32.dll", EntryPoint = "GetClipboardData", SetLastError = true)]
    private static partial nint GetClipboardDataNative(uint format);

    [LibraryImport("kernel32.dll", EntryPoint = "GlobalLock", SetLastError = true)]
    private static partial nint GlobalLockNative(nint memory);

    [LibraryImport("kernel32.dll", EntryPoint = "GlobalUnlock", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlockNative(nint memory);
}

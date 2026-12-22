// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Core.Platform;

/// <summary>
/// Centralised translation of clipboard-availability failures into a uniform
/// <see cref="FoundryException"/> envelope. <see cref="IPlatformService.CopyToClipboard"/>
/// throws <see cref="PlatformNotSupportedException"/> on Windows/macOS/Linux when
/// the underlying helper is missing or fails, and each platform's inner message
/// is different. Funnelling every call site through this helper keeps the
/// user-facing message and hint identical across platforms while still tailoring
/// the hint to the host operating system.
/// </summary>
public static class ClipboardErrors
{
    /// <summary>Platform-neutral message shown to the user.</summary>
    public const string UnavailableMessage = "Clipboard is not available on this system.";

    /// <summary>
    /// OS-specific actionable hint. The envelope (error code + message) is the
    /// same on every platform; only the hint mentions a Linux install path.
    /// </summary>
    public static string BuildHint()
    {
        if (OperatingSystem.IsLinux())
        {
            return "Install a clipboard helper (wl-clipboard, xclip, or xsel) and try again.";
        }

        return "Enable system clipboard support in your environment and try again.";
    }

    /// <summary>
    /// Wrap a <see cref="PlatformNotSupportedException"/> raised by
    /// <see cref="IPlatformService.CopyToClipboard"/> in a uniform
    /// <see cref="FoundryException"/>.
    /// </summary>
    public static FoundryException Unavailable(PlatformNotSupportedException inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        return new FoundryException(
            ErrorCode.InvalidArgument,
            UnavailableMessage,
            BuildHint(),
            inner);
    }

    /// <summary>
    /// Build the same envelope when the caller already knows clipboard support
    /// is unavailable but has no platform exception to wrap.
    /// </summary>
    public static FoundryException Unavailable() =>
        new(ErrorCode.InvalidArgument, UnavailableMessage, BuildHint());
}

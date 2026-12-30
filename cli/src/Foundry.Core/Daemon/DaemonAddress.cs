// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.Versioning;
using System.Text;
using Foundry.Core.Errors;

namespace Foundry.Core.Daemon;

/// <summary>
/// Per-user IPC endpoint the daemon binds and the CLI connects to.
/// Lives in <c>Foundry.Core</c> so client and server cannot
/// diverge on path computation.
/// </summary>
/// <remarks>
/// <para>
/// Windows: a named pipe of the form <c>\\.\pipe\foundry-cli-{userSid}</c>
/// where <c>userSid</c> is the SID of the current Windows user
/// (<c>WindowsIdentity.GetCurrent().User</c>). Pipe names are limited to
/// 256 characters; the SID is well within that.
/// </para>
/// <para>
/// Unix (macOS/Linux): a Unix domain socket at
/// <c>${XDG_RUNTIME_DIR:-~/.foundry}/daemon.sock</c>. The socket file is
/// created (and bound mode 0600) by the IPC server during bind — this type
/// only computes the path. Per-platform <c>sun_path</c> length validation:
/// Linux ≤ 108 bytes, macOS ≤ 104 bytes (UTF-8 encoded, excluding NUL
/// terminator). Exceeds → throw with a clear message so misconfigured
/// home/runtime directories surface immediately.
/// </para>
/// </remarks>
public readonly record struct DaemonAddress
{
    internal const string RuntimeDirectoryEnvironmentVariable = "XDG_RUNTIME_DIR";

    /// <summary>
    /// Distinguishes the two transport flavours we support. Wire protocol is
    /// identical; only the bind/connect call sites differ.
    /// </summary>
    public enum AddressKind
    {
        /// <summary>Windows named pipe (e.g., <c>\\.\pipe\foundry-cli-S-1-5-…</c>).</summary>
        WindowsNamedPipe,

        /// <summary>Unix domain socket (filesystem path).</summary>
        UnixDomainSocket,
    }

    /// <summary>Transport flavour for this address.</summary>
    public AddressKind Kind { get; }

    /// <summary>
    /// Transport-specific endpoint string. For
    /// <see cref="AddressKind.WindowsNamedPipe"/> this is the pipe name
    /// passed to <c>NamedPipeServerStream</c>/<c>NamedPipeClientStream</c>
    /// (the bare <c>foundry-cli-{sid}</c> portion, NOT the
    /// <c>\\.\pipe\</c> prefix — both APIs prepend that themselves). For
    /// <see cref="AddressKind.UnixDomainSocket"/> this is the absolute
    /// filesystem path.
    /// </summary>
    public string Value { get; }

    private DaemonAddress(AddressKind kind, string value)
    {
        Kind = kind;
        Value = value;
    }

    /// <summary>
    /// Resolves the address for the current process's user. Production
    /// callers should not pass arguments — overrides exist for tests and for
    /// running daemon/CLI under non-default home directories.
    /// </summary>
    public static DaemonAddress ForCurrentUser()
    {
        if (OperatingSystem.IsWindows())
        {
#if FOUNDRY_CHECKOUT_SDK
            if (Guid.TryParseExact(Environment.GetEnvironmentVariable("FOUNDRY_CLI_SMOKE_PIPE"), "N", out var smokeId))
            {
                return new DaemonAddress(AddressKind.WindowsNamedPipe, $"foundry-cli-smoke-{smokeId:N}");
            }
#endif
            return new DaemonAddress(AddressKind.WindowsNamedPipe, BuildWindowsPipeName(GetCurrentUserSid()));
        }

        try
        {
            return new DaemonAddress(AddressKind.UnixDomainSocket, BuildUnixSocketPath(
                xdgRuntimeDir: Environment.GetEnvironmentVariable(RuntimeDirectoryEnvironmentVariable),
                foundryHome: DaemonPaths.GetHome()));
        }
        catch (PathTooLongException ex)
        {
            throw new PermissionException(
                ex.Message,
                hint: "Use a shorter absolute path for FOUNDRY_HOME or XDG_RUNTIME_DIR.",
                errorCode: ErrorCode.FileIoError,
                innerException: ex);
        }
    }

    /// <summary>
    /// Creates an address from an already-computed transport endpoint.
    /// Intended for tests and controlled hosting scenarios that need an
    /// isolated endpoint instead of the per-user default.
    /// </summary>
    public static DaemonAddress FromEndpoint(AddressKind kind, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        return new DaemonAddress(kind, value);
    }

    // ---- Windows path computation ---------------------------------------

    /// <summary>
    /// Builds the Windows named-pipe identifier for a given SID. Pure — used
    /// directly by tests with synthetic SIDs to validate the format.
    /// </summary>
    /// <remarks>
    /// SID format documented in
    /// <see href="https://learn.microsoft.com/en-us/windows/win32/secauthz/sid-strings">Microsoft docs</see>;
    /// shape is <c>S-1-5-...</c> with hyphens and decimal sub-authorities, all
    /// of which are valid in pipe names.
    /// </remarks>
    public static string BuildWindowsPipeName(string userSid)
    {
        ArgumentException.ThrowIfNullOrEmpty(userSid);
        return $"foundry-cli-{userSid}";
    }

    [SupportedOSPlatform("windows")]
    private static string GetCurrentUserSid()
    {
        // System.Security.Principal.WindowsIdentity is the canonical source.
        // We isolate the call here so the [SupportedOSPlatform] attribute
        // stays narrow and the AOT analyzer sees a clean call graph for the
        // non-Windows code path.
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var sidValue = identity.User?.Value;
        if (string.IsNullOrEmpty(sidValue))
        {
            // Should never happen on a logged-in interactive session, but if
            // we ever observe it we want a precise diagnostic, not a NullRef
            // a hundred frames deeper.
            throw new InvalidOperationException(
                "Unable to determine current Windows user SID for daemon pipe address.");
        }
        return sidValue;
    }

    // ---- Unix path computation -----------------------------------------

    /// <summary>
    /// Maximum byte length of the AF_UNIX <c>sun_path</c> field on Linux
    /// (<c>sizeof(sa.sun_path) == 108</c>, NUL terminator included; the
    /// payload limit is therefore 107 bytes — but the kernel tolerates the
    /// 108th byte if it would be the terminator, so 108 is the typical
    /// stated maximum).
    /// </summary>
    public const int LinuxSunPathMaxBytes = 108;

    /// <summary>
    /// Maximum byte length of the AF_UNIX <c>sun_path</c> field on macOS /
    /// BSD-derived systems (<c>sizeof(sa.sun_path) == 104</c>).
    /// </summary>
    public const int MacOsSunPathMaxBytes = 104;

    /// <summary>
    /// Builds the absolute Unix domain-socket path. Relative overrides are
    /// resolved against the current directory before checking the length.
    /// </summary>
    /// <param name="xdgRuntimeDir">
    /// Value of <c>XDG_RUNTIME_DIR</c>, or <c>null</c>/empty if unset. When
    /// set, the socket sits at <c>$XDG_RUNTIME_DIR/daemon.sock</c>; otherwise
    /// it falls back to <c>{foundryHome}/daemon.sock</c>.
    /// </param>
    /// <param name="foundryHome">Resolved Foundry home (e.g., <c>~/.foundry</c>).</param>
    public static string BuildUnixSocketPath(string? xdgRuntimeDir, string foundryHome)
    {
        ArgumentException.ThrowIfNullOrEmpty(foundryHome);

        var directory = !string.IsNullOrEmpty(xdgRuntimeDir) ? xdgRuntimeDir : foundryHome;
        var path = Path.Combine(
            Path.IsPathFullyQualified(directory) ? directory : Path.GetFullPath(directory), "daemon.sock");

        ValidateSunPathLength(path);
        return path;
    }

    private static void ValidateSunPathLength(string path)
    {
        var byteLength = Encoding.UTF8.GetByteCount(path);
        var (limit, platform) = OperatingSystem.IsMacOS()
            ? (MacOsSunPathMaxBytes, "macOS")
            : (LinuxSunPathMaxBytes, "Linux");

        if (byteLength > limit)
        {
            throw new PathTooLongException(
                $"Daemon socket path '{path}' is {byteLength} bytes (UTF-8) and exceeds the {platform} AF_UNIX limit of {limit} bytes.");
        }
    }
}

// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform;

/// <summary>
/// Selects which layers of the noise suppressor are activated. Used to wrap
/// only the noisy native code paths without silencing the managed
/// <see cref="Console"/> writers — important when an interactive UI (e.g. a
/// Spectre.Console live-progress widget) is rendering at the same time the
/// SDK is making noise on the native stdio.
/// </summary>
/// <remarks>
/// Native stdio redirection is split into <see cref="NativeStdout"/> and
/// <see cref="NativeStderr"/> on purpose: a live Spectre widget renders
/// through <see cref="Console.Out"/> (which sits on top of the same OS handle
/// as fd 1), so redirecting native stdout while the widget is painting
/// corrupts the UI. Most ORT/cpuinfo/OGA noise comes through stderr; the
/// common case is therefore <see cref="NativeOnly"/> = env-vars + native
/// stderr only.
/// </remarks>
[Flags]
public enum NoiseSuppressionLayers
{
    /// <summary>
    /// Best-effort env-var hints (<c>ORT_LOG_LEVEL=4</c>, <c>ORTGENAI_LOG_ORT_LIB=1</c>).
    /// </summary>
    EnvVars = 1,

    /// <summary>
    /// Native stdout redirect — Windows: CRT <c>_dup2(fd=1)</c> + Win32
    /// <c>SetStdHandle(STD_OUTPUT_HANDLE)</c>; Unix: no-op (the native layers
    /// don't apply). Don't include this while a Spectre live widget is
    /// rendering — it would shred the UI.
    /// </summary>
    NativeStdout = 2,

    /// <summary>
    /// Native stderr redirect — Windows: CRT <c>_dup2(fd=2)</c> + Win32
    /// <c>SetStdHandle(STD_ERROR_HANDLE)</c>; Unix: no-op. Safe to combine
    /// with a live stdout-rendering widget.
    /// </summary>
    NativeStderr = 4,

    /// <summary>
    /// Managed redirect — replaces <see cref="Console.Out"/> and
    /// <see cref="Console.Error"/> with no-op writers. Don't include this
    /// while a Spectre live widget is rendering — it would silence the UI too.
    /// </summary>
    ManagedConsole = 8,

    /// <summary>
    /// Both native stdout and stderr — the original <see cref="NativeStdout"/>
    /// + <see cref="NativeStderr"/> pair. Equivalent to the legacy
    /// <c>NativeStdio</c> flag retained for backwards compatibility (callers
    /// that still need the combined behaviour).
    /// </summary>
    NativeStdio = NativeStdout | NativeStderr,

    /// <summary>All layers — the original <see cref="INoiseSuppressor.SuppressNativeOutput()"/> behaviour.</summary>
    All = EnvVars | NativeStdout | NativeStderr | ManagedConsole,

    /// <summary>
    /// Native-only suppression that's safe to wrap around a live Spectre UI:
    /// env vars + native stderr only. Stdout is left alone so a renderer
    /// painting through <see cref="Console.Out"/> keeps working; ORT/cpuinfo's
    /// API-version warnings (which flow through stderr) are silenced.
    /// </summary>
    NativeOnly = EnvVars | NativeStderr,
}

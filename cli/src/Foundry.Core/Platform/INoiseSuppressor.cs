// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform;

/// <summary>
/// Cross-platform abstraction over native stdout/stderr noise suppression.
///
/// <para>
/// ONNX Runtime, its <c>cpuinfo</c> dependency, and OGA emit warnings directly to
/// native stdout/stderr that clutter the terminal. <see cref="SuppressNativeOutput"/>
/// activates a platform-specific stack of layers (env vars, CRT fd redirect, Win32
/// <c>SetStdHandle</c> redirect, managed <see cref="Console"/> filter) that route those
/// writes away from the user's terminal. Disposing the returned scope restores the
/// previous state.
/// </para>
///
/// <para>
/// The expected lifetime is "suppress around SDK initialisation and inference calls".
/// On Windows all five noise-suppression layers are active;
/// on Unix only layers 1 (env vars) and 5 (managed filter) apply.
/// </para>
///
/// <para>
/// <b>Failure semantics</b> — setup of the primary platform layer (Win32
/// <c>SetStdHandle</c> on Windows; managed <see cref="Console"/> redirect on Unix)
/// propagates exceptions to the caller so a failed suppressor activation is observable.
/// Best-effort layers (Windows layer 2, the CRT fd redirect; env vars) and all
/// <see cref="IDisposable.Dispose"/> restore paths log failures via
/// <see cref="System.Diagnostics.Trace.TraceWarning(string)"/> instead of throwing —
/// Dispose must be safe to invoke from a <c>finally</c> block and must not break
/// <c>using</c> statements.
/// </para>
///
/// <para>
/// Implementations must be safe to call multiple times in sequence (each call returns
/// an independent scope) but are <b>not</b> required to be safe to nest concurrently —
/// nested scopes restore in LIFO order, but two threads activating simultaneously will
/// race on the global handles.
/// </para>
/// </summary>
public interface INoiseSuppressor
{
    /// <summary>
    /// Activates noise suppression for the lifetime of the returned <see cref="IDisposable"/>.
    /// Disposing the scope restores the prior state. Never returns <c>null</c>.
    /// </summary>
    IDisposable SuppressNativeOutput();

    /// <summary>
    /// Layer-selective overload. <see cref="NoiseSuppressionLayers.NativeOnly"/>
    /// silences ORT/cpuinfo/OGA writes that go straight to native stdio while
    /// leaving managed <see cref="Console"/> writers (and therefore Spectre)
    /// alone — useful when a live UI is rendering.
    /// </summary>
    IDisposable SuppressNativeOutput(NoiseSuppressionLayers layers) => SuppressNativeOutput();
}

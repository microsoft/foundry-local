// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform.Noise;

/// <summary>
/// Cross-platform <see cref="INoiseSuppressor"/> for macOS and Linux — only layers 1
/// (env vars) and 5 (managed <see cref="Console.Out"/> / <see cref="Console.Error"/>
/// wrappers) apply since the Win32 / CRT redirect tricks are Windows-specific.
///
/// <para>
/// Disposing the returned scope restores both the env vars (to <c>null</c> when they
/// were unset previously) and the original <see cref="TextWriter"/> instances.
/// </para>
/// </summary>
public sealed class UnixNoiseSuppressor : INoiseSuppressor
{
    public IDisposable SuppressNativeOutput() => new Scope(NoiseSuppressionLayers.All);

    public IDisposable SuppressNativeOutput(NoiseSuppressionLayers layers) => new Scope(layers);

    private sealed class Scope : IDisposable
    {
        private readonly NoiseSuppressionLayers _layers;
        private readonly string? _origOrtLogLevel;
        private readonly string? _origOrtgenaiLogOrtLib;
        private readonly TextWriter _origOut;
        private readonly TextWriter _origError;
        private bool _disposed;

        public Scope(NoiseSuppressionLayers layers)
        {
            _layers = layers;
            _origOrtLogLevel = Environment.GetEnvironmentVariable("ORT_LOG_LEVEL");
            _origOrtgenaiLogOrtLib = Environment.GetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB");
            _origOut = Console.Out;
            _origError = Console.Error;

            // Layer 1 (env vars) is best-effort per INoiseSuppressor's failure semantics:
            // restricted/sandboxed environments may forbid Environment.SetEnvironmentVariable,
            // so failures are logged via Trace and the primary managed-Console layer still runs.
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
                        "UnixNoiseSuppressor: layer 1 (env var) setup failed: {0}", ex);
                }
            }

            if ((_layers & NoiseSuppressionLayers.ManagedConsole) != 0)
            {
                Console.SetOut(NoOpTextWriter.Instance);
                Console.SetError(NoOpTextWriter.Instance);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if ((_layers & NoiseSuppressionLayers.ManagedConsole) != 0)
            {
                TryRestore("Console.Out", () => Console.SetOut(_origOut));
                TryRestore("Console.Error", () => Console.SetError(_origError));
            }
            if ((_layers & NoiseSuppressionLayers.EnvVars) != 0)
            {
                TryRestore("ORT_LOG_LEVEL",
                    () => Environment.SetEnvironmentVariable("ORT_LOG_LEVEL", _origOrtLogLevel));
                TryRestore("ORTGENAI_LOG_ORT_LIB",
                    () => Environment.SetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB", _origOrtgenaiLogOrtLib));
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
                    "UnixNoiseSuppressor: {0} restore failed during dispose: {1}", label, ex);
            }
        }
    }
}

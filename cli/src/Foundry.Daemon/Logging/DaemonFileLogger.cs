// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using MEL = Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Logging;

/// <summary>
/// <see cref="ILogger"/> shim that forwards every formatted message to its
/// owning <see cref="DaemonFileLoggerProvider"/>. No allocations beyond the
/// formatted message string the framework already produced.
/// </summary>
internal sealed class DaemonFileLogger : ILogger
{
    private readonly DaemonFileLoggerProvider _provider;
    private readonly string _category;

    public DaemonFileLogger(DaemonFileLoggerProvider provider, string category)
    {
        _provider = provider;
        _category = category;
    }

    /// <summary>
    /// Scopes are not propagated to the file sink in v1 — they would require a
    /// scope formatter contract we'd later regret pinning. Returns
    /// <see langword="null"/> per the Microsoft.Extensions.Logging guidance
    /// (callers must tolerate it).
    /// </summary>
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(MEL.LogLevel logLevel) => _provider.IsEnabled(logLevel);

    public void Log<TState>(
        MEL.LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        ArgumentNullException.ThrowIfNull(formatter);
        var message = formatter(state, exception);
        _provider.Write(_category, logLevel, eventId, message, exception);
    }
}

// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Microsoft.Extensions.Logging;
using MEL = Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Logging;

/// <summary>
/// AOT-compatible <see cref="ILoggerProvider"/> that writes
/// daemon log lines to <c>~/.foundry/logs/foundrylocald-yyyy-MM-dd.log</c>
/// (UTC date), with daily rotation and a configurable retention window
/// (default 7 days).
/// </summary>
/// <remarks>
/// <para>
/// <strong>Threading.</strong> All writes serialise on a single gate so the
/// underlying <see cref="StreamWriter"/> is never touched concurrently. Each
/// write flushes synchronously — this is a daemon-startup logger, not a
/// hot-path tracer; correctness over throughput.
/// </para>
/// <para>
/// <strong>AOT.</strong> No reflection, no source generators, no dynamic
/// formatting. The provider only depends on
/// <c>Microsoft.Extensions.Logging.Abstractions</c> (already pinned in
/// <c>Directory.Packages.props</c>) which is fully trim/AOT compatible.
/// </para>
/// </remarks>
internal sealed class DaemonFileLoggerProvider : ILoggerProvider
{
    /// <summary>Default retention — files older than this are pruned at rotation.</summary>
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(7);

    internal const string FileNamePrefix = Foundry.Core.Daemon.DaemonPaths.DaemonLogFilePrefix;
    internal const string FileNameSuffix = Foundry.Core.Daemon.DaemonPaths.DaemonLogFileExtension;
    private const string DateFormat = "yyyy-MM-dd";

    private readonly object _gate = new();
    private readonly string _logsDirectory;
    private readonly IFileSystemClock _clock;
    private readonly MEL.LogLevel _minLevel;
    private readonly TimeSpan _retention;

    private DateOnly _currentFileDate;
    private FileStream? _stream;
    private StreamWriter? _writer;
    private bool _disposed;

    public DaemonFileLoggerProvider(
        string logsDirectory,
        IFileSystemClock clock,
        MEL.LogLevel minLevel,
        TimeSpan? retention = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        ArgumentNullException.ThrowIfNull(clock);

        _logsDirectory = logsDirectory;
        _clock = clock;
        _minLevel = minLevel;
        _retention = retention ?? DefaultRetention;

        Directory.CreateDirectory(_logsDirectory);
    }

    /// <summary>Directory all log files are written to. Exposed for diagnostics / <c>daemon.json</c>.</summary>
    public string LogsDirectory => _logsDirectory;

    /// <summary>Resolved path of the file currently being written, or <see langword="null"/> if no write has happened yet.</summary>
    public string? CurrentFilePath
    {
        get
        {
            lock (_gate)
            {
                return _writer is null ? null : Path.Combine(_logsDirectory, FileNameFor(_currentFileDate));
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new DaemonFileLogger(this, categoryName ?? string.Empty);

    /// <summary>Forces any buffered output to disk. Called by <c>DaemonShutdown</c>.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            _writer?.Flush();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _writer?.Flush(); } catch { /* best-effort */ }
            _writer?.Dispose();
            _stream?.Dispose();
            _writer = null;
            _stream = null;
        }
    }

    internal bool IsEnabled(MEL.LogLevel level) => !_disposed && level >= _minLevel && level != MEL.LogLevel.None;

    internal void Write(string category, MEL.LogLevel level, EventId eventId, string message, Exception? exception)
    {
        if (!IsEnabled(level)) return;

        var now = _clock.UtcNow;
        lock (_gate)
        {
            if (_disposed) return;
            EnsureWriterFor(now);

            _writer!.Write(now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            _writer.Write(' ');
            _writer.Write('[');
            _writer.Write(LevelToken(level));
            _writer.Write("] ");
            if (!string.IsNullOrEmpty(category))
            {
                _writer.Write(category);
                _writer.Write(": ");
            }
            if (eventId.Id != 0 || !string.IsNullOrEmpty(eventId.Name))
            {
                _writer.Write('(');
                _writer.Write(eventId.Id.ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(eventId.Name))
                {
                    _writer.Write('/');
                    _writer.Write(eventId.Name);
                }
                _writer.Write(") ");
            }
            _writer.WriteLine(message);
            if (exception is not null)
            {
                _writer.WriteLine(exception.ToString());
            }
            _writer.Flush();
        }
    }

    private void EnsureWriterFor(DateTimeOffset now)
    {
        var date = DateOnly.FromDateTime(now.UtcDateTime);
        if (_writer is not null && date == _currentFileDate) return;

        _writer?.Flush();
        _writer?.Dispose();
        _stream?.Dispose();
        _writer = null;
        _stream = null;

        _currentFileDate = date;
        var path = Path.Combine(_logsDirectory, FileNameFor(date));
        _stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(_stream) { AutoFlush = false };

        // Rotation point is the natural time to prune older files: cheap and
        // bounded (we only inspect this directory's contents).
        PruneOlderThanRetention(now);
    }

    private void PruneOlderThanRetention(DateTimeOffset now)
    {
        var cutoff = now - _retention;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(_logsDirectory, FileNamePrefix + "*" + FileNameSuffix);
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        foreach (var path in files)
        {
            var name = Path.GetFileName(path);
            if (!TryParseDate(name, out var fileDate)) continue;
            if (fileDate >= DateOnly.FromDateTime(cutoff.UtcDateTime)) continue;
            try { File.Delete(path); } catch { /* best-effort cleanup */ }
        }
    }

    internal static string FileNameFor(DateOnly date)
        => FileNamePrefix + date.ToString(DateFormat, CultureInfo.InvariantCulture) + FileNameSuffix;

    internal static bool TryParseDate(string fileName, out DateOnly date)
    {
        date = default;
        if (!fileName.StartsWith(FileNamePrefix, StringComparison.Ordinal)) return false;
        if (!fileName.EndsWith(FileNameSuffix, StringComparison.Ordinal)) return false;
        var middle = fileName.AsSpan(
            FileNamePrefix.Length,
            fileName.Length - FileNamePrefix.Length - FileNameSuffix.Length);
        return DateOnly.TryParseExact(middle, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static string LevelToken(MEL.LogLevel level) => level switch
    {
        MEL.LogLevel.Trace => "TRC",
        MEL.LogLevel.Debug => "DBG",
        MEL.LogLevel.Information => "INF",
        MEL.LogLevel.Warning => "WRN",
        MEL.LogLevel.Error => "ERR",
        MEL.LogLevel.Critical => "CRT",
        _ => "???",
    };
}

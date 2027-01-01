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
/// hot-path tracer. File I/O failures drop the affected output rather than
/// interrupt daemon operations; the next message can reopen the file.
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
    private readonly Func<string, Stream> _openStream;

    private DateOnly _currentFileDate;
    private StreamWriter? _writer;
    private bool _disposed;

    public DaemonFileLoggerProvider(
        string logsDirectory,
        IFileSystemClock clock,
        MEL.LogLevel minLevel,
        TimeSpan? retention = null,
        Func<string, Stream>? openStream = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        ArgumentNullException.ThrowIfNull(clock);

        _logsDirectory = logsDirectory;
        _clock = clock;
        _minLevel = minLevel;
        _retention = retention ?? DefaultRetention;
        _openStream = openStream ?? OpenLogStream;
    }

    /// <summary>Directory all log files are written to. Exposed for diagnostics / <c>daemon.json</c>.</summary>
    public string LogsDirectory => _logsDirectory;

    internal Func<string, string, IEnumerable<string>> EnumerateLogFiles { private get; init; } = Directory.EnumerateFiles;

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

    /// <summary>Best-effort flush of buffered output. Called by <c>DaemonShutdown</c>.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            try { _writer?.Flush(); }
            catch (Exception ex) when (IsFileFailure(ex)) { CloseWriter(); }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CloseWriter();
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
            try
            {
                var writer = EnsureWriterFor(now);
                WriteEntry(writer, now, category, level, eventId, message, exception);
                writer.Flush();
            }
            catch (Exception ex) when (IsFileFailure(ex))
            {
                CloseWriter();
            }
        }
    }

    private static void WriteEntry(
        StreamWriter writer, DateTimeOffset now, string category, MEL.LogLevel level,
        EventId eventId, string message, Exception? exception)
    {
        writer.Write(now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
        writer.Write(' ');
        writer.Write('[');
        writer.Write(LevelToken(level));
        writer.Write("] ");
        if (!string.IsNullOrEmpty(category))
        {
            writer.Write(category);
            writer.Write(": ");
        }
        if (eventId.Id != 0 || !string.IsNullOrEmpty(eventId.Name))
        {
            writer.Write('(');
            writer.Write(eventId.Id.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(eventId.Name))
            {
                writer.Write('/');
                writer.Write(eventId.Name);
            }
            writer.Write(") ");
        }
        writer.WriteLine(message);
        if (exception is not null)
        {
            writer.WriteLine(exception.ToString());
        }
    }

    private StreamWriter EnsureWriterFor(DateTimeOffset now)
    {
        var date = DateOnly.FromDateTime(now.UtcDateTime);
        if (_writer is not null && date == _currentFileDate) return _writer;

        CloseWriter();
        var path = Path.Combine(_logsDirectory, FileNameFor(date));
        var writer = new StreamWriter(_openStream(path));
        _writer = writer;
        _currentFileDate = date;

        // Rotation point is the natural time to prune older files: cheap and
        // bounded (we only inspect this directory's contents).
        PruneOlderThanRetention(now);
        return writer;
    }

    private static Stream OpenLogStream(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    private void CloseWriter()
    {
        var writer = _writer;
        _writer = null;
        // The writer owns the stream and closes it even if its final flush fails.
        try { writer?.Dispose(); }
        catch (Exception ex) when (IsFileFailure(ex)) { /* best-effort */ }
    }

    private static bool IsFileFailure(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private void PruneOlderThanRetention(DateTimeOffset now)
    {
        var cutoff = DateOnly.FromDateTime((now - _retention).UtcDateTime);
        try
        {
            foreach (var path in EnumerateLogFiles(_logsDirectory, FileNamePrefix + "*" + FileNameSuffix))
            {
                var name = Path.GetFileName(path);
                if (!TryParseDate(name, out var fileDate)) continue;
                if (fileDate >= cutoff) continue;
                try { File.Delete(path); } catch { /* best-effort cleanup */ }
            }
        }
        catch (Exception ex) when (IsFileFailure(ex)) { /* failed pruning does not invalidate the writer */ }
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

// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;

namespace Foundry.Core.Daemon;

/// <summary>
/// Reads and writes the daemon's discovery file <c>~/.foundry/daemon.json</c>
///. Source-gen JSON, atomic write via temp + rename.
/// </summary>
/// <remarks>
/// <para>
/// Producer is the daemon (after Ready transition). Consumers are the CLI's
/// <c>server status</c> command and any external diagnostic tooling. Stale
/// content (daemon crashed without deleting the file) is tolerated: per
/// the IPC connect attempt is the source of truth, and a stale file
/// is silently ignored when the consumer's connect fails.
/// </para>
/// <para>
/// Atomic-write contract: a partial reader observing the file mid-write must
/// either see the previous version in full or the new version in full, never
/// a truncated mix. We achieve this by writing to <c>daemon.json.tmp</c> in
/// the same directory and renaming over the destination via
/// <see cref="File.Move(string, string, bool)"/>, which on Windows uses
/// <c>MoveFileEx</c> with <c>MOVEFILE_REPLACE_EXISTING</c> (atomic at the NT
/// kernel layer for same-volume moves) and on POSIX is the standard atomic
/// <c>rename(2)</c>.
/// </para>
/// </remarks>
public static class DaemonDiscoveryFile
{
    /// <summary>Suffix appended to the destination filename for the temp write.</summary>
    private const string TempSuffix = ".tmp";

    /// <summary>
    /// Atomically writes <paramref name="info"/> to the well-known discovery
    /// path (<see cref="DaemonPaths.GetDiscoveryFilePath"/>). Creates the
    /// home directory if needed.
    /// </summary>
    public static Task WriteAsync(DaemonDiscoveryInfo info, CancellationToken cancellationToken = default)
        => WriteAsync(DaemonPaths.GetDiscoveryFilePath(), info, cancellationToken);

    /// <summary>
    /// Atomically writes <paramref name="info"/> to <paramref name="path"/>.
    /// Test seam — production callers should use the parameterless overload.
    /// </summary>
    public static async Task WriteAsync(string path, DaemonDiscoveryInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(info);

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Use a unique per-write temp filename so concurrent writers in the
        // same directory don't stomp on each other's intermediate state. We
        // still rename atomically over the destination — one writer wins per
        // rename window, the others' renames either replace it (last-writer
        // wins, which is acceptable for this metadata file) or surface as
        // sharing/access errors that we retry briefly through.
        var tempPath = $"{path}.{Guid.NewGuid():N}{TempSuffix}";

        var bytes = JsonSerializer.SerializeToUtf8Bytes(info, DaemonJsonContext.Default.DaemonDiscoveryInfo);

        await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken).ConfigureAwait(false);

        try
        {
            // Windows occasionally throws UnauthorizedAccessException on
            // File.Move when an antivirus / search-indexer / explorer thumb
            // process briefly has the destination open. File.Replace uses the
            // Win32 ReplaceFile API which tolerates concurrent readers far
            // better, and falls back to File.Move when the destination
            // doesn't exist (Replace requires destination to exist).
            const int maxAttempts = 10;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tempPath, path, overwrite: false);
                    }
                    break;
                }
                catch (UnauthorizedAccessException) when (attempt < maxAttempts)
                {
                    await Task.Delay(15 * attempt, cancellationToken).ConfigureAwait(false);
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    await Task.Delay(15 * attempt, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // Best-effort cleanup of the temp file on rename failure so we
            // don't leave dangling .tmp files behind.
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Reads and parses the well-known discovery file. Returns <c>null</c> if
    /// the file is missing or unparseable (per, stale/corrupt files
    /// are ignored — consumers retry-spawn).
    /// </summary>
    public static Task<DaemonDiscoveryInfo?> TryReadAsync(CancellationToken cancellationToken = default)
        => TryReadAsync(DaemonPaths.GetDiscoveryFilePath(), cancellationToken);

    /// <summary>
    /// Reads and parses <paramref name="path"/>. Test seam.
    /// </summary>
    public static async Task<DaemonDiscoveryInfo?> TryReadAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            // Open with FileShare.ReadWrite | FileShare.Delete so a concurrent
            // writer can still rename a fresh version over us — without these
            // flags the writer's File.Move(overwrite:true) trips
            // UnauthorizedAccessException on Windows. The contract we promise
            // is "read sees a complete-old or complete-new file"; allowing the
            // rename to win mid-read is consistent with that — the writer's
            // file already exists in full at that point.
            byte[] bytes;
            using (var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true))
            {
                using var memory = new MemoryStream(capacity: (int)Math.Min(stream.Length, int.MaxValue));
                await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
                bytes = memory.ToArray();
            }

            if (bytes.Length == 0)
            {
                return null;
            }

            return JsonSerializer.Deserialize(bytes, DaemonJsonContext.Default.DaemonDiscoveryInfo);
        }
        catch (FileNotFoundException)
        {
            // File was deleted between our File.Exists check and the open.
            return null;
        }
        catch (JsonException)
        {
            // Corrupt JSON — treat as missing.
            return null;
        }
        catch (IOException)
        {
            // Concurrent reader during write window or transient I/O blip —
            // treat as missing; the next try-connect will either succeed
            // (daemon is healthy) or trigger a fresh spawn.
            return null;
        }
    }

    /// <summary>
    /// Deletes the well-known discovery file if it exists. Used by daemon
    /// graceful-shutdown and by stale-detection cleanup.
    /// Idempotent — silently no-ops if the file is absent.
    /// </summary>
    public static void Delete() => Delete(DaemonPaths.GetDiscoveryFilePath());

    /// <summary>Deletes <paramref name="path"/>. Test seam.</summary>
    public static void Delete(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        TryDelete(path);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Swallow — caller is in a best-effort cleanup path.
        }
        catch (UnauthorizedAccessException)
        {
            // Same rationale.
        }
    }
}

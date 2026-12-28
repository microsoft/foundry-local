// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Foundry.Core.Errors;
using Foundry.Core.Platform.Process;

namespace Foundry.Core.LocalIndex;

internal static class IndexSources
{
    private const int MaximumFileBytes = 4 * 1024 * 1024;
    private const int MaximumSourceBytes = 32 * 1024 * 1024;
    private const int MaximumFiles = 10000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static Task<SourceScan> ReadAsync(
        string source, bool directory, CancellationToken cancellationToken = default) =>
        ReadAsync(source, directory, new IndexPathFilter(null, null), cancellationToken);

    internal static async Task<SourceScan> ReadAsync(
        string source, bool directory, IndexPathFilter filter, CancellationToken cancellationToken = default)
    {
        EnsureNoLinks(source);
        var candidates = new List<string>();
        var skipped = 0;
        if (directory)
        {
            if (!Directory.Exists(source))
            {
                throw new FoundryException(ErrorCode.FileIoError, $"Source directory '{source}' does not exist.",
                    "Restore the source directory before updating this index.");
            }
            (candidates, skipped) = await CollectAsync(source, filter, cancellationToken).ConfigureAwait(false);
        }
        else if (File.Exists(source))
        {
            if (!Supported(source))
            {
                throw new FoundryException(ErrorCode.InvalidArgument,
                    "The source must be a visible UTF-8 .txt, .md, or .markdown file.");
            }
            await using var ignore = new GitIgnoreSession(Path.GetDirectoryName(source)!);
            var ignored = await ignore.GetIgnoredAsync([source], cancellationToken).ConfigureAwait(false);
            if (ignored.Count == 0 && !Hidden(source) && filter.Matches(Path.GetFileName(source)))
            {
                candidates.Add(source);
            }
            else
            {
                skipped++;
            }
        }

        var root = directory ? source : Path.GetDirectoryName(source)!;
        var files = new List<SourceFile>();
        var totalBytes = 0L;
        foreach (var path in candidates.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoLinks(path);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > MaximumFileBytes)
            {
                throw new FoundryException(ErrorCode.InvalidArgument, $"Source file '{path}' exceeds the 4 MiB limit.");
            }
            totalBytes += stream.Length;
            if (totalBytes > MaximumSourceBytes)
            {
                throw new FoundryException(ErrorCode.InvalidArgument,
                    "The selected source files exceed the 32 MiB total input limit.", "Choose a smaller source directory.");
            }
            var bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            string text;
            try
            {
                text = StrictUtf8.GetString(bytes).TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            }
            catch (DecoderFallbackException ex)
            {
                throw new FoundryException(ErrorCode.InvalidArgument, $"Source file '{path}' is not valid UTF-8.",
                    "Convert the file to UTF-8 before indexing.", ex);
            }
            if (text.Contains('\0', StringComparison.Ordinal))
            {
                throw new FoundryException(ErrorCode.InvalidArgument, $"Source file '{path}' contains binary data.");
            }
            files.Add(new SourceFile(Path.GetRelativePath(root, path),
                Convert.ToHexString(SHA256.HashData(bytes)), text));
        }
        return new SourceScan(files, skipped);
    }

    internal static void EnsureNoLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (Path.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new FoundryException(ErrorCode.InvalidArgument,
                    $"Symbolic links and reparse points cannot be indexed: '{current}'.");
            }
        }
    }

    private static async Task<(List<string> Files, int Skipped)> CollectAsync(
        string root, IndexPathFilter filter, CancellationToken cancellationToken = default)
    {
        var files = new List<string>();
        var skipped = 0;
        var directories = new Stack<string>();
        await using var ignore = new GitIgnoreSession(root);
        directories.Push(root);
        while (directories.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal).ToList();
            var ignored = await ignore.GetIgnoredAsync(entries, cancellationToken).ConfigureAwait(false);
            foreach (var entry in entries)
            {
                var attributes = File.GetAttributes(entry);
                if (ignored.Contains(entry) || Hidden(entry) || (attributes & FileAttributes.ReparsePoint) != 0)
                {
                    skipped++;
                }
                else if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (filter.ExcludesSubtree(Path.GetRelativePath(root, entry)))
                    {
                        skipped++;
                    }
                    else
                    {
                        directories.Push(entry);
                    }
                }
                else if (Supported(entry) && filter.Matches(Path.GetRelativePath(root, entry)))
                {
                    files.Add(entry);
                    if (files.Count > MaximumFiles)
                    {
                        throw new FoundryException(ErrorCode.InvalidArgument,
                            "The source exceeds the 10,000-file limit.", "Choose a smaller source directory.");
                    }
                }
                else
                {
                    skipped++;
                }
            }
        }
        return (files, skipped);
    }

    private static bool Supported(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".md" or ".markdown";

    private static bool Hidden(string path) =>
        Path.GetFileName(path).StartsWith('.') || (File.GetAttributes(path) & FileAttributes.Hidden) != 0;

    private sealed class GitIgnoreSession(string root) : IAsyncDisposable
    {
        private readonly bool _repository = IsRepository(root);
        private readonly char[] _buffer = new char[4096];
        private Process? _process;
        private Task<string>? _error;
        private int _position;
        private int _length;
        private bool _failed;

        internal async Task<HashSet<string>> GetIgnoredAsync(
            List<string> paths, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ignored = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (!_repository || paths.Count == 0)
            {
                return ignored;
            }
            var process = _process ??= Start();
            var output = ReadIgnoredAsync(paths.Count, ignored, cancellationToken);
            try
            {
                foreach (var path in paths)
                {
                    await process.StandardInput.WriteAsync(path.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await process.StandardInput.WriteAsync("\0".AsMemory(), cancellationToken).ConfigureAwait(false);
                }
                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                await output.ConfigureAwait(false);
                return ignored;
            }
            catch
            {
                _failed = true;
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                try
                {
                    await output.ConfigureAwait(false);
                }
                catch
                {
                    // Observe the concurrent reader before disposing its process.
                }
                throw;
            }
        }

        private Process Start()
        {
            var fileName = OperatingSystem.IsWindows() ? "git.exe" : "git";
            string executable;
            try
            {
                executable = DefaultProcessRunner.ResolveExecutable(fileName, Environment.GetEnvironmentVariable("PATH"));
            }
            catch (FileNotFoundException ex)
            {
                throw GitUnavailable(ex);
            }

            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var argument in new[] { "-C", root, "check-ignore", "--no-index", "--stdin", "-z", "--verbose", "--non-matching" })
            {
                start.ArgumentList.Add(argument);
            }
            // Directory batches need replies before stdin closes.
            start.Environment["GIT_FLUSH"] = "1";
            var process = new Process { StartInfo = start };
            try
            {
                process.Start();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                process.Dispose();
                throw GitUnavailable(ex);
            }
            _error = process.StandardError.ReadToEndAsync();
            return process;
        }

        private static FoundryException GitUnavailable(Exception innerException) =>
            new(ErrorCode.FileIoError, "Git is required to honor repository ignore rules.",
                "Install Git and retry indexing this repository.", innerException);

        private async Task ReadIgnoredAsync(
            int count, HashSet<string> ignored, CancellationToken cancellationToken = default)
        {
            for (var i = 0; i < count; i++)
            {
                _ = await ReadFieldAsync(cancellationToken).ConfigureAwait(false);
                _ = await ReadFieldAsync(cancellationToken).ConfigureAwait(false);
                var pattern = await ReadFieldAsync(cancellationToken).ConfigureAwait(false);
                var path = await ReadFieldAsync(cancellationToken).ConfigureAwait(false);
                if (pattern.Length > 0 && pattern[0] != '!')
                {
                    ignored.Add(path);
                }
            }
        }

        private async Task<string> ReadFieldAsync(CancellationToken cancellationToken = default)
        {
            var field = new StringBuilder();
            while (true)
            {
                if (_position == _length)
                {
                    _position = 0;
                    _length = await _process!.StandardOutput.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (_length == 0)
                    {
                        var error = await _error!.ConfigureAwait(false);
                        throw new FoundryException(ErrorCode.FileIoError,
                            $"Could not evaluate Git ignore rules: {error.Trim()}");
                    }
                }
                var end = Array.IndexOf(_buffer, '\0', _position, _length - _position);
                var length = (end < 0 ? _length : end) - _position;
                field.Append(_buffer, _position, length);
                _position += length;
                if (end >= 0)
                {
                    _position++;
                    return field.ToString();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_process is not null)
            {
                using var process = _process;
                if (!process.HasExited)
                {
                    process.StandardInput.Close();
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                var error = await _error!.ConfigureAwait(false);
                if (!_failed && process.ExitCode is not (0 or 1))
                {
                    throw new FoundryException(ErrorCode.FileIoError,
                        $"Could not evaluate Git ignore rules: {error.Trim()}");
                }
            }
        }

        private static bool IsRepository(string root)
        {
            for (var current = root; current is not null; current = Path.GetDirectoryName(current))
            {
                if (Path.Exists(Path.Combine(current, ".git")))
                {
                    return true;
                }
            }
            return false;
        }
    }
}

internal sealed record SourceFile(string Path, string Hash, string Text);
internal sealed record SourceScan(IReadOnlyList<SourceFile> Files, int SkippedFiles);

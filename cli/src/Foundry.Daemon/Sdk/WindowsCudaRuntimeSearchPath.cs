// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Sdk;

internal sealed partial class WindowsCudaRuntimeSearchPath : IDisposable
{
    private static readonly string[] RuntimeLibraries =
    [
        "cudart64_12.dll", "cudart64_13.dll",
        "cublas64_12.dll", "cublas64_13.dll",
        "cublasLt64_12.dll", "cublasLt64_13.dll",
        "cudnn64_9.dll",
    ];

    private readonly List<nint> _cookies = [];
    private readonly ILogger _logger;

    private WindowsCudaRuntimeSearchPath(ILogger logger) => _logger = logger;

    public static WindowsCudaRuntimeSearchPath Create(ILogger logger)
    {
        var searchPath = new WindowsCudaRuntimeSearchPath(logger);
        if (OperatingSystem.IsWindows())
        {
            // The SDK's GenAI CUDA bridge uses LOAD_LIBRARY_SEARCH_DEFAULT_DIRS,
            // which excludes PATH unless the application registers its runtime directories.
            foreach (var directory in FindRuntimeDirectories(Environment.GetEnvironmentVariable("PATH")))
            {
                var cookie = AddDllDirectory(directory);
                if (cookie == 0)
                {
                    logger.LogWarning(
                        "Could not register external CUDA runtime directory {Directory} (Windows error {Error}).",
                        directory, Marshal.GetLastPInvokeError());
                    continue;
                }
                searchPath._cookies.Add(cookie);
            }
        }
        return searchPath;
    }

    internal static IReadOnlyList<string> FindRuntimeDirectories(string? path)
    {
        var directories = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory) ||
                !RuntimeLibraries.Any(library => File.Exists(Path.Combine(directory, library))))
            {
                continue;
            }

            directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (seen.Add(directory))
            {
                directories.Add(directory);
            }
        }
        return directories;
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var cookie in _cookies)
            {
                if (!RemoveDllDirectory(cookie))
                {
                    _logger.LogWarning(
                        "Could not remove a CUDA runtime DLL search directory (Windows error {Error}).",
                        Marshal.GetLastPInvokeError());
                }
            }
        }
        _cookies.Clear();
    }

    [LibraryImport("kernel32.dll", EntryPoint = "AddDllDirectory", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint AddDllDirectory(string newDirectory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveDllDirectory(nint cookie);
}

// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform;

/// <summary>
/// OS-specific behaviour the CLI needs in a portable, testable shape: clipboard,
/// CPU/GPU/memory/disk info, and shell-out side effects (browser, file explorer).
///
/// <para>
/// One concrete implementation per supported OS is selected at composition time by
/// <see cref="PlatformServiceFactory"/>; the DI container only ever sees a single
/// concrete type per process so the AOT trimmer can fully resolve the graph.
/// </para>
///
/// <para>
/// Implementations route every shell-out through <see cref="Process.IProcessRunner"/>
/// (and Linux additionally through <see cref="Process.IFileSystemReader"/>) so unit
/// tests can drive the platform code on the host OS regardless of which target it is
/// modelling.
/// </para>
/// </summary>
public interface IPlatformService
{
    /// <summary>Friendly platform name — <c>"Windows"</c>, <c>"macOS"</c>, or <c>"Linux"</c>.</summary>
    string PlatformName { get; }

    /// <summary>
    /// Copies <paramref name="text"/> to the system clipboard via the platform's native
    /// clipboard helper (<c>clip.exe</c>, <c>pbcopy</c>, or <c>xclip</c>/<c>xsel</c>/<c>wl-copy</c>).
    /// Throws <see cref="PlatformNotSupportedException"/> when no helper is available.
    /// </summary>
    void CopyToClipboard(string text);

    /// <summary>
    /// Reads text from the system clipboard. Returns null when the clipboard does
    /// not contain a text format, and may return an empty string when that text is
    /// empty or a platform clipboard helper produces empty output;
    /// throws <see cref="PlatformNotSupportedException"/> when clipboard access is unavailable.
    /// </summary>
    string? ReadClipboardText() =>
        throw new PlatformNotSupportedException("Clipboard text reading is unavailable on this platform.");

    /// <summary>Returns information about the host CPU.</summary>
    CpuInfo GetCpuInfo();

    /// <summary>Returns information about all GPU adapters on the host.</summary>
    GpuInfo GetGpuInfo();

    /// <summary>
    /// Returns information about all NPU (neural processing unit) devices on the host.
    /// NPUs are separate from GPUs and are not enumerated by display-adapter APIs —
    /// e.g. the Qualcomm Hexagon NPU on Snapdragon X, Intel AI Boost on Core Ultra,
    /// and AMD XDNA on Ryzen AI. Returns an empty list when no NPU is detected,
    /// when the host platform has no NPU detection implemented, or when no SDK
    /// execution provider can target the on-board NPU.
    /// </summary>
    NpuInfo GetNpuInfo();

    /// <summary>Returns a coarse system memory snapshot from the host OS.</summary>
    MemoryInfo GetMemoryInfo();

    /// <summary>
    /// Disk-space snapshot for the volume hosting <paramref name="path"/>. Pass the
    /// model-cache directory (or any path of interest); the implementation resolves
    /// the volume root via <see cref="System.IO.Path.GetPathRoot(string)"/> and falls
    /// back to the OS default volume when the root cannot be determined.
    /// </summary>
    DiskInfo GetDiskInfo(string path);

    /// <summary>
    /// Opens <paramref name="url"/> in the user's default browser. Fire-and-forget;
    /// does not throw if the browser is slow to launch.
    /// </summary>
    void OpenBrowser(string url);

    /// <summary>
    /// Reveals <paramref name="path"/> in the platform file explorer (Explorer / Finder /
    /// the system XDG file manager).
    /// </summary>
    void OpenFileExplorer(string path);
}

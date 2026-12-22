// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Services;

namespace Foundry.Core.Versioning;

/// <summary>
/// AOT-safe component versions resolved for this release payload.
/// </summary>
public static class ComponentVersionManifest
{
    public static readonly string CliVersion = new VersionService(typeof(ComponentVersionManifest).Assembly).GetVersion();
    public static readonly string DaemonVersion = CliVersion;
#if FOUNDRY_CHECKOUT_SDK
    public const string SdkPackageVersion = "checkout";
    public const string RuntimePackageVersion = "checkout";
    public const string OrtPackageVersion = "checkout";
    public const string OrtGenAiPackageVersion = "checkout";
#else
    public const string SdkPackageVersion = "2.5.0";
    public const string RuntimePackageVersion = "2.5.0";
    public const string OrtPackageVersion = "1.32.0";
    public const string OrtGenAiPackageVersion = "0.20.0";
#endif
    public const int ProtocolVersionNumber = ProtocolVersion.Current;
    public const string? NativeRuntimeVersion = null;
    public const string? NativeOrtVersion = null;

    // Legacy aliases retained for compatibility with existing call sites.
    public static readonly string CliPackage = CliVersion;
    public const string FoundryLocalSdkPackage = SdkPackageVersion;
    public const string FoundryLocalRuntimePackage = RuntimePackageVersion;
    public const string? FoundryLocalRuntimeNative = NativeRuntimeVersion;
    public const string OrtPackage = OrtPackageVersion;
    public const string? OrtNative = NativeOrtVersion;
    public const string OrtGenAiPackage = OrtGenAiPackageVersion;
    public const string? OrtGenAiNative = null;

    public static readonly string BundleIdentity =
        "cli=" + CliVersion +
        ";daemon=" + DaemonVersion +
        ";protocol=" + ProtocolVersionNumber +
        ";sdk-package=" + SdkPackageVersion +
        ";runtime-package=" + RuntimePackageVersion +
        ";ort-package=" + OrtPackageVersion +
        ";ort-genai-package=" + OrtGenAiPackageVersion;
}

namespace Foundry.Cli.Commands.Diagnostics;

using Foundry.Core.Versioning;

internal static class BundledRuntimeVersions
{
    public static string Cli => ComponentVersionManifest.CliVersion;
    public static string Daemon => ComponentVersionManifest.DaemonVersion;
    public const int Protocol = ComponentVersionManifest.ProtocolVersionNumber;
    public const string SdkPackage = ComponentVersionManifest.SdkPackageVersion;
    public const string RuntimePackage = ComponentVersionManifest.RuntimePackageVersion;
    public const string OrtPackage = ComponentVersionManifest.OrtPackageVersion;
    public const string OrtGenAiPackage = ComponentVersionManifest.OrtGenAiPackageVersion;
    public static string? NativeRuntime => ComponentVersionManifest.NativeRuntimeVersion;
    public static string? NativeOrt => ComponentVersionManifest.NativeOrtVersion;

    // Legacy aliases kept for compatibility fields.
    public const string FoundryLocalSdk = SdkPackage;
    public const string FoundryLocalRuntime = RuntimePackage;
    public const string FoundryLocalCore = RuntimePackage;
    public const string Ort = OrtPackage;
    public const string OrtGenAi = OrtGenAiPackage;
}

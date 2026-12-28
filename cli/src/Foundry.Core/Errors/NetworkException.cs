// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Network-class failure — DNS, socket, generic connectivity, or SSL/TLS negotiation
/// (when constructed with <see cref="ErrorCode.SslError"/>). Exit code 5.
/// </summary>
public sealed class NetworkException : FoundryException
{
    public NetworkException(
        string message,
        string? hint = null,
        ErrorCode errorCode = ErrorCode.NetworkError,
        Exception? innerException = null)
        : base(
            EnsureNetworkClass(errorCode),
            message,
            hint ?? DefaultHint(errorCode),
            innerException)
    {
    }

    private static ErrorCode EnsureNetworkClass(ErrorCode code) => code switch
    {
        ErrorCode.NetworkError or ErrorCode.SslError => code,
        _ => throw new ArgumentOutOfRangeException(nameof(code),
            $"NetworkException only supports NetworkError or SslError, got {code}."),
    };

    private static string DefaultHint(ErrorCode code) => code switch
    {
        ErrorCode.SslError => "Check VPN settings, or set HTTPS_PROXY.",
        _ => "Check internet connection. Run 'foundry status' for diagnostics.",
    };
}

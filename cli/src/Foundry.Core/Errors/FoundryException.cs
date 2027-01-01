// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Base type for every classified, user-facing CLI error.
/// Carries a stable <see cref="ErrorCode"/>, an optional actionable <see cref="Hint"/>,
/// and the process <see cref="ExitCode"/> the centralized error handler will return.
/// </summary>
/// <remarks>
/// <para>
/// All public surface area is plain CLR types — no SDK or 3rd-party DTOs leak
/// through. The <see cref="ErrorClassifier"/> is the only place SDK
/// exception types are referenced; it wraps them into instances of this hierarchy.
/// </para>
/// <para>
/// Derived types should call the protected constructor with their fixed
/// <see cref="ErrorCode"/> and a sensible default hint, while still allowing the
/// caller to override the hint when context provides a better suggestion.
/// </para>
/// </remarks>
public class FoundryException : Exception
{
    /// <summary>Stable category for routing/rendering.</summary>
    public ErrorCode ErrorCode { get; }

    /// <summary>
    /// Actionable next step for the user. Rendered on the "Hint:" line.
    /// May be <c>null</c> when no useful suggestion exists.
    /// </summary>
    public string? Hint { get; }

    /// <summary>Process exit code.</summary>
    public int ExitCode { get; }

    /// <summary>
    /// Construct a fully-specified <see cref="FoundryException"/>. Most callers
    /// should prefer a derived type; this constructor exists for the catch-all
    /// "internal error" path in <see cref="ErrorClassifier"/>.
    /// </summary>
    public FoundryException(
        ErrorCode errorCode,
        string message,
        string? hint = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        Hint = hint;
        ExitCode = errorCode.ToExitCode();
    }
}

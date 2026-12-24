// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Lifecycle;

/// <summary>
/// Diagnostic record captured when <c>DaemonStartup</c> transitions the state
/// machine to <see cref="DaemonState.Failed"/>. Retained on the state machine
/// for replay to late <c>daemon.startup.subscribe</c> subscribers.
/// </summary>
/// <param name="Step">Short identifier of the startup step that failed
/// (e.g. <c>"ipc.bind"</c>, <c>"sdk.create"</c>, <c>"sdk.eps"</c>,
/// <c>"sdk.web-service"</c>, <c>"discovery.write"</c>).</param>
/// <param name="Message">User-safe error message (the exception's <see cref="System.Exception.Message"/>).</param>
/// <param name="ExceptionType">Fully-qualified exception type name; useful in support bundles.</param>
/// <param name="StackTrace">Optional stack trace; omitted when the failure is a wrapped expected error.</param>
public sealed record StartupFailure(
    string Step,
    string Message,
    string ExceptionType,
    string? StackTrace);

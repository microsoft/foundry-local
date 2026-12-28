// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary><c>/exit</c> (alias <c>/quit</c>) — clean exit from the transcribe session.</summary>
internal sealed class ExitSlashCommand : ITranscribeSlashCommand
{
    public string Name => "exit";
    public IReadOnlyList<string> Aliases => new[] { "quit" };
    public string Description => "Leave the transcribe session.";

    public Task<TranscribeSlashResult> ExecuteAsync(
        TranscribeSessionContext context,
        string argument,
        CancellationToken cancellationToken) =>
        Task.FromResult(TranscribeSlashResult.Exit);
}

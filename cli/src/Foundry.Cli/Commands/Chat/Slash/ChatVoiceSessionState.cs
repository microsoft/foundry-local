// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Models;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat.Slash;

public interface IChatVoiceInputSession
{
    bool Enabled { get; }

    void Disable();

    Task<string?> ReadInputAsync(CancellationToken cancellationToken);
}

public sealed class ChatVoiceSessionState : IChatVoiceInputSession
{
    private readonly IModelCatalogService _catalog;
    private readonly IPromptService _prompts;
    private readonly OutputMode _outputMode;
    private readonly Func<ModelDetail, CancellationToken, Task> _ensureLoadedAsync;
    private readonly DictateOnceService _dictation;

    internal ChatVoiceSessionState(
        IModelCatalogService catalog,
        IPromptService prompts,
        OutputMode outputMode,
        Func<ModelDetail, CancellationToken, Task> ensureLoadedAsync,
        DictateOnceService dictation)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(ensureLoadedAsync);
        ArgumentNullException.ThrowIfNull(dictation);
        _catalog = catalog;
        _prompts = prompts;
        _outputMode = outputMode;
        _ensureLoadedAsync = ensureLoadedAsync;
        _dictation = dictation;
    }

    public ModelDetail? SpeechModel { get; private set; }

    public string? Language { get; private set; }

    public bool Enabled { get; private set; }

    public async Task<ModelDetail> PickSpeechModelAsync(CancellationToken cancellationToken)
    {
        var selected = await ModelCommandTree.PickVariantAsync(
            _catalog,
            _prompts,
            "Select a speech model for voice prompts:",
            cancellationToken,
            filter: v => v.Type == ModelType.Speech).ConfigureAwait(false);

        return await SetSpeechModelAsync(selected, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ModelDetail> SetSpeechModelAsync(string requested, CancellationToken cancellationToken)
    {
        var detail = await ModelResolution.ResolveOrSuggestAsync(
            _catalog, _prompts, _outputMode, requested, cancellationToken).ConfigureAwait(false);
        NonSpeechModelGuard.GuardTranscribeTarget(detail);

        await _ensureLoadedAsync(detail, cancellationToken).ConfigureAwait(false);
        SpeechModel = detail;
        return detail;
    }

    public void SetLanguage(string? language) =>
        Language = string.IsNullOrWhiteSpace(language) ? null : language.Trim();

    public async Task<ModelDetail> EnableAsync(CancellationToken cancellationToken)
    {
        var model = SpeechModel ?? await PickSpeechModelAsync(cancellationToken).ConfigureAwait(false);
        Enabled = true;
        return model;
    }

    public void Disable() => Enabled = false;

    public async Task<string> RecordAsync(CancellationToken cancellationToken)
    {
        var model = SpeechModel ?? await PickSpeechModelAsync(cancellationToken).ConfigureAwait(false);
        return await _dictation.RecordAsync(model, Language, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> ReadInputAsync(CancellationToken cancellationToken)
    {
        var model = SpeechModel ?? await PickSpeechModelAsync(cancellationToken).ConfigureAwait(false);
        return await _dictation.ReadVoiceModeInputAsync(model, Language, cancellationToken).ConfigureAwait(false);
    }
}

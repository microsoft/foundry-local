// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Cli.Commands.Chat.Slash;

internal sealed class VoiceSlashCommand : IChatSlashCommand
{
    private readonly ChatVoiceSessionState _voice;

    public VoiceSlashCommand(ChatVoiceSessionState voice)
    {
        ArgumentNullException.ThrowIfNull(voice);
        _voice = voice;
    }

    public string Name => "voice";

    public string Usage => "/voice [on|off|status|help|model [<speech-model>]|language <code|auto>]";

    public IReadOnlyList<string> Aliases => Array.Empty<string>();

    public string Description => "Speak a prompt with press-and-hold Space.";

    public async Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var trimmed = argument.Trim();
        var (subcommand, rest) = Split(trimmed);

        try
        {
            if (subcommand.Length == 0)
            {
                await EnableAndAnnounceAsync(context, cancellationToken).ConfigureAwait(false);
                return SlashResult.Continue;
            }

            switch (subcommand.ToLowerInvariant())
            {
                case "on":
                    await EnableAndAnnounceAsync(context, cancellationToken).ConfigureAwait(false);
                    return SlashResult.Continue;

                case "off":
                    _voice.Disable();
                    context.Renderer.RenderInfo("Voice mode off. Space now types normally.");
                    return SlashResult.Continue;

                case "model":
                    if (string.IsNullOrWhiteSpace(rest))
                    {
                        var picked = await _voice.PickSpeechModelAsync(cancellationToken).ConfigureAwait(false);
                        context.Renderer.RenderInfo($"Voice model set to {picked.Alias}.");
                        return SlashResult.Continue;
                    }

                    var model = await _voice.SetSpeechModelAsync(rest, cancellationToken).ConfigureAwait(false);
                    context.Renderer.RenderInfo($"Voice model set to {model.Alias}.");
                    return SlashResult.Continue;

                case "language":
                    if (string.IsNullOrWhiteSpace(rest))
                    {
                        context.Renderer.RenderError(new FoundryException(
                            ErrorCode.InvalidArgument,
                            "Usage: /voice language <code|auto>",
                            hint: "Use '/voice language auto' to clear the language hint."));
                        return SlashResult.Continue;
                    }

                    _voice.SetLanguage(IsAutoLanguage(rest) ? null : rest);
                    context.Renderer.RenderInfo(_voice.Language is null
                        ? "Voice language hint cleared."
                        : $"Voice language set to {_voice.Language}.");
                    return SlashResult.Continue;

                case "status":
                    context.Renderer.RenderInfo(
                        $"Voice mode: {(_voice.Enabled ? "on" : "off")}; model: {_voice.SpeechModel?.Alias ?? "(not set)"}; language: {_voice.Language ?? "auto"}.");
                    return SlashResult.Continue;

                case "help":
                    RenderHelp(context);
                    return SlashResult.Continue;

                case "add":
                    context.Renderer.RenderError(new FoundryException(
                        ErrorCode.InvalidArgument,
                        "Audio file input is not supported in chat voice commands.",
                        hint: "Use 'foundry transcribe' to transcribe audio files."));
                    return SlashResult.Continue;

                default:
                    context.Renderer.RenderError(new FoundryException(
                        ErrorCode.InvalidArgument,
                        $"Unknown /voice command '{subcommand}'.",
                        hint: "Use '/voice help' for available voice commands."));
                    return SlashResult.Continue;
            }
        }
        catch (FoundryException ex)
        {
            context.Renderer.RenderError(ex);
            return SlashResult.Continue;
        }
    }

    private static (string Subcommand, string Remainder) Split(string value)
    {
        if (value.Length == 0)
        {
            return (string.Empty, string.Empty);
        }

        var space = value.IndexOf(' ');
        return space < 0
            ? (value, string.Empty)
            : (value[..space], value[(space + 1)..].TrimStart());
    }

    private static bool IsAutoLanguage(string value) =>
        IsAutoLanguageValue(value.Trim());

    private static bool IsAutoLanguageValue(string value) =>
        string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "default", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "none", StringComparison.OrdinalIgnoreCase);

    private async Task EnableAndAnnounceAsync(ChatSessionContext context, CancellationToken cancellationToken)
    {
        var enabledModel = await _voice.EnableAsync(cancellationToken).ConfigureAwait(false);
        context.Renderer.RenderInfo($"Voice mode on. Hold Space at an empty prompt to speak with {enabledModel.Alias}; edit the transcript and press Enter when ready. Type /voice off to return to normal typing.");
    }

    private static void RenderHelp(ChatSessionContext context)
    {
        var rows = new[]
        {
            new HelpRow("/voice", "Enable voice mode so Space at an empty prompt starts recording."),
            new HelpRow("/voice on", "Enable voice mode so dictated text can be edited before Enter submits."),
            new HelpRow("/voice off", "Disable voice mode so Space types normally."),
            new HelpRow("/voice model [speech-model]", "Choose a speech model, or set one by alias, model id, or variant id."),
            new HelpRow("/voice language <code|auto>", "Set or clear the transcription language hint."),
            new HelpRow("/voice status", "Show current voice settings."),
            new HelpRow("/voice help", "Show voice command help."),
        };
        var columns = new[]
        {
            new Foundry.Core.Output.TableColumn<HelpRow>("Command", static r => r.Command),
            new Foundry.Core.Output.TableColumn<HelpRow>("Description", static r => r.Description),
        };

        context.Renderer.RenderTable(rows, columns);
    }

    private sealed record HelpRow(string Command, string Description);
}

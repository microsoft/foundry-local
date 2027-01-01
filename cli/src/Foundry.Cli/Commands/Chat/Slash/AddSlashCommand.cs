// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/add &lt;file&gt;</c> — appends the contents of a text file as a new
/// user message. Binary files are rejected with a friendly error so users
/// don't accidentally inject thousands of garbage characters into the
/// model's context window.
/// </summary>
internal sealed class AddSlashCommand : IChatSlashCommand
{
    // 1 MB cap. Larger files almost certainly blow the model's context
    // window; we reject up-front so the failure is local and explicit.
    private const int MaxFileBytes = 1 * 1024 * 1024;

    private readonly Func<string, byte[]> _readAllBytes;
    private readonly Func<string, bool> _exists;

    public AddSlashCommand()
        : this(File.ReadAllBytes, File.Exists)
    {
    }

    /// <summary>Test constructor — accepts file-system stubs.</summary>
    public AddSlashCommand(Func<string, byte[]> readAllBytes, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(readAllBytes);
        ArgumentNullException.ThrowIfNull(exists);
        _readAllBytes = readAllBytes;
        _exists = exists;
    }

    public string Name => "add";
    public string Usage => "/add <file>";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Append the contents of <file> as a user message.";

    public Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(argument))
        {
            context.Renderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                "Usage: /add <file>",
                hint: "Pass a path to a text file (e.g. /add notes.md)."));
            return Task.FromResult(SlashResult.Continue);
        }

        // Strip surrounding quotes — paste-from-Explorer paths often arrive
        // double-quoted on Windows.
        var path = argument.Trim().Trim('"');

        if (!_exists(path))
        {
            context.Renderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                $"File not found: {path}"));
            return Task.FromResult(SlashResult.Continue);
        }

        byte[] bytes;
        try
        {
            bytes = _readAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.Renderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                $"Could not read '{path}': {ex.Message}"));
            return Task.FromResult(SlashResult.Continue);
        }

        if (bytes.Length > MaxFileBytes)
        {
            context.Renderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                $"File '{path}' is larger than 1 MB and was rejected.",
                hint: "Trim the file or paste the relevant section directly."));
            return Task.FromResult(SlashResult.Continue);
        }

        if (LooksBinary(bytes))
        {
            context.Renderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                $"File '{path}' looks binary and was rejected.",
                hint: "Only text files can be added to a chat conversation."));
            return Task.FromResult(SlashResult.Continue);
        }

        var text = System.Text.Encoding.UTF8.GetString(bytes);
        var fileName = Path.GetFileName(path);
        var wrapped =
            $"--- Contents of {fileName} ---{Environment.NewLine}{text}{Environment.NewLine}--- End of {fileName} ---";

        context.Conversation.AddTurn(ChatRole.User, wrapped);
        context.Renderer.RenderSuccess($"Added '{fileName}' to the conversation.");
        return Task.FromResult(SlashResult.Continue);
    }

    /// <summary>
    /// Cheap heuristic: NUL bytes in the first 4 KB ≈ binary. Tabs / CR / LF
    /// are explicitly allowed so source files and CRLF-terminated text don't
    /// trip the check.
    /// </summary>
    internal static bool LooksBinary(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var span = bytes.AsSpan(0, Math.Min(bytes.Length, 4096));
        foreach (var b in span)
        {
            if (b == 0)
            {
                return true;
            }
        }

        return false;
    }
}

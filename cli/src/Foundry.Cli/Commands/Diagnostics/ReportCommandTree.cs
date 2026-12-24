// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using Foundry.Cli.Cli;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Commands.Diagnostics;

internal static class ReportCommandTree
{
    private const string IssueBaseUrl = RepositoryInfo.NewIssueUrl;

    public static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var command = new Command("report", "Preview diagnostics for a public GitHub issue");
        var copyOption = new Option<bool>("--copy") { Description = "Copy the report to the clipboard." };
        var openOption = new Option<bool>("--open") { Description = "Open GitHub without attaching the report." };
        command.Add(copyOption);
        command.Add(openOption);
        command.SetAction((parseResult, ct) => RunAsync(
            parseResult.GetValue(Program.OutputOption), parseResult.GetValue(copyOption),
            parseResult.GetValue(openOption), serviceFactory, ct));
        return command;
    }

    private static async Task<int> RunAsync(
        OutputMode outputMode,
        bool copy,
        bool open,
        Func<OutputMode, ServiceProvider> serviceFactory,
        CancellationToken cancellationToken)
    {
        await using var sp = serviceFactory(outputMode);
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        var platform = sp.GetRequiredService<IPlatformService>();

        var diagnostics = await DiagnosticsCollector.CollectAsync(sp, cancellationToken).ConfigureAwait(false);
        var body = DiagnosticsFormatting.ToIssueBody(diagnostics);
        if (copy)
        {
            try
            {
                platform.CopyToClipboard(body);
            }
            catch (PlatformNotSupportedException ex)
            {
                throw ClipboardErrors.Unavailable(ex);
            }
        }

        if (open)
        {
            platform.OpenBrowser(IssueBaseUrl);
        }

        var message = copy ? "Report copied to the clipboard. Review it before sharing." : "Review this report before sharing.";
        if (open)
        {
            message += " Opened GitHub without attaching diagnostics.";
        }

        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(
                new ReportCommandResponse
                {
                    Success = true,
                    Message = message,
                    Body = body,
                    OpenedBrowser = open,
                    CopiedToClipboard = copy,
                    Url = open ? IssueBaseUrl : null,
                },
                DiagnosticsJsonContext.Default.ReportCommandResponse);
        }
        else
        {
            renderer.RenderInfo($"{message}{Environment.NewLine}{Environment.NewLine}{body}");
        }

        return 0;
    }
}

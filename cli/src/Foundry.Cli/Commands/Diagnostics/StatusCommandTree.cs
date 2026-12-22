// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Commands.Diagnostics;

internal static class StatusCommandTree
{
    public static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var command = new Command("status", "Show system, service, model, and connectivity diagnostics");
        var copyOption = new Option<bool>("--copy", "--clipboard")
        {
            Description = "Copy diagnostics to the clipboard as Markdown.",
        };
        command.Add(copyOption);
        command.SetAction((parseResult, ct) => RunAsync(parseResult, serviceFactory, copyOption, ct));
        return command;
    }

    internal static async Task<int> RunAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Option<bool> copyOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var copy = parseResult.GetValue(copyOption);

        await using var sp = serviceFactory(outputMode);
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        var report = await DiagnosticsCollector.CollectAsync(sp, cancellationToken).ConfigureAwait(false);

        if (copy)
        {
            try
            {
                sp.GetRequiredService<IPlatformService>().CopyToClipboard(DiagnosticsFormatting.ToMarkdown(report));
            }
            catch (PlatformNotSupportedException ex)
            {
                throw ClipboardErrors.Unavailable(ex);
            }
            report = report with { CopiedToClipboard = true };
            if (outputMode != OutputMode.Json)
            {
                renderer.RenderSuccess("Diagnostics copied to clipboard.");
            }
        }

        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(report, DiagnosticsJsonContext.Default.DiagnosticsReport);
            return 0;
        }

        renderer.RenderTable(DiagnosticsFormatting.ToTableRows(report), DiagnosticsFormatting.TableColumns);
        return 0;
    }
}

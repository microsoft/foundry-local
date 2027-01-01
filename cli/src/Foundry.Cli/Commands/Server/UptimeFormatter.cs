// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text;

namespace Foundry.Cli.Commands.Server;

/// <summary>
/// Renders a <see cref="TimeSpan"/> as <c>"Xd Xh Xm Xs"</c>, omitting leading
/// zero components but always keeping at least the seconds slot. Used by
/// <c>foundry server status</c>.
/// </summary>
internal static class UptimeFormatter
{
    public static string Format(TimeSpan uptime)
    {
        // Negative or zero — surface "0s" rather than something like "-1s"
        // when a slightly stale clock makes "now - startedAt" go negative.
        if (uptime <= TimeSpan.Zero)
        {
            return "0s";
        }

        var sb = new StringBuilder(16);
        var days = (int)uptime.TotalDays;
        var hours = uptime.Hours;
        var minutes = uptime.Minutes;
        var seconds = uptime.Seconds;

        var emitted = false;
        if (days > 0)
        {
            sb.Append(days.ToString(CultureInfo.InvariantCulture)).Append('d');
            emitted = true;
        }
        if (emitted || hours > 0)
        {
            if (emitted) sb.Append(' ');
            sb.Append(hours.ToString(CultureInfo.InvariantCulture)).Append('h');
            emitted = true;
        }
        if (emitted || minutes > 0)
        {
            if (emitted) sb.Append(' ');
            sb.Append(minutes.ToString(CultureInfo.InvariantCulture)).Append('m');
            emitted = true;
        }
        if (emitted) sb.Append(' ');
        sb.Append(seconds.ToString(CultureInfo.InvariantCulture)).Append('s');
        return sb.ToString();
    }
}

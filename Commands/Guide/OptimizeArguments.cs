using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Coflnet.Sky.Commands.MC;

/// <summary>Parsed arguments of <c>/cofl op</c>: <c>verb kind [item id...] [duration]</c>.</summary>
public record OptimizeArguments(string Verb, string Kind, string ItemId, string Duration)
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromDays(90);
    private static readonly Regex DurationPattern = new(@"^(\d+)(m|min|h|d)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Item ids are the rest of the line, they may contain spaces ("active_task:Mithril Mining").
    /// Only <c>snooze</c> ends with a duration.
    /// </summary>
    public static OptimizeArguments Parse(string input)
    {
        var parts = (input ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var verb = parts.FirstOrDefault()?.ToLowerInvariant() ?? "";
        var kind = parts.ElementAtOrDefault(1) ?? "";
        var rest = parts.Skip(2).ToList();
        var duration = "";
        if (verb == "snooze" && rest.Count > 0)
        {
            duration = rest[^1];
            rest.RemoveAt(rest.Count - 1);
        }
        return new OptimizeArguments(verb, kind, string.Join(' ', rest), duration);
    }

    /// <summary>"30m", "2h", "1d" or bare minutes; null when it is not a duration or longer than 90 days.</summary>
    public static TimeSpan? ParseDuration(string text)
    {
        var match = DurationPattern.Match(text ?? "");
        if (!match.Success || !long.TryParse(match.Groups[1].Value, out var amount) || amount <= 0)
            return null;
        var unit = match.Groups[2].Value.ToLowerInvariant();
        var minutes = unit switch { "h" => amount * 60d, "d" => amount * 1440d, _ => amount };
        var span = TimeSpan.FromMinutes(Math.Min(minutes, MaxDuration.TotalMinutes + 1));
        return span > MaxDuration ? null : span;
    }
}

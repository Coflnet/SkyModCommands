using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Coflnet.Sky.Commands.Shared.Goals;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.PlayerState.Client.Model;
using Newtonsoft.Json;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>Turns a <see cref="FocusSnapshot"/> into the five line advisor display for HUD slot 3.</summary>
public static class GuideDisplayRenderer
{
    public const int DisplayId = 3;
    public const int Ttl = 600;
    public const int SkipMinutes = 30;
    public const string SnoozeDuration = "2h";
    public const string DetailCommand = "/cofl op";
    public const string IdleText = "§7Nothing worth doing right now";
    public const string NoCommandHover = "Moves on by itself once the game shows it is done";
    public const string RowHover = "Click for skip, snooze and more";
    private const string RangeSeparator = "–";

    private static readonly Regex SafeId = new(@"^[A-Za-z0-9_:.\- ]+$", RegexOptions.Compiled);

    /// <summary>
    /// Kind and id end up inside chat commands, so only plain characters may be used. A recommendation with
    /// anything else is shown without click targets instead of sending a command the player did not mean.
    /// </summary>
    public static bool IsSafeTarget(Recommendation recommendation)
        => recommendation != null && IsSafeId(recommendation.Kind) && IsSafeId(recommendation.Id);

    public static bool IsSafeId(string id) => SafeId.IsMatch(id ?? "");

    private const int MaxClickLength = 256;

    /// <summary>A command from the server is only clickable when it is a single line chat command of sane length.</summary>
    public static string SafeClick(string command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > MaxClickLength || !command.StartsWith('/'))
            return null;
        return command.Contains('\n') || command.Contains('\r') ? null : command;
    }

    public static string FocusCommand(string kind, string id) => $"{DetailCommand} focus {kind} {id}";
    public static string SkipCommand(string kind, string id) => $"{DetailCommand} skip {kind} {id}";
    public static string SnoozeCommand(string kind, string id) => $"{DetailCommand} snooze {kind} {id} {SnoozeDuration}";
    public static string MoreCommand(string kind, string id) => $"{DetailCommand} more {kind} {id}";

    public static InfoDisplayDto Render(FocusSnapshot snapshot, Func<double, string> formatPrice)
    {
        var display = new InfoDisplayDto { Id = DisplayId, Ttl = Ttl, Title = "§6§lAdvisor" };
        var focus = snapshot?.Focus;
        if (focus == null || snapshot.Status != "ok")
        {
            display.Lines.Add(IdleLine(snapshot));
            return display;
        }
        display.Lines.Add(TitleLine(focus, snapshot.Pinned, formatPrice));
        display.Lines.Add(NowLine(focus));
        AddIfNotNull(display.Lines, ThenLine(focus));
        AddIfNotNull(display.Lines, NextTaskLine(snapshot.Queue?.FirstOrDefault(), formatPrice));
        AddIfNotNull(display.Lines, IsSafeTarget(focus) ? ControlRow(focus) : null);
        return display;
    }

    /// <summary>Short text for the "Advisor:" line of the goal view.</summary>
    public static string Summary(FocusSnapshot snapshot, Func<double, string> formatPrice)
    {
        if (snapshot?.Focus == null || snapshot.Status != "ok")
            return "nothing right now";
        var value = ValueText(snapshot.Focus, formatPrice);
        return value == null ? snapshot.Focus.Title : $"{snapshot.Focus.Title} {value}";
    }

    public static string Hash(InfoDisplayDto display) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(display))));

    internal static ChatPartDto IdleLine(FocusSnapshot snapshot)
    {
        if (snapshot is { Pinned: true, Status: "done" })
            return new ChatPartDto
            {
                Text = "§aPinned item is finished §7[Unpin]",
                Hover = "Click to go back to the automatic focus",
                OnClick = $"{DetailCommand} unpin"
            };
        return new ChatPartDto { Text = IdleText, Hover = "Click for the full plan", OnClick = DetailCommand };
    }

    internal static ChatPartDto TitleLine(Recommendation focus, bool pinned, Func<double, string> formatPrice)
    {
        var text = new StringBuilder($"§6§l{focus.Title}");
        var value = ValueText(focus, formatPrice);
        if (value != null)
            text.Append($" §a{value}");
        var range = RangeText(focus.Value);
        if (range != null)
            text.Append($" §8· §b{range}");
        if (pinned)
            text.Append(" §7(pinned)");
        return new ChatPartDto { Text = text.ToString(), Hover = TitleHover(focus, range), OnClick = DetailCommand };
    }

    internal static ChatPartDto NowLine(Recommendation focus)
    {
        if (!string.IsNullOrWhiteSpace(focus.LiveStatus))
            return NowPart(focus.LiveStatus, FirstOpenStep(focus)?.OnClick ?? focus.OnClick);
        var step = FirstOpenStep(focus);
        if (step != null)
            return NowPart($"{step.Text}{Progress(step)}", step.OnClick);
        if (focus.Steps?.Count > 0)
            return NowPart("All steps are done", null);
        return NowPart(focus.Title, focus.OnClick);
    }

    internal static ChatPartDto ThenLine(Recommendation focus)
    {
        var open = OpenSteps(focus).Skip(1).FirstOrDefault();
        if (open == null)
            return null;
        return new ChatPartDto { Text = $"§7Then: {open.Text}", Hover = open.Text };
    }

    internal static ChatPartDto NextTaskLine(Recommendation next, Func<double, string> formatPrice)
    {
        if (next == null)
            return null;
        var text = new StringBuilder($"§7Next task: §f{next.Title}");
        var value = ValueText(next, formatPrice);
        if (value != null)
            text.Append($" §a{value}");
        var range = RangeText(next.Value);
        if (range != null)
            text.Append($" §8· §b{range}");
        return new ChatPartDto
        {
            Text = text.ToString(),
            Hover = IsSafeTarget(next) ? "Click to do this one first (it stays pinned until you unpin it)" : null,
            OnClick = IsSafeTarget(next) ? FocusCommand(next.Kind, next.Id) : null
        };
    }

    internal static ChatPartDto ControlRow(Recommendation focus)
    {
        var more = MoreCommand(focus.Kind, focus.Id);
        return ChatPartDto.Row(more, RowHover,
            new ChatPartDto { Text = "§c[Skip]", Hover = $"Hide this for {SkipMinutes} minutes", OnClick = SkipCommand(focus.Kind, focus.Id) },
            new ChatPartDto { Text = " " },
            new ChatPartDto { Text = $"§e[Snooze {SnoozeDuration}]", Hover = "Hide this for 2 hours", OnClick = SnoozeCommand(focus.Kind, focus.Id) },
            new ChatPartDto { Text = " " },
            new ChatPartDto { Text = "§7[More]", Hover = "Until tomorrow, never suggest this kind, walk me through it and more", OnClick = more });
    }

    /// <summary>One-off profit, coins per hour or payback; null when unknown (never 0).</summary>
    public static string ValueText(Recommendation recommendation, Func<double, string> formatPrice)
    {
        var value = recommendation?.Value;
        if (value == null)
            return null;
        if (recommendation.Type == "investment" && value.PaybackHours is > 0)
            return PaybackText(value.PaybackHours.Value);
        if (value.OneOffProfit is > 0)
            return "+" + formatPrice(value.OneOffProfit.Value);
        if (value.CoinsPerHour is > 0)
            return $"+{formatPrice(value.CoinsPerHour.Value)}/h";
        return value.PaybackHours is > 0 ? PaybackText(value.PaybackHours.Value) : null;
    }

    /// <summary>"1–2 min", "3 min" when both ends are equal, null without a range.</summary>
    public static string RangeText(ValueEstimate value)
    {
        if (value?.ActiveMinutesMin == null || value.ActiveMinutesMax == null)
            return null;
        var min = Minutes(value.ActiveMinutesMin.Value);
        var max = Minutes(value.ActiveMinutesMax.Value);
        return min == max ? $"{min} min" : $"{min}{RangeSeparator}{max} min";
    }

    private static string TitleHover(Recommendation focus, string range)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(focus.Summary))
            parts.Add(focus.Summary);
        if (range != null)
            parts.Add($"Takes about {range.Replace(" min", "")} minutes of your time, travel included");
        parts.Add("Click for the full plan");
        return string.Join("\n", parts);
    }

    private static ChatPartDto NowPart(string text, string onClick)
    {
        onClick = SafeClick(onClick);
        var hasCommand = onClick != null;
        return new ChatPartDto
        {
            Text = $"§eNow: §f{text}",
            Hover = hasCommand ? $"Click to run {onClick}" : NoCommandHover,
            OnClick = hasCommand ? onClick : null
        };
    }

    private static string Progress(GuideStep step)
        => step.Done != null && step.Total != null ? $" §7({step.Done}/{step.Total})" : "";

    private static IEnumerable<GuideStep> OpenSteps(Recommendation focus)
        => (focus.Steps ?? new List<GuideStep>()).Where(s => s.Status != "done");

    private static GuideStep FirstOpenStep(Recommendation focus) => OpenSteps(focus).FirstOrDefault();

    private static string PaybackText(double hours)
        => hours < 48 ? $"payback {Minutes(hours)}h" : $"payback {Minutes(hours / 24)}d";

    private static string Minutes(double value) => Math.Round(value, 1).ToString("0.#", CultureInfo.InvariantCulture);

    private static void AddIfNotNull(List<ChatPartDto> lines, ChatPartDto line)
    {
        if (line != null)
            lines.Add(line);
    }
}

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
    public const string WorkingText = "§7Working out your next step…";
    public const string IdleText = "§7Nothing worth doing right now";
    public const string NoAdviceText = "§7No advice right now – it updates as you play";
    public const string NoCommandHover = "Moves on by itself once the game shows it is done";
    public const string RowHover = "Click for skip, snooze and more";
    private const string RangeSeparator = "–";

    // Task names include parentheses and apostrophes, unpositioned minions use #, upgrade paths use > and |.
    private static readonly Regex SafeId = new(@"\A[A-Za-z0-9_:.,>|()'# \-]+\z", RegexOptions.Compiled);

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

    /// <param name="retriesExhausted">The server still could not answer after all retries: say so instead of "working".</param>
    public static InfoDisplayDto Render(FocusSnapshot snapshot, Func<double, string> formatPrice, bool retriesExhausted = false)
    {
        var display = new InfoDisplayDto { Id = DisplayId, Ttl = Ttl, Title = "§6§lAdvisor" };
        var focus = snapshot?.Focus;
        if (focus == null || snapshot.Status != "ok")
        {
            display.Lines.Add(IdleLine(snapshot, retriesExhausted));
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
    public static string Summary(FocusSnapshot snapshot, Func<double, string> formatPrice, bool retriesExhausted = false)
    {
        if (snapshot?.Focus == null || snapshot.Status != "ok")
            return GuideRefresher.IsUnavailable(snapshot) && !retriesExhausted ? "working out your next step" : "nothing right now";
        if (IsPassive(snapshot.Focus))
            return snapshot.Focus.Title + ValueSegment(snapshot.Focus, formatPrice);
        var value = ValueText(snapshot.Focus, formatPrice);
        return value == null ? snapshot.Focus.Title : $"{snapshot.Focus.Title} {value}";
    }

    /// <summary>Value of <c>Recommendation.Type</c> for a scan.</summary>
    public const string ScanType = "scan";

    public static string Hash(InfoDisplayDto display) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(display))));

    internal static ChatPartDto IdleLine(FocusSnapshot snapshot, bool retriesExhausted = false)
    {
        if (snapshot is { Pinned: true, Status: "done" })
            return new ChatPartDto
            {
                Text = "§7Pinned item is no longer suggested §b[Unpin]",
                Hover = "Click to go back to the automatic focus",
                OnClick = $"{DetailCommand} unpin"
            };
        var text = UnavailableText(snapshot, retriesExhausted);
        return new ChatPartDto { Text = text, Hover = "Click for the full plan", OnClick = DetailCommand };
    }

    private static string UnavailableText(FocusSnapshot snapshot, bool retriesExhausted)
    {
        if (!GuideRefresher.IsUnavailable(snapshot))
            return IdleText;
        return retriesExhausted ? NoAdviceText : WorkingText;
    }

    internal static ChatPartDto TitleLine(Recommendation focus, bool pinned, Func<double, string> formatPrice)
    {
        var text = new StringBuilder($"§6§l{focus.Title}");
        text.Append(ValueSegment(focus, formatPrice));
        var range = RangeText(focus.Value);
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
            return NowPart($"{step.Text}{Progress(focus, step)}", step.OnClick);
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
        text.Append(ValueSegment(next, formatPrice));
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
        var parts = new List<ChatPartDto>
        {
            new() { Text = "§c[Skip]", Hover = $"Hide this for {SkipMinutes} minutes", OnClick = SkipCommand(focus.Kind, focus.Id) },
            new() { Text = " " },
            new() { Text = $"§e[Snooze {SnoozeDuration}]", Hover = "Hide this for 2 hours", OnClick = SnoozeCommand(focus.Kind, focus.Id) },
            new() { Text = " " }
        };
        var extra = ActionButton(focus);
        if (extra != null)
        {
            parts.Add(extra);
            parts.Add(new ChatPartDto { Text = " " });
        }
        parts.Add(new ChatPartDto { Text = "§7[More]", Hover = "Until tomorrow, never suggest this kind, walk me through it and more", OnClick = more });
        return ChatPartDto.Row(more, RowHover, parts.ToArray());
    }

    /// <summary>The first action of the server that this mod knows; unknown ids are ignored and only one button is shown.</summary>
    internal static ChatPartDto ActionButton(Recommendation focus)
        => (focus.Actions ?? new List<RecommendationAction>()).Select(ActionPart).FirstOrDefault(p => p != null);

    private static ChatPartDto ActionPart(RecommendationAction action) => action?.Id switch
    {
        RecommendationService.UntilDerpyAction => ActionPart(action, "§b[Until Derpy]", "Hide this until Derpy takes office", DerpyCommand),
        RecommendationService.ResumeCollectAction => ActionPart(action, "§a[Collect all]", "Show every minion to collect again", ResumeCollectCommand),
        _ => null
    };

    private static ChatPartDto ActionPart(RecommendationAction action, string defaultText, string defaultHover, string command)
        => new()
        {
            Text = defaultText,
            Hover = string.IsNullOrWhiteSpace(action.Hover) ? defaultHover : action.Hover,
            OnClick = SafeClick(command)
        };

    public static string DerpyCommand => $"{DetailCommand} derpy {RecommendationService.DerpyKind}";
    public static string ResumeCollectCommand => $"{DetailCommand} undo {RecommendationService.DerpyKind} {RecommendationService.DerpyItemId}";

    /// <summary>One-off profit, coins per hour or payback; null when unknown (never 0).</summary>
    public static string ValueText(Recommendation recommendation, Func<double, string> formatPrice)
    {
        var value = recommendation?.Value;
        if (value == null)
            return null;
        if (recommendation.Type == "investment" && value.PaybackHours is > 0)
            return value.RateBasis == "active_hour"
                ? $"payback {Minutes(value.PaybackHours.Value)}h of play"
                : PaybackText(value.PaybackHours.Value);
        if (value.OneOffProfit is > 0)
            return "+" + formatPrice(value.OneOffProfit.Value);
        if (value.CoinsPerHour is > 0)
            return $"+{formatPrice(value.CoinsPerHour.Value)}/h";
        return value.PaybackHours is > 0 ? PaybackText(value.PaybackHours.Value) : null;
    }

    /// <summary>
    /// A passive slot (Kat, forge, composter): the player only spends a few minutes starting it, then it runs on its own
    /// next to other tasks. Its rate is per wall hour, which must not read like the "+X/h" of an active task.
    /// </summary>
    public static bool IsPassive(Recommendation recommendation) => recommendation?.Value?.RateBasis == "wall_hour";

    /// <summary>
    /// The colored value part of a HUD or plan line, with a leading space, empty when nothing is known. Active:
    /// "+X/h · 1–2 min"; passive: "+4.2M for 2–3 min · passive" (the profit of one cycle for the attention it costs).
    /// </summary>
    public static string ValueSegment(Recommendation recommendation, Func<double, string> formatPrice)
    {
        var warning = recommendation?.Affordable == false ? " §c(not affordable yet)" : "";
        if (IsPassive(recommendation))
        {
            var segment = PassiveSegment(recommendation.Value, formatPrice);
            if (recommendation.Type == "investment" && recommendation.Value.PaybackHours is > 0)
            {
                var floor = recommendation.Kind == "minion_setup" && recommendation.Value.Confidence == "low";
                segment += $" §8· §b{PaybackText(recommendation.Value.PaybackHours.Value, floor)}";
            }
            return segment + warning;
        }
        var text = new StringBuilder();
        var value = ValueText(recommendation, formatPrice);
        if (value != null)
            text.Append($" §a{value}");
        var range = RangeText(recommendation?.Value);
        if (recommendation?.Type == "active_task" && recommendation.Value?.UpfrontCost is > 0)
            text.Append($" §8· §e~{formatPrice(recommendation.Value.UpfrontCost.Value)} upfront");
        if (range != null)
            text.Append($" §8· §b{range}");
        return text.Append(warning).ToString();
    }

    private static string PassiveSegment(ValueEstimate value, Func<double, string> formatPrice)
    {
        var range = RangeText(value);
        if (value.OneOffProfit is > 0)
            return $" §a+{formatPrice(value.OneOffProfit.Value)}" + (range == null ? "" : $" §7for {range}") + $" §7· passive{AloneSuffix(value)}";
        if (value.CoinsPerHour is > 0)
            return $" §a+{formatPrice(value.CoinsPerHour.Value)}/h §7· passive{AloneSuffix(value)}";
        return $" §7passive{AloneSuffix(value)}";
    }

    private static string AloneSuffix(ValueEstimate value)
    {
        var duration = CompactDuration(value.RunsAloneMinutes);
        return duration == null ? "" : $", then {duration} alone";
    }

    /// <summary>"1d 4h" from a day on, "5h" from an hour on, otherwise "40m"; null when unknown or not positive.</summary>
    public static string CompactDuration(double? minutes)
    {
        if (minutes is not > 0)
            return null;
        var total = (long)Math.Round(minutes.Value);
        if (total >= 1440)
            return FormatDaysAndHours(total);
        if (total >= 60)
            return $"{total / 60}h";
        return $"{Math.Max(total, 1)}m";
    }

    private static string FormatDaysAndHours(long totalMinutes)
    {
        var hours = totalMinutes % 1440 / 60;
        return hours == 0 ? $"{totalMinutes / 1440}d" : $"{totalMinutes / 1440}d {hours}h";
    }

    /// <summary>
    /// The full form for the chat views: profit per cycle, the player's minutes, what that is per hour of the player's
    /// time and that the slot runs in parallel. Empty for anything that is not a passive slot with a known cycle profit.
    /// </summary>
    public static List<string> PassiveDetailLines(Recommendation recommendation, Func<double, string> formatPrice)
    {
        var value = recommendation?.Value;
        var lines = new List<string>();
        if (!IsPassive(recommendation) || value?.OneOffProfit is not > 0)
            return lines;
        lines.Add($"§7Profit per cycle: §a+{formatPrice(value.OneOffProfit.Value)}");
        var minutes = value.ActiveMinutes ?? Midpoint(value);
        var range = RangeText(value);
        if (range != null)
            lines.Add($"§7Your time: §b{range}§7 for starting and collecting, travel included");
        if (minutes is > 0)
            lines.Add($"§7≈ §a{formatPrice(value.OneOffProfit.Value / minutes.Value * 60)} §7per hour of your time");
        lines.Add(ParallelLine(recommendation.Kind, value));
        return lines;
    }

    private static string ParallelLine(string kind, ValueEstimate value)
    {
        var duration = CompactDuration(value.RunsAloneMinutes);
        if (duration == null)
            return $"§7Runs in parallel with your other tasks while {Worker(kind)} works";
        return $"§7Then runs on its own for §b{duration}§7 while you do other tasks";
    }

    private static double? Midpoint(ValueEstimate value)
        => value.ActiveMinutesMin == null || value.ActiveMinutesMax == null ? null : (value.ActiveMinutesMin + value.ActiveMinutesMax) / 2;

    private static string Worker(string kind) => kind switch
    {
        "kat" => "Kat",
        "forge" => "the Forge",
        "composter" => "the Composter",
        _ => "it"
    };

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
            parts.Add($"Takes about {range.Replace(" min", "")} minutes of your time{(IsPassive(focus) ? " (starting and collecting)" : "")}, travel included");
        if (IsPassive(focus))
            parts.Add("Passive: it runs on its own afterwards, do other tasks meanwhile");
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

    /// <summary>"(18/22)"; a scan whose total is unknown (no tab reading of the placed minions) shows "(18 opened)".</summary>
    internal static string Progress(Recommendation focus, GuideStep step)
    {
        if (step.Done != null && step.Total != null)
            return $" §7({step.Done}/{step.Total})";
        return focus.Type == ScanType && step.Done is > 0 ? $" §7({step.Done} opened)" : "";
    }

    private static IEnumerable<GuideStep> OpenSteps(Recommendation focus)
        => (focus.Steps ?? new List<GuideStep>()).Where(s => s.Status != "done");

    private static GuideStep FirstOpenStep(Recommendation focus) => OpenSteps(focus).FirstOrDefault();

    private static string PaybackText(double hours, bool floor = false)
        => "payback " + (floor ? "at least " : "") + (hours < 48 ? $"{Minutes(hours)}h" : $"{Minutes(hours / 24)}d");

    private static string Minutes(double value) => Math.Round(value, 1).ToString("0.#", CultureInfo.InvariantCulture);

    private static void AddIfNotNull(List<ChatPartDto> lines, ChatPartDto line)
    {
        if (line != null)
            lines.Add(line);
    }
}

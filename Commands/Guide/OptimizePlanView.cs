using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.PlayerState.Client.Model;

namespace Coflnet.Sky.Commands.MC;

/// <summary>Chat rendering of the whole plan and of the hidden entries of <c>/cofl op</c>.</summary>
public static class OptimizePlanView
{
    public const int MaxLinesPerSection = 10;
    public const string Command = "/cofl op";
    /// <summary>Suppression reason of kinds that are off unless the user turns them on.</summary>
    public const string DefaultOffReason = "default_off";

    public static DialogBuilder BuildPlan(DialogBuilder db, RecommendationPlan plan, Func<double, string> formatPrice,
        bool refreshing = false, bool canClaim = false, string ownMethod = null, DateTime? now = null)
    {
        db.MsgLine("§6§lWhat to do next", null, "Click an entry to focus on it");
        if (plan == null)
            return db.MsgLine("§eYour plan is unavailable. §b[Retry]", Command);
        if (ownMethod != null)
            db.MsgLine($"§aYour exclusive method §f{ownMethod} §b[Release]", $"{Command} release", "Allow other players to see this recommendation again");
        var at = now ?? DateTime.UtcNow;
        var shown = ChecklistSection(db, "Checklist", plan.Checklist, formatPrice, at);
        shown |= ActiveTaskSection(db, plan, formatPrice, at, canClaim);
        shown |= Section(db, "Investments", plan.Investments, formatPrice, at);
        shown |= Section(db, "Scans", plan.Scans, formatPrice, at);
        var pending = GuideRefresher.IsPending(plan);
        if (!ShowMissingAdvice(db, plan) && !shown && !pending)
            db.MsgLine(GuideDisplayRenderer.IdleText);
        if (pending)
            db.MsgLine(CalculatingText, null, "Your remaining suggestions will appear here in a few seconds");
        if (refreshing)
            db.MsgLine(RefreshingText);
        SuppressedSection(db, plan.Suppressed);
        return db;
    }

    private static bool ShowMissingAdvice(DialogBuilder db, RecommendationPlan plan)
    {
        // A disabled kind is deliberately skipped. A skipped visible kind has no usable data.
        bool Visible(string kind) => plan.Suppressed?.Any(entry => entry.Kind == kind && string.IsNullOrEmpty(entry.ItemId)) != true;
        var missing = plan.ProviderStatus?.Any(s => s.State is "failed" or "timeout"
            || s.State == "skipped" && s.Kinds?.Any(Visible) == true);
        if (missing != true)
            return false;
        db.MsgLine("§eSome advice couldn't load. §b[Retry in a minute]", Command, "Check your plan again");
        return true;
    }

    public const string RefreshingText = "§7(refreshing…)";
    public const string CalculatingText = "§7Calculating more…";

    /// <summary>Updates from the completed plan.</summary>
    public static DialogBuilder BuildRefined(DialogBuilder db, RecommendationPlan plan, RecommendationPlan initial, Func<double, string> formatPrice,
        bool canClaim = false, DateTime? now = null)
    {
        db.MsgLine("§6§lMore for you", null, "Calculated after your plan was shown");
        var at = now ?? DateTime.UtcNow;
        var shown = ChecklistUpdate(db, plan, initial.Checklist, formatPrice, at);
        shown |= ActiveTaskSection(db, plan, formatPrice, at, canClaim);
        shown |= Section(db, "Investments", NewItems(plan.Investments, initial.Investments), formatPrice, at);
        shown |= Section(db, "Scans", NewItems(plan.Scans, initial.Scans), formatPrice, at);
        if (!ShowMissingAdvice(db, plan) && !shown)
            db.MsgLine("§7No further suggestions right now");
        var hidden = (initial.Suppressed ?? []).Take(MaxLinesPerSection).Select(i => (i.Kind, i.ItemId));
        SuppressedSection(db, plan.Suppressed?.ExceptBy(hidden, i => (i.Kind, i.ItemId)).ToList());
        return db;
    }

    private static List<Recommendation> NewItems(List<Recommendation> items, List<Recommendation> previous)
        => items?.ExceptBy((previous ?? []).Take(MaxLinesPerSection).Select(i => (i.Kind, i.Id)), i => (i.Kind, i.Id)).ToList();

    private static bool ChecklistUpdate(DialogBuilder db, RecommendationPlan plan, List<Recommendation> previous,
        Func<double, string> formatPrice, DateTime now)
    {
        var before = (previous ?? []).Take(MaxLinesPerSection);
        var latest = plan.Checklist ?? [];
        // Compare the visible lines at the same time. Hover copy can contain incidental countdowns.
        var after = latest.Take(MaxLinesPerSection);
        if (before.Select(Row).SequenceEqual(after.Select(Row)))
            return false;

        ChecklistSection(db, "Updated checklist", latest, formatPrice, now);
        foreach (var item in before.ExceptBy(latest.Select(i => (i.Kind, i.Id)), i => (i.Kind, i.Id)))
        {
            var hidden = plan.Suppressed?.Any(i => i.Kind == item.Kind && (string.IsNullOrEmpty(i.ItemId) || i.ItemId == item.Id)) == true;
            if (!hidden)
                db.MsgLine($"§7No longer on your checklist: §f{item.Title}");
        }
        return true;

        (string Kind, string Id, string Title, string Details) Row(Recommendation item)
            => (item.Kind, item.Id, item.Title, ItemDetails(item, formatPrice, now));
    }

    public static DialogBuilder BuildSettings(DialogBuilder db, IEnumerable<RecommendationPreference> entries,
        IReadOnlyDictionary<string, string> kindNames, DateTime now)
    {
        var active = (entries ?? new List<RecommendationPreference>()).Where(e => e.Disabled || e.SnoozedUntil > now).ToList();
        db.MsgLine("§6§lHidden and disabled recommendations");
        if (active.Count == 0)
            db.MsgLine("§7Nothing is hidden");
        foreach (var entry in active)
            SettingsLine(db, entry, kindNames);
        return db;
    }

    private static void SettingsLine(DialogBuilder db, RecommendationPreference entry, IReadOnlyDictionary<string, string> kindNames)
    {
        if (entry.ItemId == RecommendationService.DerpyItemId && entry.SnoozedUntil != null)
        {
            UndoLine(db, entry.Kind, entry.ItemId, $"Waiting for Derpy until {entry.SnoozedUntil.Value.ToString("MMM d", CultureInfo.InvariantCulture)}", "snoozed", null);
            return;
        }
        UndoLine(db, entry.Kind, entry.ItemId, Label(entry, kindNames), entry.Disabled ? "disabled" : "snoozed", entry.SnoozedUntil);
    }

    /// <summary>"Jan 11 07:15", always English month names.</summary>
    public static string FormatDate(DateTime time) => time.ToString("MMM d HH:mm", CultureInfo.InvariantCulture);

    public static string UndoCommand(string kind, string itemId)
        => string.IsNullOrEmpty(itemId) ? $"{Command} enable {kind}" : $"{Command} undo {kind} {itemId}";

    private static string Label(RecommendationPreference entry, IReadOnlyDictionary<string, string> kindNames)
    {
        var kind = kindNames.GetValueOrDefault(entry.Kind, entry.Kind);
        return string.IsNullOrEmpty(entry.ItemId) ? kind : $"{kind}: {entry.ItemId}";
    }

    private static bool ChecklistSection(DialogBuilder db, string title, List<Recommendation> items, Func<double, string> formatPrice, DateTime now)
    {
        if (!Section(db, title, items, formatPrice, now))
            return false;
        if (items.Count > MaxLinesPerSection)
            db.MsgLine($"§7Showing {MaxLinesPerSection} of {items.Count} checklist items");
        return true;
    }

    private static bool Section(DialogBuilder db, string title, List<Recommendation> items, Func<double, string> formatPrice, DateTime now, bool canClaim = false)
    {
        if (items == null || items.Count == 0)
            return false;
        db.MsgLine($"§e{title}");
        foreach (var item in items.Take(MaxLinesPerSection))
            ItemLine(db, item, formatPrice, now, "§7- ", canClaim);
        return true;
    }

    private static bool ActiveTaskSection(DialogBuilder db, RecommendationPlan plan, Func<double, string> formatPrice, DateTime now, bool canClaim)
    {
        if (plan.ActiveTask != null)
        {
            db.MsgLine("§eActive task");
            ItemLine(db, plan.ActiveTask, formatPrice, now, "§7- ", canClaim);
            foreach (var companion in plan.Companions ?? new List<Recommendation>())
                ItemLine(db, companion, formatPrice, now, "§7   + ");
        }
        var alternatives = Section(db, "Other active tasks", plan.ActiveTaskAlternatives, formatPrice, now, canClaim);
        return plan.ActiveTask != null || alternatives;
    }

    private static string ItemDetails(Recommendation item, Func<double, string> formatPrice, DateTime now)
    {
        var text = new StringBuilder(GuideDisplayRenderer.ValueSegment(item, formatPrice));
        // A waiting order's DueAt is a recheck, not a projected fill time.
        if (item.LiveStatus?.StartsWith("Waiting for your buy order: ", StringComparison.Ordinal) == true)
            text.Append(" §8· §eWaiting for Bazaar order");
        else if (item.DueAt > now)
            text.Append($" §8· §eDue {FormatDate(item.DueAt.Value)} UTC");
        if (item.Kind == "active_task")
        {
            if (item.ExpiresAt is { } end)
                text.Append(end > now ? $" §8· §eUntil {FormatDate(end)} UTC" : " §8· §cEvent ended");
            if (item.Requirements?.Any(r => r.Hard && r.Met == null) == true)
                text.Append(" §8· §eProgression unverified");
            if (item.RequiredItems?.Any(i => i.Owned == null) == true)
                text.Append(" §8· §eRequired gear unverified");
            else if (item.Value?.UpfrontCost == null && (item.RequiredItems?.Any(i => i.Owned == false) == true
                || item.Steps?.Any(s => s.Status != "done" && s.Purchase?.Amount > 0) == true))
                text.Append(" §8· §eUpfront cost unknown");
        }
        return text.ToString();
    }

    private static void ItemLine(DialogBuilder db, Recommendation item, Func<double, string> formatPrice, DateTime now, string prefix, bool canClaim = false)
    {
        var click = GuideDisplayRenderer.IsSafeTarget(item) ? GuideDisplayRenderer.FocusCommand(item.Kind, item.Id) : null;
        var hover = item.Summary;
        if (click != null)
            hover = string.IsNullOrWhiteSpace(hover) ? "Click to focus on this" : $"{hover}\n§7Click to focus on this";
        var detail = GuideDisplayRenderer.PassiveDetailLines(item, formatPrice);
        if (detail.Count > 0)
            hover = string.Join("\n", detail) + "\n" + hover;
        db.Msg($"{prefix}§f{item.Title}{ItemDetails(item, formatPrice, now)}", click, hover);
        if (click != null)
            db.Msg(" §b[Steps]", $"{Command} steps {item.Kind} {item.Id}", "See the steps and tools in chat");
        if (canClaim && item.Kind == "active_task" && GuideDisplayRenderer.IsSafeId(item.TaskName))
            db.Msg(" §a[Claim]", $"{Command} claim {item.TaskName}", "Keep this method out of other players' recommendations until you release it or Premium+ expires. Tracking stays visible.");
        db.LineBreak();
    }

    public static DialogBuilder BuildSteps(DialogBuilder db, Recommendation item)
    {
        db.MsgLine($"§6§l{item.Title}");
        var summary = !string.IsNullOrWhiteSpace(item.Summary);
        if (summary && item.Summary != item.Title && item.Summary != item.LiveStatus)
            db.MsgLine($"§7{item.Summary}");
        if (item.Affordable == false)
            db.MsgLine("§cYour purse doesn't cover this yet.");
        foreach (var requirement in item.Requirements ?? [])
        {
            if (requirement.Met == true || string.IsNullOrWhiteSpace(requirement.Label))
                continue;
            var hint = requirement.Hard ? "Required" : "Recommended";
            var status = requirement.Met == null ? " (unverified)"
                : string.IsNullOrWhiteSpace(requirement.CurrentText) ? "" : $" (you have {requirement.CurrentText})";
            db.MsgLine($"§e{hint} §f{requirement.Label}§7{status}");
        }
        if (item.Kind == "active_task" && item.LiveStatus?.StartsWith("In progress, ", StringComparison.Ordinal) != true)
        {
            var gear = (item.RequiredItems ?? []).Where(i => i.Owned == null)
                .Select(i => string.IsNullOrWhiteSpace(i.Name) ? i.ItemTag : i.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct();
            foreach (var name in gear)
                db.MsgLine($"§eCheck that you have §f{name}");
        }
        if (item.Steps == null || item.Steps.Count == 0)
        {
            var now = GuideDisplayRenderer.NowLine(item);
            if (string.IsNullOrWhiteSpace(item.LiveStatus) && now.OnClick == null)
                return summary ? db : db.MsgLine("§7No steps available for this recommendation");
            return db.MsgLine(now.Text, now.OnClick, now.Hover);
        }
        if (!string.IsNullOrWhiteSpace(item.LiveStatus))
            db.MsgLine($"§e{item.LiveStatus}");
        foreach (var step in item.Steps)
        {
            var marker = step.Status switch { "done" => "§a✓ §7", "doing" => "§e▶ §f", _ => "§7• §f" };
            var command = step.Status == "done" ? null : GuideDisplayRenderer.SafeClick(step.OnClick);
            db.MsgLine($"{marker}{step.Text}{GuideDisplayRenderer.Progress(item, step)}", command,
                command == null ? null : $"Click to run {command}");
        }
        return db;
    }

    private static void SuppressedSection(DialogBuilder db, List<SuppressedRecommendation> suppressed)
    {
        if (suppressed == null || suppressed.Count == 0)
            return;
        db.MsgLine($"§8Hidden ({suppressed.Count})");
        foreach (var item in suppressed.Take(MaxLinesPerSection))
            UndoLine(db, item.Kind, item.ItemId, item.Title, item.Reason, item.SnoozedUntil);
    }

    private static void UndoLine(DialogBuilder db, string kind, string itemId, string title, string reason, DateTime? until)
    {
        var suffix = until == null ? "" : $" until {FormatDate(until.Value)} UTC";
        var safe = GuideDisplayRenderer.IsSafeId(kind) && (string.IsNullOrEmpty(itemId) || GuideDisplayRenderer.IsSafeId(itemId));
        db.Msg($"§8- §7{title} §8({(reason ?? "hidden").Replace('_', ' ')}{suffix}) ");
        if (safe && reason == DefaultOffReason)
            db.MsgLine("§a[Enable]", UndoCommand(kind, itemId), "Turn this on");
        else if (safe)
            db.MsgLine("§a[Undo]", UndoCommand(kind, itemId), "Show this again");
        else
            db.LineBreak();
    }
}

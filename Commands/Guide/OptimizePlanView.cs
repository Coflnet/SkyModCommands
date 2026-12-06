using System;
using System.Collections.Generic;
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
        bool refreshing = false)
    {
        plan ??= new RecommendationPlan();
        db.MsgLine("§6§lWhat to do next", null, "Click an entry to focus on it");
        var shown = Section(db, "Checklist", plan.Checklist, formatPrice);
        if (plan.ActiveTask != null)
            shown |= ActiveTaskSection(db, plan, formatPrice);
        shown |= Section(db, "Investments", plan.Investments, formatPrice);
        shown |= Section(db, "Scans", plan.Scans, formatPrice);
        var pending = GuideRefresher.IsPending(plan);
        if (!shown && !pending)
            db.MsgLine(GuideDisplayRenderer.IdleText);
        if (pending)
            db.MsgLine(CalculatingText, null, "Your best active task and upgrades are still being calculated, they follow here in a few seconds");
        if (refreshing)
            db.MsgLine(RefreshingText);
        SuppressedSection(db, plan.Suppressed);
        return db;
    }

    public const string RefreshingText = "§7(refreshing…)";
    public const string CalculatingText = "§7Calculating more…";

    /// <summary>The parts that needed the full task list, sent once the server finished them.</summary>
    public static DialogBuilder BuildRefined(DialogBuilder db, RecommendationPlan plan, Func<double, string> formatPrice)
    {
        db.MsgLine("§6§lMore for you", null, "Calculated after your plan was shown");
        var shown = plan.ActiveTask != null && ActiveTaskSection(db, plan, formatPrice);
        shown |= Section(db, "Investments", plan.Investments, formatPrice);
        if (!shown)
            db.MsgLine("§7No active task or upgrade to add right now");
        return db;
    }

    public static DialogBuilder BuildSettings(DialogBuilder db, IEnumerable<RecommendationPreference> entries,
        IReadOnlyDictionary<string, string> kindNames, DateTime now)
    {
        var active = (entries ?? new List<RecommendationPreference>()).Where(e => e.Disabled || e.SnoozedUntil > now).ToList();
        db.MsgLine("§6§lHidden and disabled recommendations");
        if (active.Count == 0)
            db.MsgLine("§7Nothing is hidden");
        foreach (var entry in active)
            UndoLine(db, entry.Kind, entry.ItemId, Label(entry, kindNames), entry.Disabled ? "disabled" : "snoozed", entry.SnoozedUntil);
        return db;
    }

    public static string UndoCommand(string kind, string itemId)
        => string.IsNullOrEmpty(itemId) ? $"{Command} enable {kind}" : $"{Command} undo {kind} {itemId}";

    private static string Label(RecommendationPreference entry, IReadOnlyDictionary<string, string> kindNames)
    {
        var kind = kindNames.GetValueOrDefault(entry.Kind, entry.Kind);
        return string.IsNullOrEmpty(entry.ItemId) ? kind : $"{kind}: {entry.ItemId}";
    }

    private static bool Section(DialogBuilder db, string title, List<Recommendation> items, Func<double, string> formatPrice)
    {
        if (items == null || items.Count == 0)
            return false;
        db.MsgLine($"§e{title}");
        foreach (var item in items.Take(MaxLinesPerSection))
            ItemLine(db, item, formatPrice, "§7- ");
        return true;
    }

    private static bool ActiveTaskSection(DialogBuilder db, RecommendationPlan plan, Func<double, string> formatPrice)
    {
        db.MsgLine("§eActive task");
        ItemLine(db, plan.ActiveTask, formatPrice, "§7- ");
        foreach (var companion in plan.Companions ?? new List<Recommendation>())
            ItemLine(db, companion, formatPrice, "§7   + ");
        return true;
    }

    private static void ItemLine(DialogBuilder db, Recommendation item, Func<double, string> formatPrice, string prefix)
    {
        var text = new StringBuilder($"{prefix}§f{item.Title}");
        var value = GuideDisplayRenderer.ValueText(item, formatPrice);
        if (value != null)
            text.Append($" §a{value}");
        var range = GuideDisplayRenderer.RangeText(item.Value);
        if (range != null)
            text.Append($" §8· §b{range}");
        if (item.Affordable == false)
            text.Append(" §c(not affordable yet)");
        var hover = string.IsNullOrWhiteSpace(item.Summary) ? "Click to focus on this" : $"{item.Summary}\n§7Click to focus on this";
        var click = GuideDisplayRenderer.IsSafeTarget(item) ? GuideDisplayRenderer.FocusCommand(item.Kind, item.Id) : null;
        db.MsgLine(text.ToString(), click, hover);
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
        var suffix = until == null ? "" : $" until {until:MMM d HH:mm} UTC";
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

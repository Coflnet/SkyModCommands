using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Coflnet.Sky.Commands.MC;

/// <summary>The subcommands of <c>/cofl op</c>. Every change refreshes the HUD display right away.</summary>
public class OptimizeActions
{
    public const int MaxCandidates = 5;
    private const string GoalCommandPrefix = "/cofl goal ";
    private readonly IMinecraftSocket socket;
    private readonly RecommendationService service;
    private readonly GuideSession guide;
    private readonly ILogger logger;
    private string Player => socket.SessionInfo.McName;

    public OptimizeActions(IMinecraftSocket socket)
    {
        this.socket = socket;
        service = socket.GetService<RecommendationService>();
        guide = GuideSession.For(socket);
        logger = socket.GetService<ILogger<OptimizeActions>>() ?? NullLogger<OptimizeActions>.Instance;
    }

    /// <summary>Everything except <c>off</c> opts the user in to the advisor display first.</summary>
    public async Task Run(OptimizeArguments args)
    {
        if (args.Verb == "buy")
        {
            await BuyPet(args);
            return;
        }
        if (IsOptOut(args.Verb))
        {
            await OptOut();
            return;
        }
        var changed = guide.Choice != GuideChoice.On;
        await guide.SetChoice(GuideChoice.On);
        if (changed)
            await ClearHideSetting();
        if (changed && !IsOptIn(args.Verb))
            await Say("§7Advisor display turned on, turn it off with /cofl op off");
        await Dispatch(args);
    }

    private static bool IsOptOut(string verb) => verb is "off" or "hide";
    private static bool IsOptIn(string verb) => verb is "on" or "show";

    private Task Dispatch(OptimizeArguments args) => args.Verb switch
    {
        "" => ShowPlan(),
        "focus" => Focus(args),
        "unpin" => Unpin(),
        "skip" => Snooze(args, TimeSpan.FromMinutes(GuideDisplayRenderer.SkipMinutes)),
        "snooze" => Snooze(args, OptimizeArguments.ParseDuration(args.Duration)),
        "more" => ShowMore(args),
        "walk" => Walk(args),
        "disable" => Disable(args),
        "enable" => Enable(args),
        "undo" => Undo(args),
        "settings" => ShowSettings(),
        "on" or "show" => OptIn(),
        "goals" => ShowGoals(),
        "advisor" => ShowAdvisor(),
        "close" => Task.CompletedTask,
        _ => Say("§cUnknown option, see /cofl help op")
    };

    /// <summary>
    /// Shows what is ready right away (the server never waits for the task list) and, when parts are still being
    /// calculated, sends them as soon as the server has them and refreshes the HUD. Completes when the first
    /// answer is shown; the follow-up runs on its own task.
    /// </summary>
    private async Task ShowPlan()
    {
        var plan = await service.GetPlan(Player);
        socket.Dialog(db => OptimizePlanView.BuildPlan(db, plan, socket.FormatPrice));
        if (GuideRefresher.IsPending(plan))
            _ = Task.Run(DeliverRefinedPlanSafely);
    }

    private async Task DeliverRefinedPlanSafely()
    {
        try
        {
            await DeliverRefinedPlan(guide.Refresher.Stopping);
        }
        catch (OperationCanceledException)
        {
            // the session closed
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "refined plan delivery failed for {player}", Player);
        }
    }

    /// <summary>Reads the plan every <see cref="GuideSession.PlanRefineDelay"/> until it is complete, then sends the rest.</summary>
    private async Task DeliverRefinedPlan(CancellationToken stopping)
    {
        for (var attempt = 0; attempt < guide.PlanRefineAttempts; attempt++)
        {
            await Task.Delay(guide.PlanRefineDelay, stopping);
            if (socket.IsClosed)
                return;
            var plan = await ReadPlanQuietly();
            if (plan == null || GuideRefresher.IsPending(plan))
                continue;
            socket.Dialog(db => OptimizePlanView.BuildRefined(db, plan, socket.FormatPrice));
            await guide.Refresher.RefreshNow();
            return;
        }
        await Say("§7The rest of your plan is still being calculated, run /cofl op again in a moment");
    }

    private async Task<RecommendationPlan> ReadPlanQuietly()
    {
        try
        {
            return await service.GetPlan(Player);
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "refined plan read failed for {player}", Player);
            return null;
        }
    }

    private async Task Focus(OptimizeArguments args)
    {
        if (!CanChange() || !HasKind(args))
            return;
        var snapshot = await service.Pin(Player, args.Kind, args.ItemId);
        await Say($"§7Focused on §f{snapshot?.Focus?.Title ?? args.Kind}§7, unpin with /cofl op unpin");
        await Redraw(snapshot);
    }

    private async Task Unpin()
    {
        if (!CanChange())
            return;
        var snapshot = await service.Unpin(Player);
        await Say("§7Back to the automatic focus");
        await Redraw(snapshot);
    }

    private async Task Snooze(OptimizeArguments args, TimeSpan? duration)
    {
        if (duration == null)
        {
            await Say("§cUse a duration like 30m, 2h or 1d (at most 90d)");
            return;
        }
        if (!CanChange() || !HasKind(args))
            return;
        await service.Snooze(Player, args.Kind, args.ItemId, duration.Value);
        await Say($"§7Hidden for {Describe(duration.Value)} §8", UndoLine(args));
        await Redraw();
    }

    private async Task Disable(OptimizeArguments args)
    {
        if (!CanChange() || !HasKind(args))
            return;
        await service.Disable(Player, args.Kind);
        await Say($"§7Won't suggest §f{await KindName(args.Kind)}§7 any more", UndoLine(new OptimizeArguments("", args.Kind, "", "")));
        await Redraw();
    }

    private async Task Enable(OptimizeArguments args)
    {
        if (!CanChange() || !HasKind(args))
            return;
        await service.Enable(Player, args.Kind);
        await Say($"§7Suggesting §f{await KindName(args.Kind)}§7 again");
        await Redraw();
    }

    private async Task Undo(OptimizeArguments args)
    {
        if (!CanChange() || !HasKind(args))
            return;
        await service.ClearPreference(Player, args.Kind, args.ItemId);
        await Say("§7Shown again");
        await Redraw();
    }

    private async Task ShowSettings()
    {
        var preferences = service.GetPreferences(Player);
        var names = KindNames();
        var entries = (await preferences)?.Entries ?? new List<RecommendationPreference>();
        var kindNames = await names;
        socket.Dialog(db => OptimizePlanView.BuildSettings(db, entries, kindNames, DateTime.UtcNow));
    }

    /// <summary>Display names of the kinds, empty when the lookup fails so the raw kind is shown instead.</summary>
    private async Task<Dictionary<string, string>> KindNames()
    {
        try
        {
            var kinds = await service.GetKinds();
            return kinds?.ToDictionary(k => k.Kind, k => k.DisplayName) ?? new Dictionary<string, string>();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "could not load the kind names");
            return new Dictionary<string, string>();
        }
    }

    private async Task ShowMore(OptimizeArguments args)
    {
        if (!HasKind(args))
            return;
        var focus = service.GetFocus(Player);
        var plan = service.GetPlan(Player);
        var kindName = KindName(args.Kind);
        await Task.WhenAll(focus, plan, kindName);
        var (focusResult, planResult, name) = (await focus, await plan, await kindName);
        var found = Find(focusResult, planResult, args);
        socket.Dialog(db => MoreMenu(db, args, name, found, focusResult, planResult?.Suppressed?.Count ?? 0));
    }

    private DialogBuilder MoreMenu(DialogBuilder db, OptimizeArguments args, string kindName,
        Recommendation found, FocusSnapshot focus, int hidden)
    {
        var target = $"{args.Kind} {args.ItemId}".TrimEnd();
        db.MsgLine($"§6{found?.Title ?? args.ItemId}");
        Button(db, "Until tomorrow", $"snooze {target} 1d", "Hide this for 24 hours", "§e");
        Button(db, $"Never suggest {kindName}", $"disable {args.Kind}", "Turn this kind off, undo it in /cofl op settings", "§c");
        if (!string.IsNullOrEmpty(found?.StartAsGoal))
            Button(db, "Walk me through it", $"walk {target}", "Starts a goal with step by step guidance", "§a");
        if (guide.Slot.HasGoals)
            Button(db, "Show my goals", "goals", "Show your goals in the HUD instead", "§b");
        if (focus?.Pinned == true)
            Button(db, "Unpin", "unpin", "Go back to the automatic focus", "§e");
        if (hidden > 0)
            Button(db, $"{hidden} hidden", "settings", "Show what is hidden", "§7");
        Button(db, "Hide display", "hide", "Turn the HUD display off, /cofl op keeps working", "§7");
        return Button(db, "Close", "close", null, "§7");
    }

    private static DialogBuilder Button(DialogBuilder db, string label, string subCommand, string hover, string color)
        => db.Button(label, $"{OptimizePlanView.Command} {subCommand}", hover, color).Msg(" ");

    private async Task Walk(OptimizeArguments args)
    {
        var focus = await service.GetFocus(Player);
        var found = Find(focus, null, args) ?? Find(focus, await service.GetPlan(Player), args);
        var command = found?.StartAsGoal;
        if (command == null || !command.StartsWith(GoalCommandPrefix, StringComparison.Ordinal))
        {
            await Say("§cThere is no guided walk-through for this one");
            return;
        }
        guide.Slot.ExpectGoal(returnWhenDone: true);
        socket.ExecuteCommand(command);
    }

    /// <summary>
    /// <c>buy &lt;ITEM_TAG&gt; &lt;RARITY&gt; [auctionUuid]</c>: opens the auction the estimate is based on first when it is
    /// still available, then the cheapest active BIN auctions. The next ones are tried by <see cref="AuctionOpenWatch"/>
    /// when one turns out to be gone.
    /// </summary>
    private async Task BuyPet(OptimizeArguments args)
    {
        if (IsNext(args))
        {
            await BuyNext();
            return;
        }
        if (!TryParseBuy(args, out var request))
        {
            await Say("§cUse /cofl op buy <ITEM_TAG> <RARITY>, for example PET_BEE COMMON");
            return;
        }
        var watch = socket.SessionInfo.GetAuctionWatch();
        var found = await FindCandidates(request, watch.GoneUuids());
        var tier = request.Tier.ToString().ToUpperInvariant();
        if (found == null)
            await Say("§cCouldn't look up auctions right now, try again in a moment");
        else if (found.Count == 0)
            await Say($"§7No active auction found for §f{request.Tag} {tier}§7, try again in a moment");
        else
            watch.StartBuy(socket, found, $"/cofl op buy {request.Tag} {tier}{(request.AuctionUuid == null ? "" : " " + request.AuctionUuid)}");
    }

    private static bool IsNext(OptimizeArguments args)
        => args.Kind.Equals("next", StringComparison.OrdinalIgnoreCase) && args.ItemId.Length == 0;

    private async Task BuyNext()
    {
        var watch = socket.SessionInfo.AuctionWatch;
        if (watch == null || !watch.Next(socket))
            await Say("§7There is no other auction to open, run /cofl op buy again");
    }

    internal record BuyRequest(string Tag, Tier Tier, string AuctionUuid);

    /// <summary>The rarity and an optional auction uuid (32 hex chars, the dashed form is accepted), normalized to the undashed form.</summary>
    internal static bool TryParseBuy(OptimizeArguments args, out BuyRequest request)
    {
        request = null;
        var tag = args.Kind.ToUpperInvariant();
        var validTag = tag.Length > 0 && tag.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        var words = args.ItemId.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!validTag || words.Length is < 1 or > 2)
            return false;
        if (!Enum.TryParse<Tier>(words[0], true, out var tier) || !Enum.IsDefined(tier))
            return false;
        string uuid = null;
        if (words.Length == 2 && !TryNormalizeUuid(words[1], out uuid))
            return false;
        request = new BuyRequest(tag, tier, uuid);
        return true;
    }

    private static bool TryNormalizeUuid(string text, out string uuid)
    {
        uuid = text.Replace("-", "").ToLowerInvariant();
        return uuid.Length == 32 && uuid.All(char.IsAsciiHexDigit);
    }

    private async Task<List<AuctionCandidate>> FindCandidates(BuyRequest request, IReadOnlyCollection<string> gone)
    {
        try
        {
            var source = socket.GetService<IPetAuctionSource>();
            var exact = await FindExact(source, request, gone);
            var cheapest = await CheapestOrNull(source, request, gone);
            if (exact == null)
                return cheapest;
            var others = cheapest ?? new List<AuctionCandidate>();
            return others.Where(c => c.Uuid != exact.Uuid).Prepend(exact).Take(MaxCandidates).ToList();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "could not look up auctions for {tag} {tier}", request.Tag, request.Tier);
            return null;
        }
    }

    /// <summary>The cheapest list, null when the lookup failed (the caller decides whether the exact auction is enough).</summary>
    private async Task<List<AuctionCandidate>> CheapestOrNull(IPetAuctionSource source, BuyRequest request, IReadOnlyCollection<string> gone)
    {
        try
        {
            return await source.Cheapest(request.Tag, request.Tier, socket.SessionInfo.McUuid, MaxCandidates, gone);
        }
        catch (Exception e)
        {
            if (request.AuctionUuid == null)
                throw;
            logger.LogWarning(e, "could not look up the cheapest {tag} {tier}", request.Tag, request.Tier);
            return null;
        }
    }

    /// <summary>The requested auction, null when none was requested, it is known gone or it no longer matches.</summary>
    private async Task<AuctionCandidate> FindExact(IPetAuctionSource source, BuyRequest request, IReadOnlyCollection<string> gone)
    {
        if (request.AuctionUuid == null || gone.Contains(request.AuctionUuid))
            return null;
        try
        {
            return await source.FindActive(request.AuctionUuid, request.Tag, request.Tier, socket.SessionInfo.McUuid);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "could not look up auction {uuid}, using the cheapest", request.AuctionUuid);
            return null;
        }
    }

    private async Task OptIn()
    {
        await Say("§7Advisor display on, turn it off with /cofl op off");
        await Redraw();
    }

    /// <summary>The old hide setting would keep the display off after opting in.</summary>
    private async Task ClearHideSetting()
    {
        if (!GuideGate.IsHidden(socket))
            return;
        socket.Settings.ModSettings.HideAdvisorDisplay = false;
        socket.Settings.Changer = socket.SessionInfo.ConnectionId;
        socket.Settings.LastChanged = "modhideAdvisorDisplay";
        await socket.sessionLifesycle.SaveFlipSettings();
        guide.Slot.Refresh();
    }

    private async Task OptOut()
    {
        await guide.SetChoice(GuideChoice.Off);
        await Say("§7Advisor display off, turn it on again with /cofl op on");
    }

    private async Task ShowGoals()
    {
        if (await guide.Slot.ShowGoals())
            await Say("§7Showing your goals, switch back with /cofl op advisor");
        else
            await Say("§7You have no goals right now, create one with /cofl goal add");
    }

    private async Task ShowAdvisor()
    {
        await guide.Slot.ShowAdvisor();
        await Redraw();
    }

    private static Recommendation Find(FocusSnapshot focus, RecommendationPlan plan, OptimizeArguments args)
    {
        var all = new List<Recommendation> { focus?.Focus };
        all.AddRange(focus?.Queue ?? new List<Recommendation>());
        if (plan != null)
            all.AddRange(Enumerable.Concat(Plan(plan), plan.Companions ?? new List<Recommendation>()));
        return all.FirstOrDefault(r => r != null && r.Id == args.ItemId && r.Kind == args.Kind);
    }

    private static IEnumerable<Recommendation> Plan(RecommendationPlan plan)
        => new[] { plan.ActiveTask }.Concat(plan.Checklist ?? new()).Concat(plan.ActiveTaskAlternatives ?? new())
            .Concat(plan.Investments ?? new()).Concat(plan.Scans ?? new());

    private bool CanChange()
    {
        if (RecommendationService.CanWrite(socket.SessionInfo))
            return true;
        socket.SendMessage(new ChatPart(MinecraftSocket.COFLNET + "§cOnly verified Minecraft accounts can change what is recommended. Click to verify.",
            "/cofl verify", "Verify your Minecraft account"));
        return false;
    }

    private bool HasKind(OptimizeArguments args)
    {
        if (!string.IsNullOrEmpty(args.Kind))
            return true;
        socket.SendMessage(new ChatPart(MinecraftSocket.COFLNET + "§cMissing the kind, use the buttons of the display or see /cofl help op"));
        return false;
    }

    private async Task<string> KindName(string kind) => (await KindNames()).GetValueOrDefault(kind, kind);

    private static string UndoLine(OptimizeArguments args) => OptimizePlanView.UndoCommand(args.Kind, args.ItemId);

    private Task Say(string text, string undoCommand = null)
    {
        var parts = new List<ChatPart> { new(MinecraftSocket.COFLNET + text) };
        if (undoCommand != null)
            parts.Add(new ChatPart("§a[Undo]", undoCommand, "Show this again"));
        socket.SendMessage(parts.ToArray());
        return Task.CompletedTask;
    }

    private async Task Redraw(FocusSnapshot known = null)
    {
        try
        {
            await guide.Refresher.RefreshNow(known);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "could not refresh the advisor display");
        }
    }

    private static string Describe(TimeSpan duration)
    {
        if (duration.TotalHours >= 24)
            return $"{duration.TotalDays:0.#} days";
        if (duration.TotalMinutes >= 60)
            return $"{duration.TotalHours:0.#} hours";
        return $"{duration.TotalMinutes:0} minutes";
    }
}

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
    /// <summary>Older plans are not shown as the answer of a slow read, they would be misleading.</summary>
    internal static readonly TimeSpan MaxKnownPlanAge = TimeSpan.FromMinutes(10);
    private const string GoalCommandPrefix = "/cofl goal ";
    private readonly IMinecraftSocket socket;
    private readonly RecommendationService service;
    private readonly GuideSession guide;
    private readonly ILogger logger;
    private GuideAccess access;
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
        if (args.Verb is "claim" or "release")
        {
            await ChangeClaim(args);
            return;
        }
        if (args.ItemId.Length > 0 && !(await GuideAccess.Load(socket)).Allows(args.Kind, args.ItemId))
        {
            await Say("§7That recommendation is unavailable. Run /cofl op for the latest plan.");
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

    private async Task ChangeClaim(OptimizeArguments args)
    {
        var claims = socket.GetService<IMethodClaims>();
        try
        {
            if (args.Verb == "release")
            {
                await claims.Release(socket.UserId);
                socket.Dialog(db => db.MsgLine("§7No method reserved. §b[Choose a method]", "/cofl op"));
                return;
            }
            var name = $"{args.Kind} {args.ItemId}".Trim();
            if (name.Length == 0)
            {
                await Say("§7Use /cofl op claim <method> or click [Claim] next to an active task.");
                return;
            }
            // Only public, active methods can be reserved. Use the catalog spelling for both uniqueness checks.
            var results = await socket.GetService<TaskService>().GetResults(Player);
            var method = results.FirstOrDefault(t => t.Type == TaskType.NUMBER_0 && !t.MostlyPassive
                && t.IsAccessible && t.ProfitPerHour > 0 && t.Breakdown?.RequirementsMet != false
                && name.Equals(t.Name, StringComparison.OrdinalIgnoreCase));
            if (method == null)
            {
                await Say("§cChoose an unlocked, profitable active method from /cofl op or /cofl task.");
                return;
            }
            var (tier, expires) = await socket.sessionLifesycle.TierManager.GetCurrentTierWithExpire();
            if (tier < Shared.AccountTier.PREMIUM_PLUS || expires <= DateTime.UtcNow)
            {
                await Say("§cYou need active Premium+ to claim a method.");
                return;
            }
            if (!await claims.Claim(socket.UserId, method.Name, expires))
            {
                var current = (await claims.Owners()).FirstOrDefault(c => c.Value == socket.UserId).Key;
                if (current == null)
                    await Say("§7That method is unavailable. Choose another in /cofl op.");
                else
                    socket.Dialog(db => db.MsgLine($"§7You already claimed §f{current}§7. §b[Release first]", "/cofl op release"));
                return;
            }
            socket.Dialog(db => db.MsgLine($"§aClaimed §f{method.Name}§a through {expires:MMM d, yyyy HH:mm} UTC. Tracking stays visible. §b[Release]", "/cofl op release"));
        }
        catch (Exception e) when (e is StackExchange.Redis.RedisException or TimeoutException)
        {
            await Say("§cCould not confirm your claim. Check /cofl op before trying again.");
        }
    }

    private static bool IsOptOut(string verb) => verb is "off" or "hide";
    private static bool IsOptIn(string verb) => verb is "on" or "show";

    private Task Dispatch(OptimizeArguments args) => args.Verb switch
    {
        "" => ShowPlan(),
        "focus" => Focus(args),
        "steps" => ShowSteps(args),
        "unpin" => Unpin(),
        "skip" => Snooze(args, TimeSpan.FromMinutes(GuideDisplayRenderer.SkipMinutes)),
        "snooze" => Snooze(args, OptimizeArguments.ParseDuration(args.Duration)),
        "more" => ShowMore(args),
        "walk" => Walk(args),
        "disable" => Disable(args),
        "enable" => Enable(args),
        "undo" => Undo(args),
        "derpy" => UntilDerpy(args),
        "settings" => ShowSettings(),
        "on" or "show" => OptIn(),
        "goals" => ShowGoals(),
        "advisor" => ShowAdvisor(),
        "close" => Task.CompletedTask,
        _ => Say("§cUnknown option, see /cofl help op")
    };

    /// <summary>
    /// Shows what is ready right away (the server never waits for the task list) and, when parts are still being
    /// calculated, sends them as soon as the server has them and refreshes the HUD. A plan read slower than
    /// <see cref="GuideSession.PlanFirstAnswerDelay"/> is answered from the last known plan (or focus) marked as
    /// refreshing, and the full view follows when the read ends. Completes when the first answer is shown; the
    /// follow-up runs on its own task.
    /// </summary>
    private async Task ShowPlan()
    {
        var read = service.GetPlan(Player);
        var known = KnownPlan();
        var (completed, plan) = await WaitForPlan(read, known != null);
        access = await GuideAccess.Load(socket);
        if (completed)
        {
            ShowPlanView(plan, false);
            return;
        }
        var fallbackView = ViewText(known);
        ShowPlanView(known, true);
        _ = Task.Run(() => DeliverLatePlanSafely(read, fallbackView));
    }

    /// <summary>
    /// Whether the read finished successfully in time (its plan may be null). A read that is slow or already failed
    /// is not completed when something is known to show instead; without a fallback the read is awaited as it is.
    /// </summary>
    private async Task<(bool Completed, RecommendationPlan Plan)> WaitForPlan(Task<RecommendationPlan> read, bool hasFallback)
    {
        if (!hasFallback)
            return (true, await read);
        await Task.WhenAny(read, Task.Delay(guide.PlanFirstAnswerDelay));
        return read.IsCompletedSuccessfully ? (true, read.Result) : (false, null);
    }

    private void ShowPlanView(RecommendationPlan plan, bool refreshing)
    {
        socket.Dialog(db => BuildPlan(db, plan, refreshing));
        if (!refreshing)
            AfterFullView(plan);
    }

    private DialogBuilder BuildPlan(DialogBuilder db, RecommendationPlan plan, bool refreshing, RecommendationPlan initial = null)
    {
        var visible = access.Filter(plan);
        if (initial == null)
            OptimizePlanView.BuildPlan(db, visible, socket.FormatPrice, refreshing, access.CanClaim, access.OwnMethod);
        else
            OptimizePlanView.BuildRefined(db, visible, initial, socket.FormatPrice, access.CanClaim);
        if (plan?.ActiveTask != null && visible.ActiveTask == null)
            db.MsgLine("§b[Find other active methods]", "/cofl task unlocked");
        return db;
    }

    /// <summary>A plan that was read successfully becomes the known plan; a pending one is followed up.</summary>
    private void AfterFullView(RecommendationPlan plan)
    {
        if (plan != null)
            guide.Refresher?.RememberPlan(plan);
        var visible = access.Filter(plan);
        if (GuideRefresher.IsPending(visible))
            _ = Task.Run(() => DeliverRefinedPlanSafely(visible));
    }

    /// <summary>The rendered plan without the refreshing marker, to tell whether a follow-up adds anything.</summary>
    private string ViewText(RecommendationPlan plan)
    {
        var parts = BuildPlan(DialogBuilder.New, plan, false).Build();
        return string.Join("\n", parts.Select(p => $"{p.text}|{p.onClick}|{p.hover}"));
    }

    /// <summary>The newest plan read within <see cref="MaxKnownPlanAge"/>, else the focus it shows as a one entry plan, else nothing.</summary>
    private RecommendationPlan KnownPlan()
    {
        var refresher = guide.Refresher;
        var recent = refresher?.PlanNoOlderThan(MaxKnownPlanAge);
        if (recent != null)
            return recent;
        var focus = refresher?.LastFocus?.Focus;
        return focus == null ? null : new RecommendationPlan { Checklist = new List<Recommendation> { focus } };
    }

    private bool SessionEnded => socket.IsClosed || guide.Refresher.Stopping.IsCancellationRequested;

    private async Task DeliverLatePlanSafely(Task<RecommendationPlan> read, string fallbackView)
    {
        try
        {
            var plan = await read;
            if (SessionEnded)
                return;
            access = await GuideAccess.Load(socket);
            if (ViewText(plan) == fallbackView)
                AfterFullView(plan);
            else
                ShowPlanView(plan, false);
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "late plan read failed for {player}", Player);
            if (!SessionEnded)
                await Say("§7Could not refresh your plan, run /cofl op again in a moment");
        }
    }

    private async Task DeliverRefinedPlanSafely(RecommendationPlan initial)
    {
        try
        {
            await DeliverRefinedPlan(initial, guide.Refresher.Stopping);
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
    private async Task DeliverRefinedPlan(RecommendationPlan initial, CancellationToken stopping)
    {
        for (var attempt = 0; attempt < guide.PlanRefineAttempts; attempt++)
        {
            await Task.Delay(guide.PlanRefineDelay, stopping);
            if (socket.IsClosed)
                return;
            var plan = await ReadPlanQuietly();
            if (plan == null || GuideRefresher.IsPending(access.Filter(plan)))
                continue;
            socket.Dialog(db => BuildPlan(db, plan, false, initial));
            await guide.Refresher.RefreshNow();
            return;
        }
        await Say("§7The rest of your plan is still being calculated, run /cofl op again in a moment");
    }

    private async Task<RecommendationPlan> ReadPlanQuietly()
    {
        try
        {
            var plan = await service.GetPlan(Player);
            access = await GuideAccess.Load(socket);
            if (plan != null)
                guide.Refresher?.RememberPlan(plan);
            return plan;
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
        var raw = await service.Pin(Player, args.Kind, args.ItemId);
        var snapshot = (await GuideAccess.Load(socket)).Filter(raw);
        if (snapshot is { Pinned: true, Status: "ok", Focus: not null } && snapshot.Focus.Kind == args.Kind
            && (args.ItemId.Length == 0 || snapshot.Focus.Id == args.ItemId))
        {
            await Say($"§7Focused on §f{snapshot.Focus.Title}§7, unpin with /cofl op unpin");
            if (!BazaarOrderDisplay.Supports(socket))
                ShowFocusSteps(snapshot);
        }
        else if (snapshot is { Status: "ok" })
            socket.Dialog(db => db.MsgLine("§eCouldn't confirm that focus. §b[Current task]", "/cofl op steps"));
        else
            ShowFocusSteps(snapshot);
        await Redraw(raw);
    }

    private async Task ShowSteps(OptimizeArguments args)
    {
        if (args.Kind.Length == 0)
        {
            var current = await service.GetFocus(Player);
            var visible = await GuideAccess.Load(socket);
            if (visible.Allows(current?.Focus))
                ShowFocusSteps(current);
            else
            {
                var plan = await service.GetPlan(Player);
                ShowFocusSteps((await GuideAccess.Load(socket)).Filter(current, plan));
            }
            return;
        }
        if (args.ItemId.Length == 0)
        {
            await Say("§cUse /cofl op steps for your current task, or select [Steps] in the plan");
            return;
        }
        var item = await FindForDetails(args);
        if (item == null)
        {
            await Say("§7That recommendation is unavailable. Run /cofl op for the latest plan.");
            return;
        }
        socket.Dialog(db => OptimizePlanView.BuildSteps(db, item));
    }

    private void ShowFocusSteps(FocusSnapshot snapshot)
    {
        if (snapshot == null || GuideRefresher.IsUnavailable(snapshot))
            socket.Dialog(db => db.MsgLine("§eCouldn't load the current task. §b[Retry]", "/cofl op steps"));
        else if (snapshot is { Status: "ok", Focus: not null })
            socket.Dialog(db => OptimizePlanView.BuildSteps(db, snapshot.Focus));
        else
        {
            var line = GuideDisplayRenderer.IdleLine(snapshot);
            socket.Dialog(db => db.MsgLine(line.Text, line.OnClick, line.Hover));
        }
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
        var name = await KindName(args.Kind);
        await Say(WasDefaultOff(args.Kind) ? $"§7Now suggesting §f{name}" : $"§7Suggesting §f{name}§7 again");
        await Redraw();
    }

    /// <summary>Whether the last plan listed the kind as off by default, so enabling it is new rather than "again".</summary>
    private bool WasDefaultOff(string kind)
        => guide.Refresher?.LastPlan?.Suppressed?.Any(s => s.Kind == kind && s.Reason == OptimizePlanView.DefaultOffReason) == true;

    private async Task Undo(OptimizeArguments args)
    {
        if (!CanChange() || !HasKind(args))
            return;
        await service.ClearPreference(Player, args.Kind, args.ItemId);
        await Say("§7Shown again");
        await Redraw();
    }

    /// <summary>Hides the minion collect item until Derpy takes office; only minions that overflow before then stay.</summary>
    private async Task UntilDerpy(OptimizeArguments args)
    {
        if (!CanChange() || !HasKind(args))
            return;
        if (!args.Kind.Equals(RecommendationService.DerpyKind, StringComparison.OrdinalIgnoreCase) || args.ItemId.Length > 0)
        {
            await Say("§cOnly minion collecting can wait for Derpy");
            return;
        }
        RecommendationPreferences preferences;
        try
        {
            preferences = await service.SnoozeUntilDerpy(Player);
        }
        catch (CoflnetException e) when (e.Slug == RecommendationService.NoDerpyTermSlug)
        {
            await Say("§cNo Derpy term is scheduled right now");
            return;
        }
        await Say($"§7Waiting for Derpy{TakesOfficeText(preferences)}. Only minions that would overflow before then are shown, with how much to take. §8",
            GuideDisplayRenderer.ResumeCollectCommand);
        await Redraw();
    }

    private static string TakesOfficeText(RecommendationPreferences preferences)
    {
        var until = preferences?.Entries?.FirstOrDefault(e => e.ItemId == RecommendationService.DerpyItemId)?.SnoozedUntil;
        return until == null ? "" : $" (takes office {OptimizePlanView.FormatDate(until.Value)} UTC if elected)";
    }

    private async Task ShowSettings()
    {
        var preferences = service.GetPreferences(Player);
        var names = KindNames();
        var entries = (await preferences)?.Entries ?? new List<RecommendationPreference>();
        var kindNames = await names;
        var visible = await GuideAccess.Load(socket);
        socket.Dialog(db => OptimizePlanView.BuildSettings(db, entries.Where(e => visible.Allows(e.Kind, e.ItemId)), kindNames, DateTime.UtcNow));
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
        access = await GuideAccess.Load(socket);
        if (!access.Allows(args.Kind, args.ItemId))
        {
            await Say("§7That recommendation is unavailable. Run /cofl op for the latest plan.");
            return;
        }
        var (focusResult, planResult, name) = (access.Filter(await focus), access.Filter(await plan), await kindName);
        var found = Find(focusResult, planResult, args)
            ?? focusResult?.Queue?.FirstOrDefault(item => item?.Id == args.ItemId && item.Kind == args.Kind);
        socket.Dialog(db => MoreMenu(db, args, name, found, focusResult, planResult?.Suppressed?.Count ?? 0));
    }

    private DialogBuilder MoreMenu(DialogBuilder db, OptimizeArguments args, string kindName,
        Recommendation found, FocusSnapshot focus, int hidden)
    {
        var target = $"{args.Kind} {args.ItemId}".TrimEnd();
        db.MsgLine($"§6{found?.Title ?? args.ItemId}");
        foreach (var line in GuideDisplayRenderer.PassiveDetailLines(found, socket.FormatPrice))
            db.MsgLine(line);
        if (GuideDisplayRenderer.IsSafeTarget(found))
            Button(db, "Steps", $"steps {target}", "See the steps and tools in chat", "§b");
        Button(db, "Until tomorrow", $"snooze {target} 1d", "Hide this for 24 hours", "§e");
        Button(db, $"Never suggest {kindName}", $"disable {args.Kind}", "Turn this kind off, undo it in /cofl op settings", "§c");
        if (found?.Kind == "active_task" && access.CanClaim && GuideDisplayRenderer.IsSafeId(found.TaskName))
            Button(db, "Claim", $"claim {found.TaskName}", "Keep this method out of other players' recommendations", "§a");
        if (found?.Actions?.Any(a => a?.Id == RecommendationService.UntilDerpyAction) == true)
            Button(db, "Until Derpy", $"derpy {RecommendationService.DerpyKind}", "Hide this until Derpy takes office, minions that overflow before then stay", "§b");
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
        var found = await FindForDetails(args);
        var command = GuideDisplayRenderer.SafeClick(found?.StartAsGoal);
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

    // Queue entries only carry a preview. Steps and walk-throughs need the full recommendation.
    private async Task<Recommendation> FindForDetails(OptimizeArguments args)
    {
        var focus = await service.GetFocus(Player);
        var item = Find(focus, null, args) ?? Find(null, await service.GetPlan(Player), args);
        return (await GuideAccess.Load(socket)).Allows(item) ? item : null;
    }

    private static Recommendation Find(FocusSnapshot focus, RecommendationPlan plan, OptimizeArguments args)
    {
        bool Matches(Recommendation item) => item != null && item.Id == args.ItemId && item.Kind == args.Kind;
        if (focus?.Status == "ok" && Matches(focus.Focus))
            return focus.Focus;
        return plan == null ? null : Plan(plan).FirstOrDefault(Matches);
    }

    private static IEnumerable<Recommendation> Plan(RecommendationPlan plan)
        => new[] { plan.ActiveTask }.Concat(plan.Checklist ?? new()).Concat(plan.ActiveTaskAlternatives ?? new())
            .Concat(plan.Investments ?? new()).Concat(plan.Scans ?? new()).Concat(plan.Companions ?? new());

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

using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>The advisor parts of one mod session: the slot 3 arbiter and its refresher.</summary>
public class GuideSession
{
    public GuideSlot Slot { get; }
    public GuideRefresher Refresher { get; }
    /// <summary>The opt-in choice, null until it is loaded: the advisor stays inactive until then.</summary>
    public GuideChoice? Choice { get; private set; }

    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(5);
    private readonly IGuideChoiceStore choices;
    private readonly ILogger logger;
    private readonly Func<DateTime> clock;
    private readonly object sync = new();
    private Task loading;
    /// <summary>How long <c>/cofl op</c> waits for the plan before it answers from what the session already knows.</summary>
    internal TimeSpan PlanFirstAnswerDelay { get; set; } = TimeSpan.FromMilliseconds(700);
    /// <summary>Wait between reads of a plan the server is still refining after <c>/cofl op</c> showed it.</summary>
    internal TimeSpan PlanRefineDelay { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>Reads before the user is told to ask again (about 15 s with the default delay).</summary>
    internal int PlanRefineAttempts { get; set; } = 5;

    /// <summary>The mod session closed: stops the delayed follow-ups.</summary>
    public void Close() => Refresher?.Stop();

    /// <summary>A settings outage must not be hammered by every eligible session: 1 min, doubling up to 30 min.</summary>
    public RefreshBackoff ChoiceBackoff { get; } = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));

    public GuideSession(GuideSlot slot, GuideRefresher refresher, IGuideChoiceStore choices = null, ILogger logger = null,
        Func<DateTime> clock = null)
    {
        Slot = slot;
        Refresher = refresher;
        this.choices = choices;
        this.logger = logger ?? NullLogger.Instance;
        this.clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>The session's instance, created on first use.</summary>
    public static GuideSession For(IMinecraftSocket socket)
    {
        var info = socket.SessionInfo;
        if (info.Guide != null)
            return info.Guide;
        var created = Create(socket);
        return Interlocked.CompareExchange(ref info.Guide, created, null) ?? created;
    }

    /// <summary>Activity the session already receives (chat, tab, scoreboard, purse, bazaar orders) pulls a fresh focus snapshot, debounced.</summary>
    public static void NotifyActivity(IMinecraftSocket socket, McCommand command)
    {
        if (!IsActivityCommand(command) || !GuideGate.IsEligible(socket))
            return;
        var guide = For(socket);
        _ = guide.EnsureChoiceLoaded();
        if (GuideGate.IsActive(socket))
            guide.Refresher.OnActivity();
    }

    /// <summary>
    /// The session connected and its account is known: loads the opt-in choice and, when the advisor is active, starts the
    /// first refresh right away instead of waiting for the first activity. Debounce and single flight make an activity
    /// arriving meanwhile a no-op. Sessions that are not eligible create nothing.
    /// </summary>
    public static Task WarmOnConnect(IMinecraftSocket socket)
    {
        // not eligible yet while the account verification is still running is fine: the first activity takes over then
        if (!GuideGate.IsEligible(socket))
            return Task.CompletedTask;
        return For(socket).Warm();
    }

    /// <summary>Loads the choice (which refreshes once it is loaded and active) and refreshes when it was loaded already.</summary>
    internal async Task Warm()
    {
        await EnsureChoiceLoaded();
        Refresher?.OnActivity();
    }

    /// <summary>
    /// SkyUserState re-evaluated the focus after a player update and it changed: refresh right away. Only sessions
    /// that already run the advisor react; nothing is created for the others.
    /// </summary>
    public static void OnFocusChanged(IMinecraftSocket socket, long revision)
    {
        var guide = socket.SessionInfo?.Guide;
        if (guide == null || !GuideGate.IsActive(socket))
            return;
        guide.Refresher.OnPush(revision);
    }

    /// <summary>Slot 3 belongs to the slot arbiter. The goal display passes through unchanged until the user opted in.</summary>
    public static void OnGoalDisplay(IMinecraftSocket socket, JObject display)
    {
        var eligible = GuideGate.IsEligible(socket);
        var guide = socket.SessionInfo.Guide;
        if (guide == null && !eligible)
        {
            if (BazaarOrderDisplay.Supports(socket))
                socket.Send(Response.Create("infoDisplay", display.ToObject<InfoDisplay>()));
            return;
        }
        guide ??= For(socket);
        guide.Slot.OnGoalDisplay(display);
        if (eligible)
            _ = guide.EnsureChoiceLoaded();
    }

    /// <summary>
    /// Reads the opt-in choice once per session (the only settings read the advisor does for users that never opted in).
    /// A failed or slow read is retried after a minute and keeps the advisor inactive meanwhile.
    /// </summary>
    public Task EnsureChoiceLoaded()
    {
        if (choices == null)
            return Task.CompletedTask;
        lock (sync)
        {
            if (Choice != null || (loading != null && !loading.IsCompleted))
                return loading ?? Task.CompletedTask;
            if (ChoiceBackoff.IsWaiting(clock()))
                return Task.CompletedTask;
            return loading = LoadChoice();
        }
    }

    private async Task LoadChoice()
    {
        try
        {
            var loaded = await choices.LoadChoice().WaitAsync(LoadTimeout);
            // a choice the user made while the read was running wins
            Choice ??= loaded;
            ChoiceBackoff.Succeeded();
        }
        catch (Exception e)
        {
            ChoiceBackoff.Failed(clock());
            logger.LogWarning(e, "could not load the advisor opt-in, keeping the advisor off");
            return;
        }
        await ApplyChoiceSafely();
        // the activity that triggered the load was dropped while the choice was unknown
        Refresher?.OnActivity();
    }

    private async Task ApplyChoiceSafely()
    {
        try
        {
            await ApplyChoice();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "could not apply the loaded advisor opt-in");
        }
    }

    /// <summary>The user opts in or out: remembered for the session and saved, and the slot follows right away.</summary>
    public async Task SetChoice(GuideChoice choice)
    {
        if (Choice == choice)
            return;
        Choice = choice;
        await ApplyChoice();
        await Save(choice);
    }

    private async Task Save(GuideChoice choice)
    {
        if (choices == null)
            return;
        try
        {
            await choices.SaveChoice(choice);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "could not save the advisor opt-in");
        }
    }

    /// <summary>Opted out gives the slot back to the goals, opted in loads the source and shows the advisor.</summary>
    private async Task ApplyChoice()
    {
        if (Choice != GuideChoice.Off)
            await Slot.EnsureSourceLoaded();
        Slot.Refresh();
    }

    internal static bool IsActivityCommand(McCommand command)
        => command is ChatBatchCommand or UploadTabCommand or UploadScoreboardCommand or UpdatePurseCommand or UploadBazaarOrders;

    /// <summary>The user is creating a goal in game: the slot shows it as soon as its display arrives.</summary>
    public static void ExpectGoal(IMinecraftSocket socket)
    {
        if (GuideGate.IsActive(socket))
            For(socket).Slot.ExpectGoal();
    }

    private static GuideSession Create(IMinecraftSocket socket)
    {
        var logger = socket.GetService<ILogger<GuideRefresher>>() ?? NullLogger<GuideRefresher>.Instance;
        var store = new SettingsGuideSourceStore(socket);
        var slot = new GuideSlot(socket, () => GuideGate.IsActive(socket), store, logger: logger);
        var refresher = new GuideRefresher(socket, slot, () => socket.GetService<RecommendationService>(), () => GuideGate.IsActive(socket), logger: logger);
        return new GuideSession(slot, refresher, store, logger);
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>
/// Pulls the focus snapshot into the advisor display. Triggered by activity the session already receives
/// (debounced) and at the plan's next event. Never blocks the caller: the work runs on its own task.
/// Failures back off exponentially (focus and plan separately) so an outage is not hammered by every session.
/// </summary>
public class GuideRefresher
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PlanInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NowWait = TimeSpan.FromSeconds(10);

    private readonly IMinecraftSocket socket;
    private readonly GuideSlot slot;
    private readonly Func<RecommendationService> service;
    private readonly Func<bool> isActive;
    private readonly Func<DateTime> clock;
    private readonly ILogger logger;
    private readonly SemaphoreSlim running = new(1, 1);
    private DateTime lastStartedAt;
    private DateTime lastPlanAt;
    private DateTime? nextEventAt;
    private long? lastRevision;
    private string lastHash;

    public GuideRefresher(IMinecraftSocket socket, GuideSlot slot, Func<RecommendationService> service,
        Func<bool> isActive, Func<DateTime> clock = null, ILogger logger = null)
    {
        this.socket = socket;
        this.slot = slot;
        this.service = service;
        this.isActive = isActive;
        this.clock = clock ?? (() => DateTime.UtcNow);
        this.logger = logger ?? NullLogger.Instance;
    }

    public RefreshBackoff FocusBackoff { get; } = new();
    public RefreshBackoff PlanBackoff { get; } = new();

    /// <summary>Completes when the last started background refresh finished (used by tests).</summary>
    public Task Idle { get; private set; } = Task.CompletedTask;

    /// <summary>Called for chat, tab, scoreboard, purse and bazaar activity. Returns whether a refresh was started.</summary>
    public bool OnActivity()
    {
        if (!isActive() || clock() - lastStartedAt < MinInterval || FocusBackoff.IsWaiting(clock()))
            return false;
        if (!running.Wait(0))
            return false;
        lastStartedAt = clock();
        Idle = Task.Run(() => RunAndRelease());
        return true;
    }

    /// <summary>Called on the ping: a due plan event or a missing display triggers a refresh. Never blocks.</summary>
    public bool Tick()
    {
        var due = nextEventAt != null && nextEventAt <= clock();
        if (!due && slot.HasAdvisor)
            return false;
        // cleared before the run starts, so an event the run learns is not overwritten
        var previous = nextEventAt;
        nextEventAt = null;
        if (OnActivity())
            return true;
        nextEventAt ??= previous;
        return false;
    }

    /// <summary>Refreshes right away (after a change), waiting for a running refresh; skipped when it does not finish in time.</summary>
    public async Task RefreshNow(FocusSnapshot known = null)
    {
        if (!isActive())
            return;
        if (!await running.WaitAsync(NowWait))
            return;
        try
        {
            lastStartedAt = clock();
            await Refresh(known);
        }
        finally { running.Release(); }
    }

    private async Task RunAndRelease()
    {
        try
        {
            await Refresh(null);
        }
        catch (Exception e)
        {
            LogFailure(e, "refresh", FocusBackoff);
        }
        finally { running.Release(); }
    }

    private async Task Refresh(FocusSnapshot known)
    {
        await slot.EnsureSourceLoaded();
        var player = socket.SessionInfo.McName;
        var snapshot = known ?? await GetFocus(player);
        Apply(snapshot);
        await LearnNextEvent(player);
    }

    private async Task<FocusSnapshot> GetFocus(string player)
    {
        try
        {
            var snapshot = await service().GetFocus(player)
                ?? throw new InvalidOperationException("the recommendation service returned no focus snapshot");
            FocusBackoff.Succeeded();
            slot.ConfirmAdvisorFresh();
            return snapshot;
        }
        catch
        {
            FocusBackoff.Failed(clock());
            throw;
        }
    }

    private void Apply(FocusSnapshot snapshot)
    {
        var dto = GuideDisplayRenderer.Render(snapshot, socket.FormatPrice);
        var hash = GuideDisplayRenderer.Hash(dto);
        if (snapshot.Revision == lastRevision && hash == lastHash)
            return;
        lastRevision = snapshot.Revision;
        lastHash = hash;
        slot.SetAdvisor(dto, GuideDisplayRenderer.Summary(snapshot, socket.FormatPrice));
    }

    private async Task LearnNextEvent(string player)
    {
        if (clock() - lastPlanAt < PlanInterval || PlanBackoff.IsWaiting(clock()))
            return;
        lastPlanAt = clock();
        try
        {
            nextEventAt = (await service().GetPlan(player)).NextEventAt;
            PlanBackoff.Succeeded();
        }
        catch (Exception e)
        {
            PlanBackoff.Failed(clock());
            LogFailure(e, "plan lookup", PlanBackoff);
        }
    }

    /// <summary>One warning per failure; the stack trace only for the first failure of a streak.</summary>
    private void LogFailure(Exception e, string what, RefreshBackoff backoff)
    {
        var player = socket.SessionInfo.McName;
        if (backoff.Failures == 1)
            logger.LogWarning(e, "advisor {what} failed for {player}, waiting {wait}", what, player, backoff.Current);
        else
            logger.LogWarning("advisor {what} failed for {player} again ({error}), waiting {wait}", what, player, e.Message, backoff.Current);
    }
}

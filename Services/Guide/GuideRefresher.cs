using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>
/// Pulls the focus snapshot into the advisor display. Triggered by activity the session already receives
/// (debounced), at the plan's next event, by a "focus changed" push from SkyUserState (right away, see
/// <see cref="OnPush"/>) and, while the plan is still being refined server side, a few seconds later
/// (<see cref="RefineDelay"/>). Never blocks the caller: the work runs on its own task.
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
    private readonly object sync = new();
    private bool followUp;
    private int refinements;
    private readonly CancellationTokenSource stopping = new();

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

    /// <summary>Wait before re-reading a plan that the server was still refining ("pending" providers).</summary>
    internal TimeSpan RefineDelay { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>How often a still pending plan is re-read before the regular triggers take over again.</summary>
    internal const int MaxRefinements = 3;

    /// <summary>Called at named points of the start/follow-up handshake, so tests can force an interleaving.</summary>
    internal Action<string> TestProbe { get; set; }

    /// <summary>Cancelled when the mod session closes: delayed follow-ups end instead of waiting it out.</summary>
    public CancellationToken Stopping => stopping.Token;

    /// <summary>The session closed. Idempotent; the token source is not disposed so late readers never throw.</summary>
    public void Stop() => stopping.Cancel();

    /// <summary>Called for chat, tab, scoreboard, purse and bazaar activity. Returns whether a refresh was started.</summary>
    public bool OnActivity()
    {
        if (!isActive() || clock() - lastStartedAt < MinInterval || FocusBackoff.IsWaiting(clock()))
            return false;
        return TryStart();
    }

    /// <summary>
    /// SkyUserState published a new focus revision: refresh now, without the activity debounce. Ignored for the
    /// revision already shown and while focus reads back off. A push during a running refresh is not dropped: one more
    /// refresh follows it (a burst coalesces into that one).
    /// </summary>
    public bool OnPush(long revision)
    {
        if (!isActive() || revision == lastRevision || FocusBackoff.IsWaiting(clock()))
            return false;
        return TryStart();
    }

    /// <summary>
    /// Starts a background refresh, or leaves a follow-up for the running one. The follow-up is marked before trying
    /// to start: a runner releasing between a failed start and a later mark would otherwise find nothing and stop,
    /// losing the push. When this call starts the run itself, its own mark is cleared.
    /// </summary>
    private bool TryStart()
    {
        lock (sync)
            followUp = true;
        if (!running.Wait(0))
        {
            TestProbe?.Invoke("start-failed");
            return false;
        }
        lock (sync)
            followUp = false;
        lastStartedAt = clock();
        Idle = Task.Run(() => RunAndRelease());
        return true;
    }

    /// <summary>Runs the follow-up a push asked for while the last refresh was running.</summary>
    private void StartFollowUp()
    {
        lock (sync)
        {
            if (!followUp)
                return;
            followUp = false;
        }
        if (isActive() && !FocusBackoff.IsWaiting(clock()))
            TryStart();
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
        StartFollowUp();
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
        StartFollowUp();
        TestProbe?.Invoke("followup-checked");
    }

    private async Task Refresh(FocusSnapshot known)
    {
        await slot.EnsureSourceLoaded();
        var player = socket.SessionInfo.McName;
        // the plan only learns the next event, so it runs next to the focus and never delays the display
        var plan = LearnNextEvent(player);
        try
        {
            var snapshot = known ?? await GetFocus(player);
            Apply(snapshot);
        }
        finally
        {
            // keeps the single flight: the next refresh starts after this plan read ended
            await plan;
        }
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
            var plan = await service().GetPlan(player);
            nextEventAt = plan.NextEventAt;
            PlanBackoff.Succeeded();
            FollowRefinement(plan);
        }
        catch (Exception e)
        {
            PlanBackoff.Failed(clock());
            LogFailure(e, "plan lookup", PlanBackoff);
        }
    }

    /// <summary>
    /// A plan whose task list is still being computed (requests never wait for it) is read again after
    /// <see cref="RefineDelay"/>, at most <see cref="MaxRefinements"/> times in a row, so the "Next task" line follows
    /// the refined ranking without waiting for the next activity. The focus itself stays (SkyUserState keeps it).
    /// </summary>
    private void FollowRefinement(RecommendationPlan plan)
    {
        if (!IsPending(plan))
        {
            refinements = 0;
            return;
        }
        if (refinements++ >= MaxRefinements)
            return;
        lastPlanAt = default;
        _ = RefineLater();
    }

    private async Task RefineLater()
    {
        try
        {
            await Task.Delay(RefineDelay, stopping.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (isActive() && !FocusBackoff.IsWaiting(clock()))
            TryStart();
    }

    /// <summary>Some provider of the plan is still running in the server's background build.</summary>
    public static bool IsPending(RecommendationPlan plan)
        => plan?.ProviderStatus?.Any(s => s.State == PendingState) == true;

    /// <summary>SkyUserState <c>ProviderStates.Pending</c>.</summary>
    public const string PendingState = "pending";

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

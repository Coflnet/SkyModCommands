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
    private readonly GuideHighlights highlights;
    private readonly SemaphoreSlim running = new(1, 1);
    private DateTime lastStartedAt;
    // lastPlanAt, nextEventAt and refinements are read and written by the refresh runs, the plan continuation and the ping: only under sync
    private DateTime lastPlanAt;
    private DateTime? nextEventAt;
    // when the shown item asked to be pulled again (its server cache or throttle ends); only ever in the future
    private DateTime? focusRefreshAt;
    private long? lastRevision;
    private string lastHash;
    private readonly object sync = new();
    private bool followUp;
    private int refinements;
    private int unavailableRetries;
    private bool retriesExhausted;
    private Task planRead = Task.CompletedTask;
    private readonly CancellationTokenSource stopping = new();

    public GuideRefresher(IMinecraftSocket socket, GuideSlot slot, Func<RecommendationService> service,
        Func<bool> isActive, Func<DateTime> clock = null, ILogger logger = null)
    {
        this.socket = socket;
        this.slot = slot;
        this.service = service;
        this.isActive = isActive;
        this.clock = clock ?? (() => DateTime.UtcNow);
        highlights = new GuideHighlights(socket, this.clock);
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

    private sealed record PlanRead(RecommendationPlan Plan, DateTime At);
    private volatile PlanRead lastPlanRead;

    /// <summary>The newest plan read, kept so <c>/cofl op</c> can answer from it while a fresh read is slow.</summary>
    public RecommendationPlan LastPlan => lastPlanRead?.Plan;

    /// <summary>Remembers a successfully read plan (also the ones <c>/cofl op</c> read itself).</summary>
    public void RememberPlan(RecommendationPlan plan) => lastPlanRead = new PlanRead(plan, clock());

    /// <summary>The newest plan, null when none was read within <paramref name="maxAge"/>.</summary>
    public RecommendationPlan PlanNoOlderThan(TimeSpan maxAge)
    {
        var read = lastPlanRead;
        return read != null && clock() - read.At <= maxAge ? read.Plan : null;
    }

    /// <summary>The focus snapshot shown last.</summary>
    public FocusSnapshot LastFocus { get; private set; }

    /// <summary>Called on the ping: a due plan event or a missing display triggers a refresh. Never blocks.</summary>
    public bool Tick()
    {
        if (!TryTakeNextEvent(out var previous, out var previousRefreshAt))
            return false;
        if (OnActivity())
            return true;
        lock (sync)
        {
            nextEventAt ??= previous;
            focusRefreshAt ??= previousRefreshAt;
        }
        return false;
    }

    /// <summary>
    /// Whether the ping should refresh: the plan event is due or the display is missing. The event is cleared before the
    /// run starts, so an event the run learns is not overwritten.
    /// </summary>
    private bool TryTakeNextEvent(out DateTime? previous, out DateTime? previousRefreshAt)
    {
        var hasAdvisor = slot.HasAdvisor;
        lock (sync)
        {
            previous = nextEventAt;
            previousRefreshAt = focusRefreshAt;
            var eventDue = nextEventAt != null && nextEventAt <= clock();
            var refreshDue = focusRefreshAt != null && focusRefreshAt <= clock();
            if (!eventDue && !refreshDue && hasAdvisor)
                return false;
            // only what is due is consumed, a later plan event must survive a refresh the focus asked for
            if (eventDue)
                nextEventAt = null;
            if (refreshDue)
                focusRefreshAt = null;
            return true;
        }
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
        Task ownPlanRead;
        try
        {
            await Refresh(null);
        }
        catch (Exception e)
        {
            LogFailure(e, "refresh", FocusBackoff);
        }
        finally
        {
            // taken before the release: the next run replaces the field
            ownPlanRead = planRead;
            running.Release();
        }
        StartFollowUp();
        TestProbe?.Invoke("followup-checked");
        // the plan read outlives the lock (a focus push must not wait behind it) but still ends this run's Idle
        await ownPlanRead;
    }

    private async Task Refresh(FocusSnapshot known)
    {
        await slot.EnsureSourceLoaded();
        var player = socket.SessionInfo.McName;
        // the plan only learns the next event, so it runs next to the focus and never delays the display
        // The lock is released once the focus is applied, a slow plan read must not queue a focus push behind it.
        // The plan never touches the display, so it cannot overwrite a newer focus.
        planRead = LearnNextEvent(player);
        try
        {
            var snapshot = known ?? await service().GetFocus(player)
                ?? throw new InvalidOperationException("the recommendation service returned no focus snapshot");
            var access = await GuideAccess.Load(socket);
            FocusBackoff.Succeeded();
            slot.ConfirmAdvisorFresh();
            ApplyVisible(snapshot, access);
        }
        catch
        {
            // The ping consumed the scheduled claim check. Retry after backoff even if the player stays idle.
            var retryAt = clock() + FocusBackoff.Failed(clock());
            lock (sync)
                focusRefreshAt = retryAt;
            throw;
        }
    }

    // A reservation or downgrade can hide the existing display without changing PlayerState's revision.
    internal async Task Restrict(GuideAccess access, bool downgrade = false)
    {
        // Wait for any pre-claim snapshot in flight, including the first one of a new session.
        await running.WaitAsync();
        try
        {
            if (LastFocus is { } current && !access.Allows(current))
                ApplyVisible(current, access, downgrade);
        }
        finally { running.Release(); }
        StartFollowUp();
    }

    private void ApplyVisible(FocusSnapshot snapshot, GuideAccess access, bool downgrade = false)
    {
        // A downgrade only removes upgrades. Don't restore any previously filtered methods from the raw plan.
        var visible = access.Filter(snapshot, downgrade ? null : PlanNoOlderThan(PlanInterval));
        Apply(visible);
        // Also pick up expiry and missed Pub/Sub events for an idle player before the HUD is re-sent.
        if (visible != snapshot || IsMethod(snapshot.Focus) || snapshot.Queue?.Any(IsMethod) == true)
        {
            var checkAt = clock() + PlanInterval;
            lock (sync)
                if (focusRefreshAt == null || focusRefreshAt > checkAt)
                    focusRefreshAt = checkAt;
        }

        static bool IsMethod(Recommendation item) => item?.TaskName != null || item?.Kind == "active_task";
    }

    private void Apply(FocusSnapshot snapshot)
    {
        var exhausted = FollowUnavailableFocus(snapshot);
        RememberRefreshAt(snapshot);
        var dto = GuideDisplayRenderer.Render(snapshot, socket.FormatPrice, exhausted);
        var hash = GuideDisplayRenderer.Hash(dto);
        LastFocus = snapshot;
        if (snapshot.Revision == lastRevision && hash == lastHash)
        {
            highlights.Update(snapshot, slot.IsShowingAdvisor);
            return;
        }
        lastRevision = snapshot.Revision;
        lastHash = hash;
        slot.SetAdvisor(dto, GuideDisplayRenderer.Summary(snapshot, socket.FormatPrice, exhausted));
        highlights.Update(snapshot, slot.IsShowingAdvisor);
    }

    /// <summary>
    /// The shown item says when it should be pulled again (a throttle or cache end); the ping takes it like a plan event,
    /// so it is debounced by <see cref="MinInterval"/>. A time that has passed is ignored, the server would otherwise
    /// make every ping pull again.
    /// </summary>
    private void RememberRefreshAt(FocusSnapshot snapshot)
    {
        var at = snapshot?.Focus?.RefreshAt;
        lock (sync)
            focusRefreshAt = at > clock() ? at : null;
    }

    /// <summary>
    /// A snapshot the server could not answer yet (its replica has no plan; the build runs in the background, nothing
    /// pushes when it finishes) is read again after <see cref="RefineDelay"/>, at most <see cref="MaxRefinements"/> times
    /// in a row, whichever path delivered it (<see cref="RefreshNow"/> included). The budget is its own (independent of
    /// the plan refinements) and starts over with every applied snapshot. Returns whether the retries ran out, which
    /// the display shows as a neutral line instead of "working".
    /// </summary>
    private bool FollowUnavailableFocus(FocusSnapshot snapshot)
    {
        bool retry, exhausted;
        lock (sync)
        {
            retry = TakeUnavailableRetry(IsUnavailable(snapshot));
            exhausted = retriesExhausted;
        }
        if (retry)
            _ = RefineLater();
        return exhausted;
    }

    private bool TakeUnavailableRetry(bool unavailable)
    {
        if (!unavailable)
        {
            unavailableRetries = 0;
            retriesExhausted = false;
            return false;
        }
        retriesExhausted = unavailableRetries >= MaxRefinements;
        if (retriesExhausted)
            return false;
        unavailableRetries++;
        return true;
    }

    /// <summary>No focus although the server did not say that there is nothing to do (idle) or that the pin is finished (done).</summary>
    internal static bool IsUnavailable(FocusSnapshot snapshot)
        => snapshot != null && (snapshot.Status == "unavailable" || (snapshot.Focus == null && snapshot.Status is not ("idle" or "done" or "ok")));

    private async Task LearnNextEvent(string player)
    {
        if (!TryClaimPlanRead())
            return;
        try
        {
            var plan = await service().GetPlan(player);
            lock (sync)
                nextEventAt = plan.NextEventAt;
            RememberPlan(plan);
            PlanBackoff.Succeeded();
            FollowRefinement(plan);
        }
        catch (Exception e)
        {
            PlanBackoff.Failed(clock());
            LogFailure(e, "plan lookup", PlanBackoff);
        }
    }

    private bool TryClaimPlanRead()
    {
        lock (sync)
        {
            if (clock() - lastPlanAt < PlanInterval || PlanBackoff.IsWaiting(clock()))
                return false;
            lastPlanAt = clock();
            return true;
        }
    }

    /// <summary>
    /// A plan whose task list is still being computed (requests never wait for it) is read again after
    /// <see cref="RefineDelay"/>, at most <see cref="MaxRefinements"/> times in a row, so the "Next task" line follows
    /// the refined ranking without waiting for the next activity. The focus itself stays (SkyUserState keeps it).
    /// </summary>
    private void FollowRefinement(RecommendationPlan plan)
    {
        if (!TryScheduleRefinement(plan))
            return;
        _ = RefineLater();
    }

    private bool TryScheduleRefinement(RecommendationPlan plan)
    {
        lock (sync)
        {
            if (!IsPending(plan))
            {
                refinements = 0;
                return false;
            }
            if (refinements++ >= MaxRefinements)
                return false;
            lastPlanAt = default;
            return true;
        }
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

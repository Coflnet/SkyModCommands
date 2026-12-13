using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared.Goals;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>
/// The only writer of HUD slot 3. The goal guide (pushed by SkyApi, intercepted in <see cref="ModUserMessageHandler"/>)
/// and the advisor display both deliver their latest content here and the slot shows the chosen one, so they
/// never overwrite each other. Without the advisor (old mod, hidden, no Premium) the goal display passes through unchanged.
/// </summary>
public class GuideSlot
{
    /// <summary>Re-send before the 600 s lifetime of the display lapses.</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(420);
    private static readonly TimeSpan GoalWait = TimeSpan.FromSeconds(30);
    /// <summary>Without a successful snapshot for this long the advisor content is dropped (SkyUserState outage).</summary>
    public static readonly TimeSpan AdvisorMaxAge = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DefaultLoadTimeout = TimeSpan.FromSeconds(5);
    public const string AdvisorCommand = "/cofl op advisor";

    private const string CancelPrefix = "/cofl goal cancel ";
    private const string GoalCommandPrefix = "/cofl goal ";

    private readonly IMinecraftSocket socket;
    private readonly Func<bool> isEnabled;
    private readonly Func<DateTime> clock;
    private readonly IGuideSourceStore store;
    private readonly ILogger logger;
    private readonly TimeSpan loadTimeout;
    private readonly object sync = new();
    private JObject goalDisplay;
    private InfoDisplayDto advisorDisplay;
    private string advisorSummary = "nothing right now";
    private string lastPayload;
    private DateTime lastSentAt;
    private DateTime advisorFreshAt;
    private DateTime awaitingGoalUntil;
    private HashSet<string> goalIdsBeforeWait = new();
    private bool pendingClear;
    private bool returnWhenGoalEnds;
    private string handOffGoalId;
    private bool sourceReady;
    private bool decided;
    private Task loading;

    public GuideSlot(IMinecraftSocket socket, Func<bool> isEnabled, IGuideSourceStore store = null, Func<DateTime> clock = null,
        ILogger logger = null, TimeSpan? loadTimeout = null)
    {
        this.logger = logger ?? NullLogger.Instance;
        this.loadTimeout = loadTimeout ?? DefaultLoadTimeout;
        this.socket = socket;
        this.isEnabled = isEnabled;
        this.store = store;
        this.clock = clock ?? (() => DateTime.UtcNow);
        sourceReady = store == null;
    }

    /// <summary>Goals until the user chose otherwise: that is what goal users saw before the advisor existed.</summary>
    public GuideSource Source { get; private set; } = GuideSource.Goals;
    public bool HasGoals { get { lock (sync) return goalDisplay != null; } }
    /// <summary>The advisor display is what the slot shows now (see <see cref="AdvisorIsChosen"/>).</summary>
    public bool IsShowingAdvisor
    {
        get
        {
            lock (sync)
                return AdvisorIsChosen();
        }
    }
    public bool HasAdvisor { get { lock (sync) return advisorDisplay != null; } }

    /// <summary>
    /// Loads the remembered source once. Nothing is shown (and no source decided) before it is loaded,
    /// failures keep the default.
    /// </summary>
    public Task EnsureSourceLoaded()
    {
        if (store == null)
            return Task.CompletedTask;
        lock (sync)
            return loading ??= LoadSource();
    }

    private async Task LoadSource()
    {
        GuideSource? loaded = null;
        try
        {
            loaded = await store.Load().WaitAsync(loadTimeout);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "could not load the guide slot source, using the default");
        }
        lock (sync)
        {
            if (loaded != null && !decided)
                Source = loaded.Value;
            sourceReady = true;
            var clear = pendingClear;
            pendingClear = false;
            Show(forceClear: clear);
        }
    }

    /// <summary>The goal display of SkyApi arrived (id 3). Always consumed, shown only when the slot chooses it.</summary>
    public void OnGoalDisplay(JObject display)
    {
        var persist = false;
        lock (sync)
        {
            var enabled = isEnabled();
            var cleared = IsCleared(display);
            var previousKey = GoalKey(goalDisplay);
            goalDisplay = cleared ? null : display;
            pendingClear = cleared;
            if (!enabled)
            {
                Forward(display);
                return;
            }
            persist = UpdateSourceForGoal(cleared, previousKey);
            Show(forceClear: cleared);
        }
        // the user may have opted out meanwhile: nothing is written or loaded for them then
        if (!isEnabled())
            return;
        if (persist)
            PersistSource();
        if (store != null)
            _ = EnsureSourceLoaded();
    }

    /// <summary>A new rendered advisor display; shown when the advisor is the chosen source.</summary>
    public void SetAdvisor(InfoDisplayDto display, string summary)
    {
        lock (sync)
        {
            advisorDisplay = display;
            advisorSummary = summary;
            advisorFreshAt = clock();
            Show();
        }
    }

    /// <summary>The latest snapshot was fetched successfully (even if nothing changed): the advisor content is current.</summary>
    public void ConfirmAdvisorFresh()
    {
        lock (sync)
            advisorFreshAt = clock();
    }

    /// <summary>Re-evaluates what is shown, for example after the hide setting changed.</summary>
    public void Refresh()
    {
        lock (sync)
            Show();
    }

    public async Task ShowAdvisor()
    {
        lock (sync)
        {
            awaitingGoalUntil = default;
            handOffGoalId = null;
            sourceReady = true;
            Decide(GuideSource.Advisor);
            Show();
        }
        await Persist(GuideSource.Advisor);
    }

    /// <summary>Switches to the goals; false when there are none (use <see cref="ExpectGoal"/> for a goal about to be created).</summary>
    public async Task<bool> ShowGoals()
    {
        lock (sync)
        {
            if (goalDisplay == null)
                return false;
            sourceReady = true;
            Decide(GuideSource.Goals);
            Show();
        }
        await Persist(GuideSource.Goals);
        return true;
    }

    /// <summary>
    /// The user is creating a goal (<c>/cofl goal add</c>, or a walk-through of a recommendation when
    /// <paramref name="returnWhenDone"/>): the slot switches as soon as the new goal's display arrives.
    /// </summary>
    public void ExpectGoal(bool returnWhenDone = false)
    {
        lock (sync)
        {
            var pending = IsAwaitingGoal();
            awaitingGoalUntil = clock() + GoalWait;
            // /cofl goal add, run by a walk, must not cancel the walk's return to the advisor
            returnWhenGoalEnds = returnWhenDone || (pending && returnWhenGoalEnds);
            if (!pending)
                goalIdsBeforeWait = GoalIds(goalDisplay);
        }
    }

    /// <summary>
    /// Called on the ping: recomputes what should be shown, so a hidden display or an expired tier is cleared,
    /// and re-sends before the lifetime lapses. Returns whether something was sent.
    /// </summary>
    public bool Tick()
    {
        lock (sync)
        {
            if (!BazaarOrderDisplay.Supports(socket))
                return false;
            if (!isEnabled())
                return Release();
            if (!sourceReady)
                return false;
            var payload = ChoosePayload();
            if (payload == null)
                return Clear(false);
            if (payload == lastPayload && clock() - lastSentAt < ResendAfter)
                return false;
            Emit(payload);
            return true;
        }
    }

    private bool UpdateSourceForGoal(bool cleared, string previousKey)
    {
        if (cleared)
        {
            handOffGoalId = null;
            if (Source != GuideSource.Goals || IsAwaitingGoal())
                return false;
            Decide(GuideSource.Advisor);
            return true;
        }
        if (IsAwaitingGoal() && (GoalKey(goalDisplay) != previousKey || NewGoalId() != null))
            return SwitchToNewGoal();
        return HandOffEnded() && SwitchBackToAdvisor();
    }

    private bool SwitchToNewGoal()
    {
        awaitingGoalUntil = default;
        handOffGoalId = returnWhenGoalEnds ? NewGoalId() ?? GoalId(goalDisplay) : null;
        returnWhenGoalEnds = false;
        var changed = Source != GuideSource.Goals;
        Decide(GuideSource.Goals);
        return changed;
    }

    private bool SwitchBackToAdvisor()
    {
        handOffGoalId = null;
        if (Source == GuideSource.Advisor)
            return false;
        Decide(GuideSource.Advisor);
        return true;
    }

    /// <summary>The goal started by a walk-through is gone from the display or shows as complete.</summary>
    private bool HandOffEnded()
    {
        if (handOffGoalId == null)
            return false;
        var lines = goalDisplay["lines"] as JArray ?? new JArray();
        var present = lines.Any(l => ((string)l["onClick"] ?? "").StartsWith(GoalCommandPrefix, StringComparison.Ordinal)
            && ((string)l["onClick"]).EndsWith(" " + handOffGoalId, StringComparison.Ordinal));
        var complete = GoalId(goalDisplay) == handOffGoalId && lines.Any(l => ((string)l["text"] ?? "").Contains("Goal complete"));
        return !present || complete;
    }

    private static readonly Regex ProgressCounter = new(@" §7\d+/\d+ steps.*$", RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>Identity of the focused goal: its header without the progress counter, plus the goal's cancel click. Null without a goal.</summary>
    private static string GoalKey(JObject display)
    {
        var header = display?["lines"]?.FirstOrDefault();
        if (header == null || IsCleared(display))
            return null;
        return ProgressCounter.Replace((string)header["text"] ?? "", "") + "|" + (string)header["onClick"];
    }

    /// <summary>Ids of all goals the display references: the focused one (cancel click) and the others (focus click).</summary>
    private static HashSet<string> GoalIds(JObject display)
    {
        var lines = display?["lines"] as JArray ?? new JArray();
        return lines.Select(l => (string)l["onClick"])
            .Where(c => c != null && c.StartsWith(GoalCommandPrefix, StringComparison.Ordinal))
            .Select(c => c[(c.LastIndexOf(' ') + 1)..])
            .ToHashSet();
    }

    /// <summary>A goal id in the display that was not there when the wait started: the goal that was just created.</summary>
    private string NewGoalId() => GoalIds(goalDisplay).FirstOrDefault(id => !goalIdsBeforeWait.Contains(id));

    private static string GoalId(JObject display)
    {
        var click = (string)display?["lines"]?.FirstOrDefault()?["onClick"];
        return click != null && click.StartsWith(CancelPrefix, StringComparison.Ordinal) ? click[CancelPrefix.Length..] : null;
    }

    /// <summary>A decision of the user or the slot beats whatever the store returns later.</summary>
    private void Decide(GuideSource source)
    {
        Source = source;
        decided = true;
    }

    private bool IsAwaitingGoal() => awaitingGoalUntil > clock();

    private static bool IsCleared(JObject display)
        => display.Value<bool?>("clear") == true || display["lines"] is not JArray { Count: > 0 };

    /// <summary>Must run under <see cref="sync"/>.</summary>
    private void Show(bool forceClear = false)
    {
        if (!BazaarOrderDisplay.Supports(socket))
            return;
        if (!isEnabled())
        {
            Release();
            return;
        }
        if (!sourceReady)
            return;
        var payload = ChoosePayload();
        if (payload == null)
        {
            Clear(forceClear);
            return;
        }
        if (payload == lastPayload && clock() - lastSentAt < ResendAfter)
            return;
        Emit(payload);
    }

    /// <summary>Does not change the source, a decision that is not saved would be lost on the next login.</summary>
    private string ChoosePayload()
    {
        if (AdvisorIsChosen())
            return Response.Create("infoDisplay", advisorDisplay).data;
        if (advisorDisplay != null && AdvisorExpired())
            return goalDisplay == null ? null : Response.Create("infoDisplay", goalDisplay.ToObject<InfoDisplay>()).data;
        if (Source == GuideSource.Goals && goalDisplay != null)
            return Response.Create("infoDisplay", WithAdvisorLine(goalDisplay)).data;
        return null;
    }

    /// <summary>
    /// The slot shows the advisor: shown at all (supported, enabled, source loaded), an advisor display that has not expired, and
    /// not the goals while there is a goal display (the default source is goals, but without a goal the advisor fills the slot).
    /// Must run under <see cref="sync"/>.
    /// </summary>
    private bool AdvisorIsChosen()
    {
        if (!BazaarOrderDisplay.Supports(socket) || !isEnabled() || !sourceReady || advisorDisplay == null || AdvisorExpired())
            return false;
        return !(Source == GuideSource.Goals && goalDisplay != null);
    }

    private bool AdvisorExpired() => clock() - advisorFreshAt > AdvisorMaxAge;

    /// <summary>The goal display exactly as SkyApi sent it: no dedup, nothing cached, so SkyApi's re-push is the only refresh.</summary>
    private void Forward(JObject display)
    {
        if (!BazaarOrderDisplay.Supports(socket))
            return;
        socket.Send(Response.Create("infoDisplay", display.ToObject<InfoDisplay>()));
        lastPayload = null;
    }

    /// <summary>The advisor is off: hand the slot back to the goal display (or clear what the advisor showed).</summary>
    private bool Release()
    {
        if (lastPayload == null)
            return false;
        if (goalDisplay != null)
            Forward(goalDisplay);
        else
            Clear(true);
        return true;
    }

    private JObject WithAdvisorLine(JObject goals)
    {
        var copy = (JObject)goals.DeepClone();
        var line = new ChatPartDto
        {
            Text = $"§7▸ Advisor: §f{advisorSummary}",
            Hover = "Click to show the advisor instead of your goals",
            OnClick = AdvisorCommand
        };
        ((JArray)copy["lines"]).Add(JObject.FromObject(line));
        return copy;
    }

    private void Emit(string payload)
    {
        socket.Send(new Response("infoDisplay", payload));
        lastPayload = payload;
        lastSentAt = clock();
    }

    private bool Clear(bool force)
    {
        if (lastPayload == null && !force)
            return false;
        socket.Send(Response.Create("infoDisplay", new InfoDisplayDto { Id = GuideDisplayRenderer.DisplayId, Clear = true }));
        lastPayload = null;
        return true;
    }

    private void PersistSource()
    {
        GuideSource source;
        lock (sync)
            source = Source;
        _ = Persist(source);
    }

    private async Task Persist(GuideSource source)
    {
        if (store == null)
            return;
        try
        {
            await store.Save(source);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "could not save the guide slot source");
        }
    }
}

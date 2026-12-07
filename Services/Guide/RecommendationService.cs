using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>
/// Thin wrapper over SkyUserState's recommendation api (generated client). All calls have a short timeout and
/// never run on the 59 s ping path: callers fire and forget. Player state is keyed by Minecraft name.
/// </summary>
public class RecommendationService
{
    /// <summary>SkyUserState never waits for the plan build, reads answer from its caches; this only bounds a hung pod. Writes (pin, preferences) get longer so a slow pod does not report "unavailable" for a stored change.</summary>
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan KindsMaxAge = TimeSpan.FromHours(1);
    public const int MaxSnoozeMinutes = 90 * 24 * 60;
    public const string NoDerpyTermSlug = "no_derpy_term";
    public const string PreferenceRejectedSlug = "preference_rejected";
    public const string UntilDerpyAction = "until_derpy";
    public const string ResumeCollectAction = "resume_collect";
    public const string DerpyKind = "minion_collect";
    public const string DerpyItemId = "minion_collect:until_derpy";
    public const string UnavailableSlug = "recommendation_unavailable";

    private readonly IRecommendationApi api;
    private readonly ILogger<RecommendationService> logger;
    private IReadOnlyList<RecommendationKindInfo> kinds;
    private DateTime kindsLoadedAt;

    public RecommendationService(IRecommendationApi api, ILogger<RecommendationService> logger)
    {
        this.api = api;
        this.logger = logger;
    }

    /// <summary>Preferences and focus may only be changed by a session with a verified Minecraft account.</summary>
    public static bool CanWrite(SessionInfo session) => session?.VerifiedMc == true && !string.IsNullOrEmpty(session.McName);

    public Task<RecommendationPlan> GetPlan(string player, CancellationToken token = default)
        => Call(t => api.RecommendationPlayerPlayerIdGetAsync(player, 0, t), ReadTimeout, "plan", player, token);

    public Task<FocusSnapshot> GetFocus(string player, CancellationToken token = default)
        => Call(t => api.RecommendationPlayerPlayerIdFocusGetAsync(player, 0, t), ReadTimeout, "focus", player, token);

    public Task<FocusSnapshot> Pin(string player, string kind, string itemId)
        => Call(t => api.RecommendationPlayerPlayerIdFocusPutAsync(player, new FocusPin(kind, NullIfEmpty(itemId)), 0, t),
            WriteTimeout, "pin", player, default);

    public Task<FocusSnapshot> Unpin(string player)
        => Call(t => api.RecommendationPlayerPlayerIdFocusDeleteAsync(player, 0, t), WriteTimeout, "unpin", player, default);

    public Task<RecommendationPreferences> GetPreferences(string player)
        => Call(t => api.RecommendationPlayerPlayerIdPreferencesGetAsync(player, 0, t), WriteTimeout, "preferences", player, default);

    /// <summary>Hides a kind (empty <paramref name="itemId"/>) or one item for the given time.</summary>
    public Task<RecommendationPreferences> Snooze(string player, string kind, string itemId, TimeSpan duration)
    {
        var minutes = (int)Math.Clamp(Math.Ceiling(duration.TotalMinutes), 1, MaxSnoozeMinutes);
        return SetPreference(player, kind, itemId, new RecommendationPreferenceUpdate(disabled: false, snoozeMinutes: minutes));
    }

    /// <summary>
    /// Hides the minion collect item until Derpy takes office. The server answers 409 when no Derpy term is scheduled,
    /// which surfaces as a <see cref="CoflnetException"/> with <see cref="NoDerpyTermSlug"/>.
    /// </summary>
    public async Task<RecommendationPreferences> SnoozeUntilDerpy(string player)
    {
        try
        {
            return await SetPreference(player, DerpyKind, DerpyItemId, new RecommendationPreferenceUpdate(disabled: false, until: "derpy"));
        }
        catch (PlayerState.Client.Client.ApiException e) when (e.ErrorCode == 409)
        {
            throw new CoflnetException(NoDerpyTermSlug, "No Derpy term is scheduled right now");
        }
        catch (PlayerState.Client.Client.ApiException e) when (e.ErrorCode == 400)
        {
            throw new CoflnetException(PreferenceRejectedSlug, "Couldn't save that preference right now");
        }
    }

    public Task<RecommendationPreferences> Disable(string player, string kind, string itemId = null)
        => SetPreference(player, kind, itemId, new RecommendationPreferenceUpdate(disabled: true));

    /// <summary>Explicitly turns a kind or item on (also for kinds that are off by default).</summary>
    public Task<RecommendationPreferences> Enable(string player, string kind, string itemId = null)
        => SetPreference(player, kind, itemId, new RecommendationPreferenceUpdate(disabled: false));

    /// <summary>Removes the preference again (undo of a snooze or disable).</summary>
    public Task<RecommendationPreferences> ClearPreference(string player, string kind, string itemId = null)
    {
        if (string.IsNullOrEmpty(itemId))
            return Call(t => api.RecommendationPlayerPlayerIdPreferencesKindDeleteAsync(player, kind, 0, t),
                WriteTimeout, "clear preference", player, default);
        return Call(t => api.RecommendationPlayerPlayerIdPreferencesKindItemIdDeleteAsync(player, kind, itemId, 0, t),
            WriteTimeout, "clear preference", player, default);
    }

    /// <summary>All kinds that can be snoozed or disabled, cached for an hour.</summary>
    public async Task<IReadOnlyList<RecommendationKindInfo>> GetKinds()
    {
        if (kinds != null && DateTime.UtcNow - kindsLoadedAt < KindsMaxAge)
            return kinds;
        var loaded = await Call(t => api.RecommendationKindsGetAsync(0, t), WriteTimeout, "kinds", null, default);
        kinds = loaded;
        kindsLoadedAt = DateTime.UtcNow;
        return loaded;
    }

    private Task<RecommendationPreferences> SetPreference(string player, string kind, string itemId, RecommendationPreferenceUpdate update)
    {
        if (string.IsNullOrEmpty(itemId))
            return Call(t => api.RecommendationPlayerPlayerIdPreferencesKindPutAsync(player, kind, update, 0, t),
                WriteTimeout, "set preference", player, default);
        return Call(t => api.RecommendationPlayerPlayerIdPreferencesKindItemIdPutAsync(player, kind, itemId, update, 0, t),
            WriteTimeout, "set preference", player, default);
    }

    private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, TimeSpan timeout, string what, string player, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        try
        {
            return await call(cts.Token);
        }
        catch (PlayerState.Client.Client.ApiException e) when (IsOutage(e))
        {
            throw Unavailable(e, what, player);
        }
        catch (PlayerState.Client.Client.ApiException)
        {
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            throw Unavailable(e, what, player);
        }
    }

    /// <summary>The generated client reports refused connections, timeouts and cancellations as status 0.</summary>
    private static bool IsOutage(PlayerState.Client.Client.ApiException e) => e.ErrorCode is 0 or >= 500;

    private CoflnetException Unavailable(Exception original, string what, string player)
    {
        // the refresher logs the warning once per backoff step, logging here as well would double every failure
        logger.LogDebug(original, "recommendation {what} failed for {player}", what, player);
        return new CoflnetException(UnavailableSlug, "The recommendation service is not available right now, please try again in a moment.");
    }
}

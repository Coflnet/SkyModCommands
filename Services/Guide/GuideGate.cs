using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>What the user chose with <c>/cofl op</c>: never chose, opted in, or opted out.</summary>
public enum GuideChoice
{
    Unset,
    On,
    Off
}

/// <summary>Who gets the advisor display: Premium with a supported mod and verified account, opted in, not hidden in the settings.</summary>
public static class GuideGate
{
    /// <summary>
    /// First rollout: only users that ran <c>/cofl op</c> get the advisor. Set to true to turn it on for
    /// every eligible user, who then opt out with <c>/cofl op off</c>.
    /// </summary>
    public const bool DefaultOn = false;

    public static bool HasPremPlus(IMinecraftSocket socket)
        => HasTier(socket, AccountTier.PREMIUM_PLUS);

    private static bool HasTier(IMinecraftSocket socket, AccountTier tier)
        => socket.sessionLifesycle?.TierManager is { } manager && manager.HasAtLeast(tier)
            && manager.LastCalculatedExpiresAt > System.DateTime.UtcNow;

    public static bool IsHidden(IMinecraftSocket socket) => socket.Settings?.ModSettings?.HideAdvisorDisplay == true;

    /// <summary>Passes the Premium/mod/verified requirements, whether the user opted in is not looked at.</summary>
    public static bool IsEligible(IMinecraftSocket socket)
        => BazaarOrderDisplay.Supports(socket) && HasTier(socket, AccountTier.PREMIUM) && IsVerified(socket);

    public static bool IsActive(IMinecraftSocket socket)
        => IsEligible(socket) && !IsHidden(socket) && IsOptedIn(DefaultOn, socket.SessionInfo?.Guide?.Choice);

    /// <summary>The opt-in rule. A choice that is not loaded yet (null) is never active, so nothing happens before it is known.</summary>
    public static bool IsOptedIn(bool defaultOn, GuideChoice? stored) => stored switch
    {
        GuideChoice.On => true,
        GuideChoice.Off => false,
        GuideChoice.Unset => defaultOn,
        _ => false
    };

    /// <summary>The plan exposes the state of the claimed name, so only a verified account may read it.</summary>
    public static bool IsVerified(IMinecraftSocket socket)
        => socket.SessionInfo?.VerifiedMc == true && !string.IsNullOrEmpty(socket.SessionInfo.McName);
}

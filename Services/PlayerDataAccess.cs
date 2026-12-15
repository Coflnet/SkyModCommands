using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Core;
using Microsoft.Extensions.Caching.Memory;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>
/// Decides whether a mod connection may read SkyPlayerState data (trades, storage, extracted stats, ...)
/// of a minecraft account.
/// The `player` query parameter of a connection is only a claim, anyone can connect as anyone.
/// Once a coflnet user verified a minecraft account, its data is only returned to connections of a user
/// that verified that account too (several coflnet users/emails can have it verified).
/// Accounts nobody verified stay readable, so the mod keeps working without a login.
/// Every failure to find out denies access.
/// </summary>
public class PlayerDataAccess
{
    /// <summary>
    /// The name <see cref="MinecraftSocket.GetPlayerName"/> falls back to for an uuid it can't resolve.
    /// Name keyed state lookups would then read whoever is called that.
    /// </summary>
    private const string UnresolvedName = "unknown";
    private static readonly TimeSpan VerifiedCacheTime = TimeSpan.FromMinutes(10);
    // short, an account verified just now should be protected soon
    private static readonly TimeSpan NotVerifiedCacheTime = TimeSpan.FromMinutes(1);

    private readonly McConnect.Api.IConnectApi connectApi;
    private readonly MemoryCache verifiedCache = new(new MemoryCacheOptions { SizeLimit = 200_000 });

    public PlayerDataAccess(McConnect.Api.IConnectApi connectApi)
    {
        this.connectApi = connectApi;
    }

    /// <summary>
    /// May this connection read the state of the account it connected as (<see cref="SessionInfo.McUuid"/>/<see cref="SessionInfo.McName"/>)
    /// </summary>
    public async Task<bool> CanReadOwn(IMinecraftSocket socket, CancellationToken cancellationToken = default)
    {
        var session = socket.SessionInfo;
        if (session == null)
            return false;
        if (!session.VerifiedMc && string.Equals(session.McName, UnresolvedName, StringComparison.OrdinalIgnoreCase))
            return false;
        return await CanRead(socket, session.McUuid, cancellationToken);
    }

    /// <summary>
    /// Throws if this connection may not read the state of the account it connected as
    /// </summary>
    public async Task EnsureCanReadOwn(IMinecraftSocket socket, CancellationToken cancellationToken = default)
    {
        if (await CanReadOwn(socket, cancellationToken))
            return;
        throw new CoflnetException("not_verified",
            $"Could not confirm that you may see the data of this minecraft account. If it is yours, please login and verify it with {McColorCodes.AQUA}/cofl verify{McColorCodes.WHITE} and try again.");
    }

    /// <summary>
    /// May this connection read the state of the minecraft account <paramref name="mcUuid"/>
    /// </summary>
    public async Task<bool> CanRead(IMinecraftSocket socket, string mcUuid, CancellationToken cancellationToken = default)
    {
        if (!TryNormalize(mcUuid, out var uuid))
            return false;
        var session = socket.SessionInfo;
        if (session?.VerifiedMc == true && TryNormalize(session.McUuid, out var own) && own == uuid)
            return true;
        try
        {
            if (!await IsVerifiedByAnyUser(uuid, cancellationToken))
                return true;
            var userId = TryGetUserId(socket);
            if (userId == null)
                return false;
            // the connection may not be marked verified yet (that happens async after login)
            // or the account is a verified alt of the user
            var user = await connectApi.ConnectUserUserIdGetAsync(userId, cancellationToken: cancellationToken);
            return user?.Accounts?.Any(a => a.Verified && TryNormalize(a.AccountUuid, out var account) && account == uuid) == true;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Error(e, "checking player data access");
            return false;
        }
    }

    private async Task<bool> IsVerifiedByAnyUser(string uuid, CancellationToken cancellationToken)
    {
        if (verifiedCache.TryGetValue(uuid, out bool verified))
            return verified;
        // only returns a user if a verified link to the account exists, nobody verified is an empty 204
        // every error (also 404, the route doesn't produce it) propagates and denies access
        var user = await connectApi.ConnectMinecraftMcUuidGetAsync(uuid, cancellationToken: cancellationToken);
        verified = user != null && (!string.IsNullOrEmpty(user.ExternalId) || user.Accounts?.Count > 0);
        verifiedCache.Set(uuid, verified, new MemoryCacheEntryOptions()
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = verified ? VerifiedCacheTime : NotVerifiedCacheTime
        });
        return verified;
    }

    private static string TryGetUserId(IMinecraftSocket socket)
    {
        try
        {
            return socket.UserId;
        }
        catch (NoLoginException)
        {
            return null;
        }
    }

    /// <summary>
    /// Uuids are passed on verbatim from the connection query, an uppercase or dashed variant
    /// would otherwise not match the stored verified link.
    /// </summary>
    internal static bool TryNormalize(string mcUuid, out string normalized)
    {
        normalized = null;
        if (!Guid.TryParse(mcUuid, out var guid))
            return false;
        normalized = guid.ToString("N");
        return true;
    }
}

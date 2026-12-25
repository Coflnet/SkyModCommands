using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.McConnect.Api;
using Coflnet.Sky.ModCommands.Services;

namespace Coflnet.Sky.Commands.MC;

internal static class VerifiedModAccount
{
    internal static string GetSignedInUserId(MinecraftSocket socket)
    {
        var userId = socket.sessionLifesycle?.UserId?.Value;
        return IsUserId(userId) ? userId : null;
    }

    internal static bool IsUserId(string userId) => int.TryParse(userId, out var id) && id > 0;

    internal static async Task<string> RequireCurrentPlayer(MinecraftSocket socket, string userId)
    {
        if (userId == null || GetSignedInUserId(socket) != userId ||
            !PlayerDataAccess.TryNormalize(socket.SessionInfo?.McUuid, out var uuid))
            throw NotVerified();

        var user = await socket.GetService<IConnectApi>().ConnectUserUserIdGetAsync(userId);
        if (user?.ExternalId != userId ||
            user.Accounts?.Any(a => a.Verified && TierSlotAccounts.IsSameMinecraft(a.AccountUuid, uuid)) != true ||
            GetSignedInUserId(socket) != userId || !TierSlotAccounts.IsSameMinecraft(socket.SessionInfo?.McUuid, uuid))
            throw NotVerified();

        return uuid;
    }

    private static CoflnetException NotVerified() =>
        new("not_verified", "Sign in and verify your Minecraft account with /cofl verify to use this command.");
}

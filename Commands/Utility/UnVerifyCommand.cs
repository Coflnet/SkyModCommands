using System;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.McConnect.Api;

namespace Coflnet.Sky.Commands.MC;

[CommandDescription(
    "Allows you to unverify one of your minecraft accounts",
    "You can only unverify accounts that fufill requirements",
    "Eg. blacklisted accounts can't be unverfied",
    "Unless you shared an account with someone else",
    "there is no reason to unverify an account")]
public class UnVerifyCommand : McCommand
{
    public override bool IsPublic => true;
    public override async Task Execute(MinecraftSocket socket, string arguments)
    {
        var userId = VerifiedModAccount.GetSignedInUserId(socket);
        if (userId == null)
        {
            socket.SendMessage("Sign in before unlinking a Minecraft account.", "/cofl verify");
            return;
        }

        var name = arguments?.Trim('"');
        if (string.IsNullOrWhiteSpace(name))
        {
            socket.Dialog(db => db.MsgLine("Usage: /cofl unverify <player>"));
            return;
        }

        var target = await socket.GetPlayerUuid(name);
        if (!Guid.TryParse(target, out var minecraftId) || minecraftId == Guid.Empty)
        {
            socket.Dialog(db => db.MsgLine("This Minecraft account could not be found."));
            return;
        }
        var uuid = minecraftId.ToString("N");
        var connectApi = socket.GetService<IConnectApi>();
        try
        {
            var owner = await connectApi.ConnectUserUserIdGetAsync(userId);
            var link = owner?.ExternalId == userId
                ? owner.Accounts?.FirstOrDefault(a => a.Verified && TierSlotAccounts.IsSameMinecraft(a.AccountUuid, uuid))
                : null;
            if (link == null)
            {
                socket.Dialog(db => db.MsgLine("This Minecraft account is not verified on your SkyCofl account."));
                return;
            }
            if (link.LastRequestedAt == default || link.LastRequestedAt > DateTime.UtcNow.AddDays(-30))
            {
                socket.Dialog(db => db.MsgLine("You can't remove a link that was used in the last 30 days."));
                return;
            }

            var accounts = owner.Accounts.Where(a => a.Verified).Select(a => a.AccountUuid).Distinct();
            var delayInfo = await socket.GetService<IFlipTrackingService>().GetSpeedComp(accounts);
            if (delayInfo.BadIds.Count > 0)
            {
                socket.Dialog(db => db.MsgLine("You can't unverify accounts as one of them was blacklisted."));
                return;
            }

            var latestUser = await connectApi.ConnectMinecraftMcUuidGetAsync(uuid);
            if (string.IsNullOrEmpty(latestUser?.ExternalId) || latestUser.ExternalId == userId)
            {
                socket.Dialog(db => db.MsgLine("The Minecraft account must have been verified and used more recently on another SkyCofl account."));
                return;
            }

            var expires = await socket.GetService<PremiumService>().ExpiresWhen(latestUser.ExternalId);
            if (expires < DateTime.UtcNow.AddDays(7))
            {
                socket.Dialog(db => db.MsgLine("The SkyCofl account that last used this Minecraft account must have at least seven days of premium remaining."));
                return;
            }

            if (VerifiedModAccount.GetSignedInUserId(socket) != userId)
                return;
            await connectApi.ConnectUserUserIdMcUuidDeleteAsync(userId, link.AccountUuid);

            if (VerifiedModAccount.GetSignedInUserId(socket) == userId)
            {
                socket.SessionInfo.MinecraftUuids.RemoveWhere(id => TierSlotAccounts.IsSameMinecraft(id, uuid));
                if (TierSlotAccounts.IsSameMinecraft(socket.SessionInfo.McUuid, uuid))
                    socket.SessionInfo.VerifiedMc = false;
                var accountInfo = socket.sessionLifesycle.AccountInfo;
                if (accountInfo?.Value?.UserId == userId &&
                    accountInfo.Value.McIds.RemoveWhere(id => TierSlotAccounts.IsSameMinecraft(id, uuid)) > 0)
                    await accountInfo.Update();
            }
        }
        catch (McConnect.Client.ApiException)
        {
            socket.Dialog(db => db.MsgLine("Could not unverify the Minecraft account. Please try again later."));
            return;
        }
        socket.Dialog(db => db.MsgLine("Account unverified, have a nice day."));
    }
}

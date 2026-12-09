using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Model;
using Coflnet.Sky.McConnect.Api;

namespace Coflnet.Sky.Commands.MC;

/// <summary>
/// Tier slots are assigned to SkyCofl accounts. A Minecraft name only finds the account it is
/// verified on; the slot stays with that account even if the Minecraft account moves later.
/// Like direct subscriptions, account access is used on one connection at a time
/// (see <see cref="AccountTierManager"/>).
/// </summary>
public static class TierSlotAccounts
{
    public static string NoAccountMessage(string minecraftName) =>
        $"No SkyCofl account has verified {minecraftName} yet. They need to connect with the mod and verify that Minecraft account, then assign the slot again.";

    /// <summary>The account that most recently used this verified Minecraft account, null when none did.</summary>
    public static async Task<string> FindAccount(IMinecraftSocket socket, string minecraftUuid)
    {
        if (socket.SessionInfo.VerifiedMc && IsSameMinecraft(socket.SessionInfo.McUuid, minecraftUuid))
            return socket.UserId;
        var uuid = Normalize(minecraftUuid);
        if (uuid == null)
            return null;
        try
        {
            return (await socket.GetService<IConnectApi>().ConnectMinecraftMcUuidGetAsync(uuid))?.ExternalId;
        }
        catch (McConnect.Client.ApiException e) when (e.ErrorCode == 404)
        {
            return null;
        }
    }

    public static bool IsSameMinecraft(string a, string b)
    {
        var normalized = Normalize(a);
        return normalized != null && normalized == Normalize(b);
    }

    private static string Normalize(string value)
        => Guid.TryParse(value, out var uuid) && uuid != Guid.Empty ? uuid.ToString("N") : null;

    /// <summary>
    /// Transition from 2026-12 (about a month): slots assigned to a Minecraft account before
    /// assignments went to accounts move to the account that connects verified on that Minecraft
    /// account. Slots limited to another account stay untouched. Remove together with the
    /// Minecraft branch of Payments' access query once no such slots are left.
    /// </summary>
    /// <returns>The number of slots moved.</returns>
    public static async Task<int> MigrateMinecraftSlots(ITierSlotsApi slots, string userId, string minecraftUuid,
        IEnumerable<OwnershipAccess> access)
    {
        var candidates = access.Where(a => a.SlotId != null && IsSameMinecraft(a.MinecraftUuid, minecraftUuid))
            .Select(a => (owner: a.OwnerId, id: a.SlotId.Value)).Distinct().ToList();
        var moved = 0;
        foreach (var owner in candidates.GroupBy(c => c.owner))
        {
            var owned = await slots.ApiTierSlotsOwnerOwnerIdGetAsync(owner.Key);
            foreach (var (_, id) in owner)
            {
                var slot = owned.FirstOrDefault(s => s.Id == id);
                if (slot == null || !IsSameMinecraft(slot.MinecraftUuid, minecraftUuid)
                    || (slot.AssignedUserId != null && slot.AssignedUserId != userId))
                    continue;
                await slots.ApiTierSlotsOwnerOwnerIdIdAssignmentPutAsync(owner.Key, id,
                    new TierSlotAssignment(userId: userId, varVersion: slot.VarVersion));
                moved++;
            }
        }
        return moved;
    }
}

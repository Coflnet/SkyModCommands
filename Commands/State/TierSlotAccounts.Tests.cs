using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Model;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class TierSlotAccountsTests
{
    private const string Uuid = "0123456789abcdef0123456789abcdef";
    private const string Dashed = "01234567-89ab-cdef-0123-456789abcdef";
    private const string UserId = "75126";

    private static OwnershipAccess Access(long slotId, string owner, string minecraftUuid) => new()
    {
        ProductSlug = "premium_plus", ExpiresAt = DateTime.UtcNow.AddDays(20), OwnerId = owner,
        SlotId = slotId, MinecraftUuid = minecraftUuid
    };

    private static TierSlotAccess Slot(long id, string owner, string minecraftUuid, string assignedUserId = null, long version = 3)
        => new(id, owner, "premium_plus", DateTime.UtcNow.AddDays(20), assignedUserId, minecraftUuid, version, true, null);

    [Test]
    public async Task MinecraftSlotMovesToTheConnectingAccount()
    {
        var slots = new Mock<ITierSlotsApi>();
        slots.Setup(a => a.ApiTierSlotsOwnerOwnerIdGetAsync("999", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Slot(48, "999", Uuid)]);

        var moved = await TierSlotAccounts.MigrateMinecraftSlots(slots.Object, UserId, Dashed, [Access(48, "999", Uuid)]);

        Assert.That(moved, Is.EqualTo(1));
        slots.Verify(a => a.ApiTierSlotsOwnerOwnerIdIdAssignmentPutAsync("999", 48,
            It.Is<TierSlotAssignment>(t => t.UserId == UserId && t.MinecraftUuid == null && t.VarVersion == 3),
            It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task AccountSlotsOtherAccountsAndOtherMinecraftAccountsStay()
    {
        var slots = new Mock<ITierSlotsApi>();
        slots.Setup(a => a.ApiTierSlotsOwnerOwnerIdGetAsync("999", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Slot(1, "999", Uuid, assignedUserId: "123"), Slot(2, "999", "fedcba9876543210fedcba9876543210")]);
        List<OwnershipAccess> access =
        [
            new() { ProductSlug = "premium", ExpiresAt = DateTime.UtcNow.AddDays(3), OwnerId = UserId },
            Access(3, UserId, null),
            Access(1, "999", Uuid),
            Access(2, "999", "fedcba9876543210fedcba9876543210")
        ];

        var moved = await TierSlotAccounts.MigrateMinecraftSlots(slots.Object, UserId, Uuid, access);

        Assert.That(moved, Is.Zero);
        slots.Verify(a => a.ApiTierSlotsOwnerOwnerIdIdAssignmentPutAsync(It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<TierSlotAssignment>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public void SlotForMatchesAccountSlotsAndUnmigratedMinecraftSlots()
    {
        Assert.Multiple(() =>
        {
            Assert.That(LicensesCommand.IsSlotFor(Slot(1, "1", null, assignedUserId: UserId), UserId, Uuid), Is.True);
            Assert.That(LicensesCommand.IsSlotFor(Slot(1, "1", Dashed), UserId, Uuid), Is.True);
            Assert.That(LicensesCommand.IsSlotFor(Slot(1, "1", Uuid, assignedUserId: "123"), UserId, Uuid), Is.False);
            Assert.That(LicensesCommand.IsSlotFor(Slot(1, "1", null, assignedUserId: "123"), UserId, Uuid), Is.False);
            Assert.That(TierSlotAccounts.IsSameMinecraft(null, null), Is.False);
        });
    }
}

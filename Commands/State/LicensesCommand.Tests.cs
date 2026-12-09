using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Model;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.Settings.Client.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

[NonParallelizable]
public class LicensesCommandTests
{
    private bool devModeBefore;

    /// <summary>
    /// Dev mode (hostname contains ekwav) forces socket.UserId to "1", which skips the mocked user "42"
    /// </summary>
    [SetUp]
    public void DisableDevMode()
    {
        devModeBefore = MinecraftSocket.IsDevMode;
        MinecraftSocket.IsDevMode = false;
    }

    [TearDown]
    public void RestoreDevMode() => MinecraftSocket.IsDevMode = devModeBefore;

    private const string UserId = "42";
    private const string AltUuid = "0123456789abcdef0123456789abcdef";
    private const string AltAccount = "77";
    private static readonly PurchaseableProduct SlotPackage = new(id: 5, title: "Premium+ slot", slug: "premium_plus-slot",
        cost: 1800, ownershipSeconds: 604800, slotCount: 1, slotTier: "premium_plus");

    [Test]
    public async Task AddBuysNewTierSlotAndAssignsItToTheAccount()
    {
        var slots = new Mock<ITierSlotsApi>();
        slots.Setup(a => a.ApiTierSlotsProductsGetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([SlotPackage]);
        slots.SetupSequence(a => a.ApiTierSlotsOwnerOwnerIdGetAsync(UserId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ReturnsAsync([new TierSlotAccess(id: 7, ownerId: UserId, tier: "premium_plus", expires: DateTime.UtcNow.AddDays(7), varVersion: 1, canManage: true)]);
        var users = LegacyFreeUserApi();
        var socket = new LicenseSocket(slots.Object, users.Object);

        await new LicensesCommand().Execute(socket, JsonConvert.SerializeObject($"add Alt premium_plus-slot {socket.SessionInfo.ConnectionId}"));

        users.Verify(a => a.UserUserIdServicePurchaseProductSlugPostAsync(UserId, "premium_plus-slot", It.IsAny<string>(), 1, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        users.Verify(a => a.UserUserIdTransferPostAsync(It.IsAny<string>(), It.IsAny<TransferRequest>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never,
            "Licenses must no longer be bought on a virtual user");
        slots.Verify(a => a.ApiTierSlotsOwnerOwnerIdIdAssignmentPutAsync(UserId, 7,
            It.Is<TierSlotAssignment>(t => t.UserId == AltAccount && t.MinecraftUuid == null && t.VarVersion == 1), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task AddExtendsTheSlotStillAssignedToTheMinecraftAccount()
    {
        var slots = new Mock<ITierSlotsApi>();
        slots.Setup(a => a.ApiTierSlotsProductsGetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([SlotPackage]);
        slots.Setup(a => a.ApiTierSlotsOwnerOwnerIdGetAsync(UserId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TierSlotAccess(id: 9, ownerId: UserId, tier: "premium_plus", expires: DateTime.UtcNow.AddDays(2), minecraftUuid: AltUuid, varVersion: 3, canManage: true)]);
        var users = LegacyFreeUserApi();
        var socket = new LicenseSocket(slots.Object, users.Object);

        await new LicensesCommand().Execute(socket, JsonConvert.SerializeObject($"add Alt premium_plus-slot {socket.SessionInfo.ConnectionId}"));

        users.Verify(a => a.UserUserIdServicePurchaseDeclaredProductSlugPostAsync(UserId, "premium_plus-slot",
            It.Is<ServicePurchaseRequest>(r => r.SlotIds.Count == 1 && r.SlotIds[0] == 9 && r.RequestId != null), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        users.Verify(a => a.UserUserIdServicePurchaseProductSlugPostAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never,
            "An account that already has a slot of this tier gets it extended instead of a parallel slot");
    }

    [Test]
    public async Task AddExtendsTheSlotAssignedToTheResolvedAccount()
    {
        var slots = new Mock<ITierSlotsApi>();
        slots.Setup(a => a.ApiTierSlotsProductsGetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([SlotPackage]);
        slots.Setup(a => a.ApiTierSlotsOwnerOwnerIdGetAsync(UserId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TierSlotAccess(id: 11, ownerId: UserId, tier: "premium_plus", expires: DateTime.UtcNow.AddDays(2), assignedUserId: AltAccount, varVersion: 2, canManage: true)]);
        var users = LegacyFreeUserApi();
        var socket = new LicenseSocket(slots.Object, users.Object);

        await new LicensesCommand().Execute(socket, JsonConvert.SerializeObject($"add Alt premium_plus-slot {socket.SessionInfo.ConnectionId}"));

        users.Verify(a => a.UserUserIdServicePurchaseDeclaredProductSlugPostAsync(UserId, "premium_plus-slot",
            It.Is<ServicePurchaseRequest>(r => r.SlotIds.Count == 1 && r.SlotIds[0] == 11), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task AddWithoutVerifiedAccountReportsItAndPurchasesNothing()
    {
        var slots = new Mock<ITierSlotsApi>();
        slots.Setup(a => a.ApiTierSlotsProductsGetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([SlotPackage]);
        var users = LegacyFreeUserApi();
        var socket = new LicenseSocket(slots.Object, users.Object, account: null);

        await new LicensesCommand().Execute(socket, JsonConvert.SerializeObject($"add Alt premium_plus-slot {socket.SessionInfo.ConnectionId}"));

        Assert.That(socket.Messages, Has.Some.Contains("No SkyCofl account has verified Alt yet"));
        users.Verify(a => a.UserUserIdServicePurchaseProductSlugPostAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        users.Verify(a => a.UserUserIdServicePurchaseDeclaredProductSlugPostAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ServicePurchaseRequest>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public void SlotsAssignmentGoesToTheVerifiedAccountOfTheName()
    {
        var slots = new Mock<ITierSlotsApi>();
        slots.Setup(a => a.ApiTierSlotsOwnerOwnerIdGetAsync(UserId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TierSlotAccess(id: 7, ownerId: UserId, tier: "premium_plus", expires: DateTime.UtcNow.AddDays(7), varVersion: 4, canManage: true)]);
        var socket = new LicenseSocket(slots.Object, LegacyFreeUserApi().Object);

        // The test socket has no tier manager; its refresh runs after the assignment under test.
        Assert.ThrowsAsync<NullReferenceException>(() => new LicensesCommand().Execute(socket, JsonConvert.SerializeObject("slots 7 Alt")));

        slots.Verify(a => a.ApiTierSlotsOwnerOwnerIdIdAssignmentPutAsync(UserId, 7,
            It.Is<TierSlotAssignment>(t => t.UserId == AltAccount && t.MinecraftUuid == null && t.VarVersion == 4), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public void SlotsAssignmentWithoutVerifiedAccountIsRefused()
    {
        var slots = new Mock<ITierSlotsApi>();
        slots.Setup(a => a.ApiTierSlotsOwnerOwnerIdGetAsync(UserId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TierSlotAccess(id: 7, ownerId: UserId, tier: "premium_plus", expires: DateTime.UtcNow.AddDays(7), varVersion: 4, canManage: true)]);
        var socket = new LicenseSocket(slots.Object, LegacyFreeUserApi().Object, account: null);

        var error = Assert.ThrowsAsync<CoflnetException>(() => new LicensesCommand().Execute(socket, JsonConvert.SerializeObject("slots 7 Alt")));

        Assert.That(error.Message, Does.StartWith("No SkyCofl account has verified Alt yet"));
        slots.Verify(a => a.ApiTierSlotsOwnerOwnerIdIdAssignmentPutAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<TierSlotAssignment>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// The legacy flow bought licenses by transferring coins to a virtual user first;
    /// rejecting that transfer lets it end before any slot purchase is asserted.
    /// </summary>
    private static Mock<IUserApi> LegacyFreeUserApi()
    {
        var users = new Mock<IUserApi>();
        users.Setup(a => a.UserUserIdTransferPostAsync(It.IsAny<string>(), It.IsAny<TransferRequest>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Payments.Client.Client.ApiException(400, "Error calling UserUserIdTransferPost: {\"message\":\"virtual user transfers are not part of slot purchases\"}"));
        return users;
    }

    private sealed class LicenseSocket : MinecraftSocket
    {
        private readonly ITierSlotsApi slots;
        private readonly IUserApi users;
        private readonly McConnect.Api.IConnectApi connect;
        public readonly List<string> Messages = new();

        public LicenseSocket(ITierSlotsApi slots, IUserApi users, string account = AltAccount)
        {
            this.slots = slots;
            this.users = users;
            var connect = new Mock<McConnect.Api.IConnectApi>();
            connect.Setup(a => a.ConnectMinecraftMcUuidGetAsync(AltUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(account == null ? null : new McConnect.Model.User { ExternalId = account });
            this.connect = connect.Object;
            sessionLifesycle = new ModSessionLifesycle(this)
            {
                UserId = SelfUpdatingValue<string>.CreateNoUpdate(LicensesCommandTests.UserId),
                AccountInfo = SelfUpdatingValue<AccountInfo>.CreateNoUpdate(new AccountInfo { UserId = LicensesCommandTests.UserId })
            };
        }

        public override T GetService<T>()
        {
            if (typeof(T) == typeof(ITierSlotsApi))
                return (T)slots;
            if (typeof(T) == typeof(IUserApi))
                return (T)users;
            if (typeof(T) == typeof(McConnect.Api.IConnectApi))
                return (T)connect;
            if (typeof(T) == typeof(SettingsService))
                return (T)(object)LicenseSettings();
            if (typeof(T) == typeof(IProductsApi))
                return (T)LegacyProducts();
            return Mock.Of<T>();
        }

        private static SettingsService LicenseSettings()
        {
            var api = new Mock<ISettingsApi>();
            api.Setup(a => a.GetSettingWithHttpInfoAsync(LicensesCommandTests.UserId, "licenses", It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(HttpStatusCode.OK, JsonConvert.SerializeObject(new LicenseSetting())));
            return new SettingsService(Mock.Of<IConfiguration>(), NullLogger<SettingsService>.Instance, api.Object);
        }

        private static IProductsApi LegacyProducts()
        {
            var products = new Mock<IProductsApi>();
            products.Setup(a => a.ProductsPProductSlugGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PurchaseableProduct(id: 1, title: "Premium+", slug: SlotPackage.Slug, cost: 1800, ownershipSeconds: 604800));
            return products.Object;
        }

        public override Task<string> GetPlayerUuid(string name, bool blockError = false) => Task.FromResult(AltUuid);

        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation)
            => Messages.AddRange(creation(new SocketDialogBuilder(this)).Build().Select(p => p.text));
    }
}

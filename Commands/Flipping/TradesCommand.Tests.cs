using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.Items.Client.Model;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Coflnet.Sky.Commands.Shared;
using Moq;
using NUnit.Framework;
using IItemTypeApi = Coflnet.Sky.Items.Client.Api.IItemsApi;
using IStoredItemApi = Coflnet.Sky.PlayerState.Client.Api.IItemsApi;

namespace Coflnet.Sky.Commands.MC;

public class TradesCommandTests
{
    private const long StoredId = 1_500_000_000_000_000;
    private const long StalledId = StoredId + 2;

    [Test]
    public async Task ShowsItemNamesAmountsAndDays()
    {
        var text = await RunWith(
            Trade(5, 64),
            Trade(StoredId, 1),
            Trade(6, 2),
            Trade(StoredId + 1, 1),
            Trade(1000001, 500, TimeSpan.FromHours(25)));

        Assert.That(text, Does.Contain("64x Enchanted Coal"));
        Assert.That(text, Does.Contain("§6Hyperion"));
        Assert.That(text.Split("an item").Length - 1, Is.EqualTo(2), "unknown type and failed lookup");
        Assert.That(text, Does.Contain("coins §71d 01:00:"));
    }

    [Test]
    public async Task FallsBackWhenAStoredItemNeverLoads()
    {
        var regular = TradesCommand.StoredItemTimeout;
        TradesCommand.StoredItemTimeout = TimeSpan.FromMilliseconds(50);
        try
        {
            var text = await RunWith(Trade(StalledId, 1), Trade(5, 64)).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(text, Does.Contain("an item"));
            Assert.That(text, Does.Contain("64x Enchanted Coal"));
        }
        finally
        {
            TradesCommand.StoredItemTimeout = regular;
        }
    }

    private static (long id, long amount, TimeSpan age) Trade(long id, long amount, TimeSpan? age = null)
        => (id, amount, age ?? TimeSpan.FromMinutes(1));

    private static async Task<string> RunWith(params (long id, long amount, TimeSpan age)[] trades)
    {
        var uuid = Guid.NewGuid();
        var transactions = new Mock<ITransactionApi>();
        transactions.Setup(t => t.TransactionPlayerPlayerUuidGetAsync(uuid, It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(trades.Select(t => new Transaction
            {
                ItemId = t.id, Amount = t.amount, TimeStamp = DateTime.UtcNow - t.age, Type = TransactionType.NUMBER_1
            }).ToList());
        var types = new Mock<IItemTypeApi>();
        types.Setup(i => i.ItemNamesGetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ItemPreview { Tag = "ENCHANTED_COAL", Name = "Enchanted Coal" }]);
        var stored = new Mock<IStoredItemApi>();
        stored.Setup(i => i.ApiItemsIdGetAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("not found"));
        stored.Setup(i => i.ApiItemsIdGetAsync(StoredId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlayerState.Client.Model.Item { ItemName = "§6Hyperion" });
        stored.Setup(i => i.ApiItemsIdGetAsync(StalledId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<PlayerState.Client.Model.Item>().Task);
        var itemDetails = new ItemDetails(types.Object);
        itemDetails.TagLookup["ENCHANTED_COAL"] = 5;

        var socket = new TradesSocket(new()
        {
            [typeof(ITransactionApi)] = transactions.Object,
            [typeof(IItemTypeApi)] = types.Object,
            [typeof(IStoredItemApi)] = stored.Object,
            [typeof(ItemDetails)] = itemDetails,
            [typeof(PlayerDataAccess)] = new PlayerDataAccess(new Mock<McConnect.Api.IConnectApi>().Object)
        });
        socket.SessionInfo.McUuid = uuid.ToString();
        await new TradesCommand().Execute(socket, "");
        return string.Join("\n", socket.Parts.Select(p => p.text));
    }

    private class TradesSocket : MinecraftSocket
    {
        private readonly Dictionary<Type, object> services;
        public List<ChatPart> Parts { get; } = new();

        public TradesSocket(Dictionary<Type, object> services)
        {
            this.services = services;
            sessionLifesycle = new ModSessionLifesycle(this)
            {
                UserId = SelfUpdatingValue<string>.CreateNoUpdate("5"),
                FlipSettings = SelfUpdatingValue<FlipSettings>.CreateNoUpdate(new FlipSettings { ModSettings = new ModSettings() })
            };
        }

        public override T GetService<T>() => services.TryGetValue(typeof(T), out var s) ? (T)s : null;
        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation) => Parts.AddRange(creation(new SocketDialogBuilder(this)).Build());
        public override bool SendMessage(params ChatPart[] parts) => true;
    }
}

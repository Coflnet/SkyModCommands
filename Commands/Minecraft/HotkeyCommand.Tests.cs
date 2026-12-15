using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Client.Api;
using ItemRepresent = Coflnet.Sky.Api.Client.Model.ItemRepresent;
using IBazaarApi = Coflnet.Sky.Bazaar.Client.Api.IBazaarApi;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Core;
using System.Linq;
using Coflnet.Sky.Commands.Shared;
using Newtonsoft.Json;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class HotkeyCommandTests
{
    // real item nbt, FillDetails needs valid gzipped nbt
    private const string ItemBytes = "H4sIAAAAAAAAAFVTW27aQBS91EDBJI3Uh5SvatI2atOKihICSb5CgFAkSlIgfXyhsT22R7Fn6HicNBvoFip1A+yDpXQhVe9goqr8cH187j33cWwDlOAe92Az5oK5ivr62JE3OSh0ZCp0zgZL06AMeSbcEMwvB5VL4ShGr6gTsZwF5ffcY2cRDRJ8+8eG+x5P5hG9xaShVKyE6DY8XC5aXRrTgB2T5cJ9865Zg0eITbRiItBhhh7UYAfBjuKadEIq3DW7XtvF/6NXJtj7R/mv4MGagsEeYNgaCM2iiAdsXYZi9l2VPWxqE+NMhAwGA6iYx9ThSUw+mXaPuooGUpCpoi5TiNmI4Zgx0uExxgPhc8E1Ix9Tfr1imIoXnCmXiwBJJuFC3qxebWA8EXyeaYGZvf775w/SZzEZp+IO3l4umm2HR1zfHqMyn0eMTEKpCTw3ywql1AnZJ1QpeZMQqgklmsdsh0xDRuqwiyT2XSt6x/AYjczojdUCW9InOmTwFENvtTtChUdCiTNpSTRVAdPJW+zj2XJxuFxErzHpsCOrck4mMo0ctIRH1q/MCE0Mhr1+b9Rtj7+S0/PPJciPcENmP80xd0MzG6XiZUJO5Q3YsNUz3bW1VtxJNUtsKCicPrHA6vc+oLCFdizF0uM+7hFKCmvM0I8lKEvFAy6mNIAnnXH7bDoY9Wf98aA765wPh73ONLNxZXw5ardHkxk2Y8OGcS0VOmZCo0bRXZ3byKDOfH0p42kLtvj6nLNvq3MiWrCgMDf3y+IK2old4VeS8CTLKSTmolm5gm+skeFFd+WjLK1IeZypFHC2fJpily9q9Ybve0es6jOnVm0cuLR62Gg1q7Vm06l7eLV6a98Cm4prHs3ShBnBezl44ElBNfNmMWJpnMtD2Zw/0TSeo3J88uvLCRKhmH0ZmPQXz6UveuADAAA=";

    /// <summary>Independent bound so a regression fails instead of hanging the run (async NUnit tests ignore [CancelAfter] without a token).</summary>
    private static readonly System.TimeSpan TestBound = System.TimeSpan.FromSeconds(15);

    private static string ItemTag()
    {
        var auction = new SaveAuction();
        NBT.FillDetails(auction, ItemBytes, true);
        return auction.Tag;
    }

    [Test]
    public async Task ItemLinkIgnoresCheapAndUnpricedEnchantments()
    {
        var socket = new LinkSocket();
        socket.Bazaar.Setup(b => b.GetAllPricesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ItemPrice>()
        {
            new() { ProductId = "ENCHANTMENT_ULTIMATE_LEGION_5", BuyPrice = 30_000_000 },
            new() { ProductId = "ENCHANTMENT_GROWTH_6", BuyPrice = 49_999 }
        });
        ItemRepresent requested = null;
        socket.Prices.Setup(p => p.ApiItemFiltersPostAsync(It.IsAny<ItemRepresent>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<ItemRepresent, int, CancellationToken>((r, _, _) => requested = r)
            .ReturnsAsync(new Dictionary<string, string>());
        var auction = new SaveAuction()
        {
            Tag = "HYPERION",
            ItemName = "Hyperion",
            NbtData = new NbtData() { data = NBT.Bytes(new fNbt.Tags.NbtCompound("")) },
            Context = new Dictionary<string, string>() { { "lore", "" } },
            Enchantments = new List<Enchantment>()
            {
                new(Enchantment.EnchantmentType.ultimate_legion, 5),
                new(Enchantment.EnchantmentType.growth, 6),
                new(Enchantment.EnchantmentType.sharpness, 5)
            }
        };

        await HotkeyCommand.GetLinkWithFilters(socket, auction);

        Assert.That(requested.Enchantments, Is.EqualTo(new Dictionary<string, int>() { { "ultimate_legion", 5 } }));
    }

    [Test]
    public async Task ItemLinkValuesTieredEnchantmentsAtLevelOnePrice()
    {
        var socket = new LinkSocket();
        socket.Bazaar.Setup(b => b.GetAllPricesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ItemPrice>()
        {
            new() { ProductId = "ENCHANTMENT_EXPERTISE_1", BuyPrice = 2_000_000 },
            new() { ProductId = "ENCHANTMENT_SHARPNESS_1", BuyPrice = 1_000 }
        });
        ItemRepresent requested = null;
        socket.Prices.Setup(p => p.ApiItemFiltersPostAsync(It.IsAny<ItemRepresent>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<ItemRepresent, int, CancellationToken>((r, _, _) => requested = r)
            .ReturnsAsync(new Dictionary<string, string>());
        var auction = new SaveAuction()
        {
            Tag = "HYPERION",
            ItemName = "Hyperion",
            NbtData = new NbtData() { data = NBT.Bytes(new fNbt.Tags.NbtCompound("")) },
            Context = new Dictionary<string, string>() { { "lore", "" } },
            Enchantments = new List<Enchantment>()
            {
                new(Enchantment.EnchantmentType.expertise, 10),
                new(Enchantment.EnchantmentType.sharpness, 5)
            }
        };

        await HotkeyCommand.GetLinkWithFilters(socket, auction);

        Assert.That(requested.Enchantments, Is.EqualTo(new Dictionary<string, int>() { { "expertise", 10 } }));
    }

    [Test]
    public async Task FailingLowestBinLookupIsNonFatal()
    {
        var failure = new Coflnet.Sky.Api.Client.Client.ApiException(400, "invalid_auction_uuid");
        var socket = new LinkSocket();
        socket.Auctions.Setup(a => a.ApiAuctionAuctionUuidGetWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var result = await HotkeyCommand.TryGetAuction(socket, 1234);

        Assert.That(result, Is.Null);
        Assert.That(socket.ErrorExceptions, Is.EqualTo(new[] { failure }));
    }

    [Test]
    public async Task ExecuteShowsValueDialogWhenLowestBinLookupFails()
    {
        var failure = new Coflnet.Sky.Api.Client.Client.ApiException(400, "invalid_auction_uuid");
        var socket = CreateExecuteSocket(failure);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes));

        Assert.That(socket.DialogText, Does.Contain("The value of this item is"));
        Assert.That(socket.ErrorExceptions, Has.Member(failure));
    }

    [Test]
    public async Task ExecuteShowsValueDialogWhenLowestBinLookupTimesOut()
    {
        var timeout = new TaskCanceledException("HttpClient.Timeout elapsed");
        var socket = CreateExecuteSocket(timeout);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes));

        Assert.That(socket.DialogText, Does.Contain("The value of this item is"));
        Assert.That(socket.ErrorExceptions, Has.Member(timeout));
    }

    [Test]
    public async Task ExecuteShowsNoDataMessageWhenPriceIsZero()
    {
        var socket = CreateExecuteSocket(new System.InvalidOperationException("no lbin"));
        socket.Sniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>()))
            .ReturnsAsync(new List<Sniper.Client.Model.PriceEstimate>() { new() { Lbin = new() } });

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes));

        Assert.That(socket.DialogText, Does.Contain("No price data available for this item right now"));
        Assert.That(socket.DialogText, Does.Not.Contain("The value of this item is"));
    }

    [Test]
    public async Task ExecuteShowsValueDialogWhenFilterLinkHangs()
    {
        var socket = CreateExecuteSocket(new System.InvalidOperationException("no lbin"));
        var hanging = new TaskCompletionSource<Dictionary<string, string>>().Task;
        socket.Prices.Setup(p => p.ApiItemFiltersPostAsync(It.IsAny<ItemRepresent>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(hanging);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes)).WaitAsync(TestBound);

        Assert.That(socket.DialogText, Does.Contain("The value of this item is"));
        Assert.That(socket.DialogText, Does.Contain("Open item on website"));
        socket.Prices.Verify(p => p.ApiItemFiltersPostAsync(It.IsAny<ItemRepresent>(), It.IsAny<int>(),
            It.Is<CancellationToken>(t => t.IsCancellationRequested)), Times.Once);
        Assert.That(socket.ErrorExceptions.OfType<System.TimeoutException>(), Is.Not.Empty);
    }

    [Test]
    public async Task ExecuteShowsValueDialogWhenFilterLinkTimesOutWithCancellation()
    {
        var timeout = new TaskCanceledException("HttpClient.Timeout elapsed");
        var socket = CreateExecuteSocket(new System.InvalidOperationException("no lbin"));
        socket.Prices.Setup(p => p.ApiItemFiltersPostAsync(It.IsAny<ItemRepresent>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(timeout);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes));

        Assert.That(socket.DialogText, Does.Contain("Open item on website"));
        VerifyFilterRequested(socket);
        Assert.That(socket.ErrorExceptions, Has.Member(timeout));
    }

    [TestCase("024ffd9efeb045ca8476066b2ddea273", "/viewauction 024ffd9efeb045ca8476066b2ddea273")]
    [TestCase("abc123", null)]
    public async Task ExecuteKeepsLowestBinButSkipsMedianLinesWithoutSales(string uuid, string command)
    {
        var socket = CreateExecuteSocket(new System.InvalidOperationException("unused"));
        socket.Auctions.Setup(a => a.ApiAuctionAuctionUuidGetWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Api.Client.Client.ApiResponse<Coflnet.Sky.Api.Client.Model.ColorSaveAuction>(System.Net.HttpStatusCode.OK, null, JsonConvert.SerializeObject(new { uuid })));
        socket.Sniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>()))
            .ReturnsAsync(new List<Sniper.Client.Model.PriceEstimate>() { new() { Median = 0, Lbin = new() { AuctionId = 1234, Price = 900_000 } } });

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes));

        Assert.That(socket.DialogParts.Single(p => p.text.Contains("Lowest bin sits at")).onClick, Is.EqualTo(command));
        Assert.That(socket.DialogText, Does.Contain("No sales data"));
        Assert.That(socket.DialogText, Does.Not.Contain("The value of this item is"));
        Assert.That(socket.DialogText, Does.Not.Contain("To sell quickly"));
    }

    [Test]
    public async Task ExecuteShowsKnownLowestBinWhenAuctionIsMissing()
    {
        var socket = CreateExecuteSocket(new Api.Client.Client.ApiException(404, "auction not found"));
        socket.Sniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>()))
            .ReturnsAsync([new() { Median = 0, Lbin = new() { AuctionId = 1234, Price = 900_000 } }]);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes));

        var bin = socket.DialogParts.SingleOrDefault(p => p.text.Contains("Lowest bin sits at"));
        Assert.That(bin, Is.Not.Null);
        Assert.That(bin.text, Does.Contain(socket.FormatPrice(900_000)));
        Assert.That(bin.onClick, Is.Null);
        Assert.That(bin.hover, Is.Null);
    }

    [Test]
    public async Task ExecuteBoundsHangingOptionalLookupsConcurrently()
    {
        var socket = CreateExecuteSocket(new System.InvalidOperationException("unused"));
        socket.SessionInfo.McUuid = "024ffd9efeb045ca8476066b2ddea273";
        socket.Connect.Setup(c => c.ConnectMinecraftMcUuidGetAsync(socket.SessionInfo.McUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<McConnect.Model.User>().Task);
        socket.Auctions.Setup(a => a.ApiAuctionAuctionUuidGetWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<Coflnet.Sky.Api.Client.Client.ApiResponse<Coflnet.Sky.Api.Client.Model.ColorSaveAuction>>().Task);
        socket.Prices.Setup(p => p.ApiItemFiltersPostAsync(It.IsAny<ItemRepresent>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<Dictionary<string, string>>().Task);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes)).WaitAsync(TestBound);

        Assert.That(watch.Elapsed, Is.LessThan(System.TimeSpan.FromSeconds(8)));
        Assert.That(socket.DialogText, Does.Contain("The value of this item is"));
        socket.Connect.Verify(c => c.ConnectMinecraftMcUuidGetAsync(socket.SessionInfo.McUuid, It.IsAny<int>(),
            It.Is<CancellationToken>(t => t.IsCancellationRequested)), Times.Once);
        socket.PlayerState.VerifyNoOtherCalls();
        socket.Bazaar.Verify(b => b.GetAllPricesAsync(It.IsAny<int>(), It.Is<CancellationToken>(t => t.IsCancellationRequested)), Times.Once);
    }

    private static void VerifyFilterRequested(LinkSocket socket)
        => socket.Prices.Verify(p => p.ApiItemFiltersPostAsync(It.IsAny<ItemRepresent>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);

    [Test]
    public async Task ExecuteDisablesLowballOfferWhenInventoryLookupTimesOut()
    {
        var socket = CreateExecuteSocket(new Api.Client.Client.ApiException(404, "auction not found"), CreateCraftBreakdownSocket());
        socket.PlayerState.Setup(p => p.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<List<PlayerState.Client.Model.Item>>().Task);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes))
            .WaitAsync(System.TimeSpan.FromSeconds(8));

        Assert.That(socket.DialogText, Does.Contain("The value of this item is"));
        var offer = socket.DialogParts.Single(p => p.text.Contains("Offer this item to a lowballer"));
        Assert.That(offer.text, Does.Contain("temporarily unavailable"));
        Assert.That(offer.onClick, Is.Null);
        socket.PlayerState.Verify(p => p.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(),
            It.Is<CancellationToken>(t => t.IsCancellationRequested)), Times.Once);
    }

    private static LinkSocket CreateCraftBreakdownSocket(bool verified = true)
    {
        var socket = new LinkSocket();
        socket.SessionInfo.McName = "TestPlayer";
        socket.SessionInfo.McUuid = "024ffd9efeb045ca8476066b2ddea273";
        socket.SessionInfo.VerifiedMc = verified;
        return socket;
    }

    [TestCase("craftbreakdown", "/cofl craftbreakdown 1")]
    [TestCase("valuehotkey", "/cofl lowball offer 1")]
    public async Task HotkeyUsesInventoryIndexWithLeadingChestSlots(string hotkey, string expected)
    {
        var socket = CreateExecuteSocket(new InvalidOperationException("no lbin"), CreateCraftBreakdownSocket());
        var auction = new SaveAuction();
        NBT.FillDetails(auction, ItemBytes, true);
        var chest = Enumerable.Range(0, 45).Select(i => new PlayerState.Client.Model.Item { ItemName = $"Item {i}" }).ToList();
        chest[10].ExtraAttributes = new() { ["uuid"] = auction.FlatenedNBT["uuid"] };
        socket.PlayerState.Setup(api => api.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(chest);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject(hotkey + "|" + ItemBytes));

        Assert.That(socket.Executed.Concat(socket.DialogParts.Select(p => p.onClick)), Does.Contain(expected));
    }

    [Test]
    public async Task CraftBreakdownHotkeyShowsPickerWhenInventoryShifts()
    {
        var socket = CreateCraftBreakdownSocket();
        var auction = new SaveAuction();
        NBT.FillDetails(auction, ItemBytes, true);
        var inventory = Enumerable.Range(0, 36).Select(i => new PlayerState.Client.Model.Item { ItemName = $"Item {i}" }).ToList();
        inventory[28].ExtraAttributes = new() { ["uuid"] = auction.FlatenedNBT["uuid"] };
        var chest = Enumerable.Range(0, 9).Select(_ => new PlayerState.Client.Model.Item()).Concat(inventory).ToList();
        socket.PlayerState.SetupSequence(api => api.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(inventory)
            .ReturnsAsync(chest);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("craftbreakdown|" + ItemBytes));
        const string prefix = "/cofl craftbreakdown ";
        var followUp = socket.Executed.Single();
        Assert.That(followUp, Is.EqualTo(prefix + "28"));
        var command = new RecordingCraftBreakDownCommand();
        await command.Execute(socket, JsonConvert.SerializeObject(followUp[prefix.Length..]));

        Assert.That(command.Item, Is.Null, $"Selected {command.Item?.ItemName} from a stale slot");
        Assert.That(socket.DialogText, Does.Contain("Select the item you want to share"));
    }

    [TestCase("1", null)]
    [TestCase(" 1", 1)]
    [TestCase("-1", null)]
    [TestCase("", null)]
    public async Task CraftBreakdownSelectsInventorySlotOrShowsPicker(string arguments, int? slot)
    {
        var socket = CreateCraftBreakdownSocket();
        var inventory = new List<PlayerState.Client.Model.Item> { new() { ItemName = "First" }, new() { ItemName = "Second" } };
        socket.PlayerState.Setup(api => api.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(inventory);
        var command = new RecordingCraftBreakDownCommand();

        await command.Execute(socket, JsonConvert.SerializeObject(arguments));

        if (slot.HasValue)
        {
            Assert.That(command.Item, Is.SameAs(inventory[slot.Value]));
            Assert.That(socket.DialogParts, Is.Empty);
            return;
        }
        Assert.That(command.Item, Is.Null);
        Assert.That(socket.DialogText, Does.Contain("Select the item you want to share"));
    }

    private sealed class RecordingCraftBreakDownCommand : CraftBreakDownCommand
    {
        public PlayerState.Client.Model.Item Item { get; private set; }

        protected override Task SelectedItem(MinecraftSocket socket, string context, PlayerState.Client.Model.Item item)
        {
            Item = item;
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task CraftBreakdownPassesDeadlineToInventoryLookup()
    {
        var socket = CreateCraftBreakdownSocket();
        socket.PlayerState.Setup(p => p.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PlayerState.Client.Model.Item>());

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("craftbreakdown|" + ItemBytes)).WaitAsync(TestBound);

        socket.PlayerState.Verify(p => p.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(),
            It.Is<CancellationToken>(t => t.CanBeCanceled)), Times.Once);
        Assert.That(socket.Executed, Is.EqualTo(new[] { "/cofl craftbreakdown -1" }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CraftBreakdownHotkeyPreservesMissingInventoryInstructions(bool fromApi)
    {
        const string message = "No inventory found. Make sure you use the CoflMod and opened your inventory.";
        var body = JsonConvert.SerializeObject(new { slug = "no_inventory", message });
        Exception failure = fromApi
            ? new PlayerState.Client.Client.ApiException(400, "Error calling PlayerStatePlayerIdLastChestGet: " + body, body)
            : new CoflnetException("no_inventory", message);
        var socket = CreateCraftBreakdownSocket();
        socket.PlayerState.Setup(p => p.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        await socket.InvokeCommand(Response.Create("hotkey", "craftbreakdown|" + ItemBytes), new HotkeyCommand());

        Assert.That(socket.DialogText, Does.EndWith(message));
        Assert.That(socket.Executed, Is.Empty);
    }

    [Test]
    public async Task CraftBreakdownHotkeyReportsTimeoutWithoutRetryingInventory()
    {
        var socket = CreateCraftBreakdownSocket();
        socket.PlayerState.Setup(p => p.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<List<PlayerState.Client.Model.Item>>().Task);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("craftbreakdown|" + ItemBytes))
            .WaitAsync(TimeSpan.FromSeconds(8));

        Assert.That(socket.Executed, Is.Empty);
        Assert.That(socket.DialogText, Does.Contain("Could not load your inventory. Try the hotkey again"));
        socket.PlayerState.Verify(p => p.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(),
            It.Is<CancellationToken>(t => t.IsCancellationRequested)), Times.Once);
        socket.PlayerState.VerifyNoOtherCalls();
    }

    [Test]
    public async Task CraftBreakdownSelectorReportsTimeoutWhenInventoryIgnoresCancellation()
    {
        var socket = CreateCraftBreakdownSocket();
        socket.PlayerState.Setup(p => p.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<List<PlayerState.Client.Model.Item>>().Task);

        await new CraftBreakDownCommand().Execute(socket, "\"-1\"").WaitAsync(TimeSpan.FromSeconds(8));

        Assert.That(socket.DialogText, Does.Contain("Inventory lookup timed out. Please try again."));
        socket.PlayerState.Verify(p => p.PlayerStatePlayerIdLastChestGetAsync("TestPlayer", It.IsAny<int>(),
            It.Is<CancellationToken>(t => t.IsCancellationRequested)), Times.Once);
        socket.PlayerState.VerifyNoOtherCalls();
    }

    [Test]
    public async Task CraftBreakdownSelectorBoundsInventoryAccessCheck()
    {
        var socket = CreateCraftBreakdownSocket(verified: false);
        socket.Connect.Setup(c => c.ConnectMinecraftMcUuidGetAsync(socket.SessionInfo.McUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<McConnect.Model.User>().Task);

        await new CraftBreakDownCommand().Execute(socket, "\"-1\"").WaitAsync(TimeSpan.FromSeconds(8));

        Assert.That(socket.DialogText, Does.Contain("Inventory lookup timed out. Please try again."));
        socket.Connect.Verify(c => c.ConnectMinecraftMcUuidGetAsync(socket.SessionInfo.McUuid, It.IsAny<int>(),
            It.Is<CancellationToken>(t => t.IsCancellationRequested)), Times.Once);
        socket.PlayerState.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ExecuteShowsMessageWhenPriceLookupIsCancelled()
    {
        var socket = CreateExecuteSocket(new System.InvalidOperationException("no lbin"));
        socket.Sniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>()))
            .ThrowsAsync(new TaskCanceledException("HttpClient.Timeout elapsed"));

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes));

        Assert.That(socket.DialogText, Does.Contain("Could not load the price right now"));
    }

    [Test]
    public Task ObservesPriceFaultAfterTimeout()
        => AssertLateFaultObserved<List<Sniper.Client.Model.PriceEstimate>>(async pending =>
        {
            var socket = CreateExecuteSocket(new InvalidOperationException("unused"));
            socket.Sniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>())).Returns(pending);

            await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes)).WaitAsync(TestBound);

            Assert.That(socket.DialogText, Does.Contain("Price lookup timed out"));
        });

    [Test]
    public Task HangingLowestBinLookupIsBoundedAndObservesLateFault()
        => AssertLateFaultObserved<Api.Client.Client.ApiResponse<Api.Client.Model.ColorSaveAuction>>(async pending =>
        {
            var socket = new LinkSocket();
            socket.Auctions.Setup(a => a.ApiAuctionAuctionUuidGetWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(pending);

            var result = await HotkeyCommand.TryGetAuction(socket, 1234, TimeSpan.FromMilliseconds(50)).WaitAsync(TestBound);

            Assert.That(result, Is.Null);
            Assert.That(socket.ErrorExceptions.Single(), Is.InstanceOf<TimeoutException>());
            socket.Auctions.Verify(a => a.ApiAuctionAuctionUuidGetWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<int>(),
                It.Is<CancellationToken>(t => t.IsCancellationRequested)), Times.Once);
        });

    private static async Task AssertLateFaultObserved<T>(Func<Task<T>, Task> waitForTimeout)
    {
        var failure = new InvalidOperationException("lookup failed after the hotkey returned");
        var unobserved = false;
        void RecordFault(object sender, UnobservedTaskExceptionEventArgs args)
        {
            if (!args.Exception.InnerExceptions.Contains(failure))
                return;
            Volatile.Write(ref unobserved, true);
            args.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += RecordFault;
        try
        {
            var task = await Task.Run(() => FaultAfterTimeout(waitForTimeout, failure));
            for (var attempt = 0; attempt < 3 && task.IsAlive; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.That(task.IsAlive, Is.False, "the abandoned task must be eligible for collection");
            Assert.That(Volatile.Read(ref unobserved), Is.False, "the abandoned task's exception must be observed");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= RecordFault;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FaultAfterTimeout<T>(Func<Task<T>, Task> waitForTimeout, Exception failure)
    {
        var pending = new TaskCompletionSource<T>();
        waitForTimeout(pending.Task).GetAwaiter().GetResult();
        pending.SetException(failure);
        return new WeakReference(pending.Task);
    }

    [Test]
    public async Task ExecuteShowsValueDialogWhenFilterLinkFails()
    {
        var failure = new Coflnet.Sky.Api.Client.Client.ApiException(500, "filters down");
        var socket = CreateExecuteSocket(new System.InvalidOperationException("no lbin"));
        socket.Prices.Setup(p => p.ApiItemFiltersPostAsync(It.IsAny<ItemRepresent>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes));

        Assert.That(socket.DialogText, Does.Contain("The value of this item is"));
        Assert.That(socket.DialogText, Does.Contain("Open item on website"));
        Assert.That(socket.DialogParts.Any(p => p.onClick == "https://sky.coflnet.com/item/" + ItemTag()));
        Assert.That(socket.ErrorExceptions, Has.Member(failure));
    }

    [Test]
    public async Task ExecuteShowsMessageWhenPriceLookupReturnsDefaultEstimate()
    {
        var socket = CreateExecuteSocket(new System.InvalidOperationException("no lbin"));
        socket.Sniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>()))
            .ReturnsAsync(new List<Sniper.Client.Model.PriceEstimate>() { new() });

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes));

        Assert.That(socket.DialogText, Does.Contain("Could not load the price right now"));
        Assert.That(socket.DialogText, Does.Not.Contain("The value of this item is"));
    }

    [Test]
    public async Task ExecuteShowsMessageWhenPriceLookupThrows()
    {
        var failure = new System.InvalidOperationException("sniper broke");
        var socket = CreateExecuteSocket(new System.InvalidOperationException("no lbin"));
        socket.Sniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>())).ThrowsAsync(failure);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("valuehotkey|" + ItemBytes));

        Assert.That(socket.DialogText, Does.Contain("Could not load the price right now"));
        Assert.That(socket.ErrorExceptions, Has.Member(failure));
    }

    [Test]
    public async Task OpenItemMarketFallsBackToAuctionSearchWhenItemLookupHangs()
    {
        var socket = CreateExecuteSocket(new System.InvalidOperationException("unused"));
        socket.Items.Setup(i => i.ItemItemTagGetAsync(It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<Items.Client.Model.Item>().Task);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("openitemmarket|" + ItemBytes))
            .WaitAsync(System.TimeSpan.FromSeconds(8));

        Assert.That(socket.Executed.Single(), Does.StartWith("/ahs "));
        socket.Items.Verify(i => i.ItemItemTagGetAsync(It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<int>(),
            It.Is<CancellationToken>(t => t.IsCancellationRequested)), Times.Once);
    }

    [Test]
    public async Task OpenItemMarketFallsBackToAuctionSearchWhenItemLookupFails()
    {
        var failure = new System.InvalidOperationException("items down");
        var socket = CreateExecuteSocket(new System.InvalidOperationException("no lbin"));
        socket.Items.Setup(i => i.ItemItemTagGetAsync(It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("openitemmarket|" + ItemBytes));

        Assert.That(socket.Executed, Has.Count.EqualTo(1));
        Assert.That(socket.Executed[0], Does.StartWith("/ahs "));
        Assert.That(socket.ErrorExceptions, Has.Member(failure));
    }

    [Test]
    public async Task OpenItemMarketFallsBackToAuctionSearchWhenItemHasNoFlags()
    {
        var socket = CreateExecuteSocket(new System.InvalidOperationException("no lbin"));
        socket.Items.Setup(i => i.ItemItemTagGetAsync(It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Items.Client.Model.Item());

        await new HotkeyCommand().Execute(socket, JsonConvert.SerializeObject("openitemmarket|" + ItemBytes));

        Assert.That(socket.Executed, Has.Count.EqualTo(1));
        Assert.That(socket.Executed[0], Does.StartWith("/ahs "));
        Assert.That(socket.ErrorExceptions, Is.Empty);
    }

    private static LinkSocket CreateExecuteSocket(System.Exception lowestBinFailure, LinkSocket socket = null)
    {
        socket ??= new LinkSocket();
        var settings = new FlipSettings() { ModSettings = new ModSettings() { Hotkeys = new Dictionary<string, string>() } };
        socket.SetLifecycle(new ModSessionLifesycle(socket) { FlipSettings = SelfUpdatingValue<FlipSettings>.CreateNoUpdate(settings) });
        socket.Auctions.Setup(a => a.ApiAuctionAuctionUuidGetWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(lowestBinFailure);
        var estimate = new Sniper.Client.Model.PriceEstimate() { Median = 1_000_000, Lbin = new() { AuctionId = 1234, Price = 900_000 } };
        socket.Sniper.Setup(s => s.GetPrices(It.IsAny<IEnumerable<SaveAuction>>()))
            .ReturnsAsync(new List<Sniper.Client.Model.PriceEstimate>() { estimate });
        socket.Prices.Setup(p => p.ApiItemFiltersPostAsync(It.IsAny<ItemRepresent>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        socket.Bazaar.Setup(b => b.GetAllPricesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ItemPrice>());
        return socket;
    }

    [Test]
    public async Task LowestBinLookupWithoutIdSkipsClient()
    {
        var socket = new LinkSocket();

        var result = await HotkeyCommand.TryGetAuction(socket, 0);

        Assert.That(result, Is.Null);
        socket.Auctions.VerifyNoOtherCalls();
    }

    private sealed class LinkSocket : MinecraftSocket
    {
        public override bool IsClosed => false;
        public Mock<IBazaarApi> Bazaar = new();
        public Mock<IPricesApi> Prices = new();
        public Mock<IAuctionsApi> Auctions = new();
        public Mock<ISniperClient> Sniper = new();
        public Mock<Items.Client.Api.IItemsApi> Items = new();
        public Mock<IPlayerStateApi> PlayerState = new();
        public Mock<McConnect.Api.IConnectApi> Connect = new();
        public List<string> Executed = new();
        public override void ExecuteCommand(string command) => Executed.Add(command);
        public void SetLifecycle(ModSessionLifesycle lifecycle) => sessionLifesycle = lifecycle;
        public List<System.Exception> ErrorExceptions = new();
        public List<ChatPart> DialogParts = new();
        public string DialogText => string.Join("", DialogParts.Select(p => p.text));

        public override string Error(System.Exception exception, string message = null, string additionalLog = null)
        {
            ErrorExceptions.Add(exception);
            return null;
        }

        public override void Dialog(System.Func<SocketDialogBuilder, DialogBuilder> creation)
            => DialogParts.AddRange(creation(new SocketDialogBuilder(this)).Build());

        public override void SendMessage(string text, string clickAction = null, string hoverText = null)
            => DialogParts.Add(new ChatPart(text, clickAction, hoverText));

        public override T GetService<T>()
        {
            if (typeof(T) == typeof(PlayerDataAccess))
                return (T)(object)new PlayerDataAccess(Connect.Object);
            if (typeof(T) == typeof(IPlayerStateApi))
                return (T)PlayerState.Object;
            if (typeof(T) == typeof(IBazaarApi))
                return (T)Bazaar.Object;
            if (typeof(T) == typeof(IPricesApi))
                return (T)Prices.Object;
            if (typeof(T) == typeof(ISniperClient))
                return (T)Sniper.Object;
            if (typeof(T) == typeof(Items.Client.Api.IItemsApi))
                return (T)Items.Object;
            if (typeof(T) == typeof(IAuctionsApi))
                return (T)Auctions.Object;
            return Mock.Of<T>();
        }
    }
}

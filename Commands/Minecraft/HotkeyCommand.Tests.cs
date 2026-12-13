using System.Collections.Generic;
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
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class HotkeyCommandTests
{
    // real item nbt, FillDetails needs valid gzipped nbt
    private const string ItemBytes = "H4sIAAAAAAAAAFVTW27aQBS91EDBJI3Uh5SvatI2atOKihICSb5CgFAkSlIgfXyhsT22R7Fn6HicNBvoFip1A+yDpXQhVe9goqr8cH187j33cWwDlOAe92Az5oK5ivr62JE3OSh0ZCp0zgZL06AMeSbcEMwvB5VL4ShGr6gTsZwF5ffcY2cRDRJ8+8eG+x5P5hG9xaShVKyE6DY8XC5aXRrTgB2T5cJ9865Zg0eITbRiItBhhh7UYAfBjuKadEIq3DW7XtvF/6NXJtj7R/mv4MGagsEeYNgaCM2iiAdsXYZi9l2VPWxqE+NMhAwGA6iYx9ThSUw+mXaPuooGUpCpoi5TiNmI4Zgx0uExxgPhc8E1Ix9Tfr1imIoXnCmXiwBJJuFC3qxebWA8EXyeaYGZvf775w/SZzEZp+IO3l4umm2HR1zfHqMyn0eMTEKpCTw3ywql1AnZJ1QpeZMQqgklmsdsh0xDRuqwiyT2XSt6x/AYjczojdUCW9InOmTwFENvtTtChUdCiTNpSTRVAdPJW+zj2XJxuFxErzHpsCOrck4mMo0ctIRH1q/MCE0Mhr1+b9Rtj7+S0/PPJciPcENmP80xd0MzG6XiZUJO5Q3YsNUz3bW1VtxJNUtsKCicPrHA6vc+oLCFdizF0uM+7hFKCmvM0I8lKEvFAy6mNIAnnXH7bDoY9Wf98aA765wPh73ONLNxZXw5ardHkxk2Y8OGcS0VOmZCo0bRXZ3byKDOfH0p42kLtvj6nLNvq3MiWrCgMDf3y+IK2old4VeS8CTLKSTmolm5gm+skeFFd+WjLK1IeZypFHC2fJpily9q9Ybve0es6jOnVm0cuLR62Gg1q7Vm06l7eLV6a98Cm4prHs3ShBnBezl44ElBNfNmMWJpnMtD2Zw/0TSeo3J88uvLCRKhmH0ZmPQXz6UveuADAAA=";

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

    private static LinkSocket CreateExecuteSocket(System.Exception lowestBinFailure)
    {
        var socket = new LinkSocket();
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
        public Mock<IBazaarApi> Bazaar = new();
        public Mock<IPricesApi> Prices = new();
        public Mock<IAuctionsApi> Auctions = new();
        public Mock<ISniperClient> Sniper = new();
        public void SetLifecycle(ModSessionLifesycle lifecycle) => sessionLifesycle = lifecycle;
        public List<System.Exception> ErrorExceptions = new();
        public List<string> DialogParts = new();
        public string DialogText => string.Join("", DialogParts);

        public override string Error(System.Exception exception, string message = null, string additionalLog = null)
        {
            ErrorExceptions.Add(exception);
            return null;
        }

        public override void Dialog(System.Func<SocketDialogBuilder, DialogBuilder> creation)
            => DialogParts.AddRange(creation(new SocketDialogBuilder(this)).Build().Select(p => p.text));

        public override T GetService<T>()
        {
            if (typeof(T) == typeof(IBazaarApi))
                return (T)Bazaar.Object;
            if (typeof(T) == typeof(IPricesApi))
                return (T)Prices.Object;
            if (typeof(T) == typeof(ISniperClient))
                return (T)Sniper.Object;
            if (typeof(T) == typeof(IAuctionsApi))
                return (T)Auctions.Object;
            return Mock.Of<T>();
        }
    }
}

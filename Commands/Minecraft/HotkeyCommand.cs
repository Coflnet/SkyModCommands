#nullable enable
using System.Text;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Client.Api;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Newtonsoft.Json;
using System.Diagnostics;
using Coflnet.Sky.PlayerState.Client.Api;
using System;
using System.Collections.Generic;
using IBazaarApi = Coflnet.Sky.Bazaar.Client.Api.IBazaarApi;
using Coflnet.Sky.ModCommands.Services;

namespace Coflnet.Sky.Commands.MC;

public class HotkeyCommand : McCommand
{
    /// <summary>
    /// Enchantments worth less than this (or without any bazaar price, eg. from the enchantment table) are left out of the item link
    /// </summary>
    public const int MinEnchantValueForLink = 50_000;

    public override async Task Execute(MinecraftSocket socket, string arguments)
    {
        var parts = Convert<string>(arguments).Split('|');
        if (parts[0] == "upload_item" && parts.Length == 1)
        {
            socket.Dialog(db => db.MsgLine("Please hold an item to use this command with"));
            return;
        }
        var auction = new SaveAuction();
        var nbt = NBT.FillDetails(auction, parts[1], true);
        var lore = string.Join("\n", NBT.GetLore(nbt));
        auction.Context["lore"] = lore;
        socket.SessionInfo.SelectedItem = auction;
        if (parts[0] == "openitemurl")
        {
            socket.Send(Response.Create("openurl", "https://sky.coflnet.com/item/" + auction.Tag));
            return;
        }
        if (parts[0] == "openitemmarket")
        {
            bool isBazaar = await IsOnBazaar(socket, auction.Tag);
            var marketCommand = isBazaar ? $"/bz {auction.ItemName}" : $"/ahs {auction.ItemName}";
            socket.ExecuteCommand(marketCommand);
            return;
        }
        var inventoryTask = LoadLastChest(socket);
        if (parts[0] == "craftbreakdown")
        {
            int itemIndex = await GetItemIndex(auction, inventoryTask);
            socket.ExecuteCommand("/cofl craftbreakdown " + itemIndex);
            return;
        }
        if (socket.Settings.ModSettings.Hotkeys?.TryGetValue(parts[0], out var command) == true)
        {
            socket.ExecuteCommand(command);
            return;
        }
        socket.Dialog(db => db.MsgLine($"Item received {auction.ItemName}", null, auction.Context["lore"]));

        var sniperService = socket.GetService<ISniperClient>();
        var valuesTask = sniperService.GetPrices([auction]);
        Task<string> filterLinkTask = GetLinkWithFilters(socket, auction);

        // Timeout after 8 seconds — price lookups should be near-instant.
        // Longer waits block the WebSocket connection and freeze the user's mod UI.
        Sniper.Client.Model.PriceEstimate price;
        try
        {
            price = (await valuesTask.WaitAsync(TimeSpan.FromSeconds(8))).First();
        }
        catch (TimeoutException)
        {
            socket.Dialog(db => db.MsgLine($"{McColorCodes.RED}Price lookup timed out, please try again, or create a report"));
            return;
        }
        var instaSell = SniperClient.InstaSellPrice(price);
        var lbinAuction = await TryGetAuction(socket, price.Lbin.AuctionId);
        // The lowball offer relies on locating the item in the player's inventory.
        // If that lookup fails (e.g. the player state database is unavailable) we still
        // want to show the rest of the item info, so the offer is just disabled.
        int index = -1;
        bool inventoryAvailable = true;
        try
        {
            index = await GetItemIndex(auction, inventoryTask);
        }
        catch (Exception e)
        {
            inventoryAvailable = false;
            socket.Error(e, "Failed to load inventory for lowball offer");
        }
        var filterLink = await filterLinkTask;

        var isInInventory = index != -1;
        var formattedInstasell = socket.FormatPrice(instaSell.Item1);
        socket.Dialog(db => db.MsgLine($"The value of this item is {McColorCodes.AQUA}{socket.FormatPrice(price.Median)}", null,
                $"Took into account these modifiers:\n{price.MedianKey}")
            .If(() => isInInventory, db => db.CoflCommandButton<LowballCommand>($"{McColorCodes.GREEN}Offer this item to a lowballer", $"offer {index}", "Click to offer this item to lowballers").LineBreak())
            .If(() => !inventoryAvailable, db => db.MsgLine($"{McColorCodes.GRAY}{McColorCodes.STRIKE}Offer this item to a lowballer{McColorCodes.RESET}{McColorCodes.GRAY} (temporarily unavailable)", null,
                "Could not load your inventory right now,\nso lowball offers are unavailable for this item.\nPlease try again later.").LineBreak())
            .If(() => price.Lbin.AuctionId != 0 && lbinAuction != null, db => db
            .MsgLine($"Lowest bin sits at {McColorCodes.AQUA}{socket.FormatPrice(price.Lbin.Price)}", "/viewauction " + lbinAuction!.Uuid, "click to open lbin on ah"))
            .Msg($"To sell quickly list at {McColorCodes.AQUA}{formattedInstasell}", $"copy:{formattedInstasell}", "click to copy")
            .MsgLine($"{McColorCodes.GRAY}[put into chat]", $"suggest:{formattedInstasell}", "click to put \nsuggestion into chat")
            .Button($"Open filter on website", filterLink, "Click to view on SkyCofl Website"));
    }

    public static async Task<bool> IsOnBazaar(IMinecraftSocket socket, string tag)
    {
        return await socket.GetService<Items.Client.Api.IItemsApi>().ItemItemTagGetAsync(tag) is var item && item.Flags!.Value.HasFlag(Items.Client.Model.ItemFlags.BAZAAR);
    }

    private static async Task<List<PlayerState.Client.Model.Item>> LoadLastChest(MinecraftSocket socket)
    {
        // the index of the item would leak what another player has in their inventory
        if (!await socket.GetService<PlayerDataAccess>().CanReadOwn(socket))
            return new();
        return await socket.GetService<IPlayerStateApi>().PlayerStatePlayerIdLastChestGetAsync(socket.SessionInfo.McName);
    }

    private static async Task<int> GetItemIndex(SaveAuction auction, Task<System.Collections.Generic.List<PlayerState.Client.Model.Item>> inventoryTask)
    {
        var inventoryItems = LowballCommand.GetActualInventory(await inventoryTask);
        var auctionItemUUid = auction.FlatenedNBT.TryGetValue("uuid", out var uuidVal) ? uuidVal.Replace("-", "") : null;
        var index = inventoryItems
            .Select((i, idx) => new { i, idx })
            .Where(x => x.i.ExtraAttributes != null
                && x.i.ExtraAttributes.TryGetValue("uuid", out var uuid)
                && (uuid as string)?.Replace("-", "") == auctionItemUUid)
            .Select(x => x.idx)
            .DefaultIfEmpty(-1)
            .First();
        return index;
    }

    public static Task<string> GetLinkWithFilters(MinecraftSocket socket, SaveAuction auction)
    {
        var filterTask = RequestFilters(socket, auction);
        var filterLinkTask = GetLinkFromFilters(auction, filterTask);
        return filterLinkTask;
    }

    /// <summary>
    /// The lowest bin auction is optional decoration, a failing lookup must not hide the rest of the dialog.
    /// </summary>
    internal static async Task<SaveAuction?> TryGetAuction(MinecraftSocket socket, long uid)
    {
        try
        {
            return await GetAuction(socket, uid);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            socket.Error(e, "Failed to load lowest bin auction");
            return null;
        }
    }

    private static async Task<SaveAuction?> GetAuction(MinecraftSocket socket, long uid)
    {
        if (uid == 0)
            return null;
        var auctionClient = socket.GetService<Sky.Api.Client.Api.IAuctionsApi>();
        var auction = await auctionClient.ApiAuctionAuctionUuidGetWithHttpInfoAsync(AuctionService.Instance.GetUuid(uid));
        return JsonConvert.DeserializeObject<SaveAuction>(auction.RawContent);
    }

    private static async Task<System.Collections.Generic.Dictionary<string, string>> RequestFilters(MinecraftSocket socket, SaveAuction auction)
    {
        var priceApi = socket.GetService<IPricesApi>();
        var represent = new Api.Client.Model.ItemRepresent();
        represent.ItemName = auction.ItemName;
        represent.ExtraAttributes = auction.NbtData.Data;
        represent.Enchantments = (await GetValuableEnchantments(socket, auction)).ToDictionary(e => e.Type.ToString(), e => (int)e.Level);
        represent.Count = auction.Count;
        represent.Description = auction.Context["lore"];
        represent.Tag = auction.Tag;

        represent.ExtraAttributes["modifier"] = auction.Reforge.ToString();
        represent.ExtraAttributes["tier"] = auction.Tier.ToString();
        Activity.Current.Log(JsonConvert.SerializeObject(represent));
        return await priceApi.ApiItemFiltersPostAsync(represent);
    }

    private static async Task<List<Enchantment>> GetValuableEnchantments(MinecraftSocket socket, SaveAuction auction)
    {
        var enchantments = auction.Enchantments.GroupBy(t => t.Type).Select(g => g.First()).ToList();
        if (enchantments.Count == 0 || auction.Tag == "ENCHANTED_BOOK")
            return enchantments; // the enchantment is the item itself on books
        try
        {
            var bazaarPrices = await socket.GetService<IBazaarApi>().GetAllPricesAsync();
            var enchantPrices = bazaarPrices.Where(p => p.ProductId.StartsWith("ENCHANTMENT_"))
                .GroupBy(p => p.ProductId).ToDictionary(g => g.Key, g => g.First().BuyPrice);
            return enchantments.Where(e => GetEnchantPrice(enchantPrices, e) >= MinEnchantValueForLink).ToList();
        }
        catch (Exception e)
        {
            socket.Error(e, "Failed to load enchantment prices for item link");
            return enchantments;
        }
    }

    /// <summary>
    /// Tiered enchantments (eg. expertise, compact, champion) level up through use and only sell at level 1,
    /// so higher levels without their own listing are valued at least at the level 1 price
    /// </summary>
    private static double GetEnchantPrice(Dictionary<string, double> enchantPrices, Enchantment enchantment)
    {
        if (enchantPrices.TryGetValue(GetBazaarTag(enchantment.Type, enchantment.Level), out var price))
            return price;
        return enchantPrices.GetValueOrDefault(GetBazaarTag(enchantment.Type, 1));
    }

    private static string GetBazaarTag(Enchantment.EnchantmentType type, int level)
    {
        return $"ENCHANTMENT_{type.ToString().ToUpper()}_{level}";
    }

    private static async Task<string> GetLinkFromFilters(SaveAuction auction, Task<System.Collections.Generic.Dictionary<string, string>> filterTask)
    {
        var filters = await filterTask;
        var filterString = JsonConvert.SerializeObject(filters);
        var filterStringBase64 = System.Convert.ToBase64String(Encoding.UTF8.GetBytes(filterString));
        var filterLink = $"https://sky.coflnet.com/item/{auction.Tag}?itemFilter={filterStringBase64}";
        return filterLink;
    }
}

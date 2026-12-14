using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerState.Client.Api;
using Newtonsoft.Json;
using Coflnet.Sky.Commands.Shared;
using System;
using System.Collections.Generic;
using Coflnet.Sky.ModCommands.Services;

namespace Coflnet.Sky.Commands.MC;

public abstract class ItemSelectCommand<T> : McCommand where T : ItemSelectCommand<T>
{
    protected async Task HandleSelectionOrDisplaySelect(MinecraftSocket socket, string[] args, string context, string hoverPrefix, bool allowBareSlot = false)
    {
        if (socket.SessionInfo.McName == null)
            throw new CoflnetException("not logged in", "Your minecraft account could not be confirmed, please run /cofl verify");
        List<PlayerState.Client.Model.Item> inventory;
        try
        {
            inventory = await CommandLookup.WithTimeout(token => GetInventory(socket, token));
        }
        catch (TimeoutException e)
        {
            socket.Error(e, "Failed to load inventory for item selection");
            socket.Dialog(db => db.MsgLine("Inventory lookup timed out. Please try again."));
            return;
        }
        inventory = FilterItems(inventory);
        int index;
        if (args.Length > 1)
            index = int.Parse(args[^1]);
        else if (!allowBareSlot || !int.TryParse(args.SingleOrDefault(), out index) || index < 0)
        {
            socket.Dialog(db => db.MsgLine("Select the item you want to share").ForEach(inventory.Batch(9),
                    (db, itemRow, i) => db.ForEach(itemRow, (db, item, j)
                        => db.CoflCommand<T>(
                            GetInventoryRepresent(socket, item),
                            $"{context} {i * 9 + j}",
                            $"{hoverPrefix}{item.ItemName}\n{item.Description}")).LineBreak()));
            return;
        }

        if (index < 0 || index >= inventory.Count)
        {
            Activity.Current.Log($"Invalid index {index} for {socket.SessionInfo.McName} in {context}");
            Activity.Current.Log(JsonConvert.SerializeObject(inventory));
            throw new CoflnetException("invalid index", $"The selected item at {index} was not found in inventory");
        }

        var item = inventory[index];
        if (item == null)
        {
            socket.SendMessage(new ChatPart("§cThere is no item in the selected slot"));
            return;
        }
        await SelectedItem(socket, context, item);
    }

    private static async Task<List<PlayerState.Client.Model.Item>> GetInventory(MinecraftSocket socket, CancellationToken cancellationToken)
    {
        await socket.GetService<PlayerDataAccess>().EnsureCanReadOwn(socket, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return await socket.GetService<IPlayerStateApi>().PlayerStatePlayerIdLastChestGetAsync(socket.SessionInfo.McName, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Modify item options before displaying them to the user 
    /// </summary>
    /// <param name="inventory"></param>
    /// <returns></returns>
    protected virtual List<PlayerState.Client.Model.Item> FilterItems(List<PlayerState.Client.Model.Item> inventory)
    {
        return inventory;
    }

    protected static SaveAuction ConvertToAuction(PlayerState.Client.Model.Item item)
    {
        return ItemConversionHelpers.ConvertToAuction(item);
    }

    protected abstract Task SelectedItem(MinecraftSocket socket, string context, PlayerState.Client.Model.Item item);


    private static string GetInventoryRepresent(MinecraftSocket socket, PlayerState.Client.Model.Item item)
    {
        if (string.IsNullOrWhiteSpace(item.ItemName))
            return "§7[   ] ";
        var rarityColor = item.ItemName.StartsWith("§") ? item.ItemName.Substring(0, 2) : "§7";
        var name = Regex.Replace(item.ItemName, @"§[\da-f]", "");
        System.Console.WriteLine(name);
        return $"{rarityColor}[{name.Truncate(2)}] ";
    }
}

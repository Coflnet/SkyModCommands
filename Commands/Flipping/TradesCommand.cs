using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.ModCommands.Services;

namespace Coflnet.Sky.Commands.MC;

[CommandDescription("Recorded item movements (WIP)", 
    "Shows you item movements the mod detected",
    "Targets recoginizing more kinds of flips",
    "Eg. lowballing through trade menu")]
public class TradesCommand : McCommand
{
    private const long CoinsId = 1000001;
    private const int MaxStoredItemLookups = 30;
    internal static TimeSpan StoredItemTimeout { get; set; } = TimeSpan.FromSeconds(3);
    public override bool IsPublic => true;

    public override async Task Execute(MinecraftSocket socket, string arguments)
    {
        await socket.GetService<PlayerDataAccess>().EnsureCanReadOwn(socket);
        var transApi = socket.GetService<ITransactionApi>();
        var transactions = await transApi.TransactionPlayerPlayerUuidGetAsync(Guid.Parse(socket.SessionInfo.McUuid), (int)TimeSpan.FromDays(2).TotalSeconds, DateTime.UtcNow);
        var names = await GetItemNames(socket, transactions.Select(t => t.ItemId));
        socket.Dialog(db => db.MsgLine($"Stored trades:")
            .ForEach(transactions, (db, data) =>
            {
                var start = $" {McColorCodes.RED}-{McColorCodes.RESET}";
                if (data.Type.Value.HasFlag(PlayerState.Client.Model.TransactionType.NUMBER_1))
                    start = $" {McColorCodes.GREEN}+{McColorCodes.RESET}";

                var thing = DescribeItem(socket, data.ItemId, data.Amount, names);
                var age = DateTime.UtcNow - data.TimeStamp;
                var format = age.Days > 0 ? @"d\d\ hh\:mm\:ss" : @"hh\:mm\:ss";
                db.MsgLine($"{start} {thing} {McColorCodes.GRAY}{age.ToString(format)} ago");
            }));
    }

    private static string DescribeItem(MinecraftSocket socket, long itemId, long amount, Dictionary<long, string> names)
    {
        if (itemId == CoinsId)
            return $"{socket.FormatPrice(amount / 10)} coins";
        if (!names.TryGetValue(itemId, out var name))
            return "an item";
        return amount > 1 ? $"{amount}x {name}{McColorCodes.RESET}" : $"{name}{McColorCodes.RESET}";
    }

    /// <summary>
    /// A transaction id is either an item type id or, for unique items, the id of the stored item.
    /// Ids that can't be resolved are left out of the result.
    /// </summary>
    private static async Task<Dictionary<long, string>> GetItemNames(MinecraftSocket socket, IEnumerable<long> itemIds)
    {
        var ids = itemIds.Distinct().ToList();
        var typeIds = ids.Where(id => id > 0 && id < CoinsId).ToHashSet();
        var storedIds = ids.Where(id => id > int.MaxValue).Take(MaxStoredItemLookups);
        using var timeout = new CancellationTokenSource(StoredItemTimeout);
        var stored = await Task.WhenAll(storedIds.Select(id => GetStoredItemName(socket, id, timeout.Token)));
        var names = await GetTypeNames(socket, typeIds);
        foreach (var (id, name) in stored.Where(s => !string.IsNullOrEmpty(s.name)))
        {
            names[id] = name;
        }
        return names;
    }

    private static async Task<Dictionary<long, string>> GetTypeNames(MinecraftSocket socket, HashSet<long> ids)
    {
        if (ids.Count == 0)
            return new();
        try
        {
            var names = (await socket.GetService<Items.Client.Api.IItemsApi>().ItemNamesGetAsync())
                .ToDictionary(i => i.Tag, i => i.Name);
            return socket.GetService<ItemDetails>().TagLookup
                .Where(t => ids.Contains(t.Value) && !string.IsNullOrEmpty(names.GetValueOrDefault(t.Key)))
                .ToDictionary(t => (long)t.Value, t => names[t.Key]);
        }
        catch (Exception e)
        {
            dev.Logger.Instance.Error(e, "loading item names for trades");
            return new();
        }
    }

    private static async Task<(long id, string name)> GetStoredItemName(MinecraftSocket socket, long id, CancellationToken cancel)
    {
        try
        {
            var item = await socket.GetService<PlayerState.Client.Api.IItemsApi>().ApiItemsIdGetAsync(id, cancellationToken: cancel).WaitAsync(cancel);
            return (id, item?.ItemName);
        }
        catch (Exception e)
        {
            dev.Logger.Instance.Error(e, "loading traded item " + id);
            return (id, null);
        }
    }
}
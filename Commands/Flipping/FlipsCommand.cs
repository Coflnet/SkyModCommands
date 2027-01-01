using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Dialogs;

namespace Coflnet.Sky.Commands.MC;

[CommandDescription("Shows your flips for the last x days",
    "Usage /flips [sort] [days] [page]",
    "Where sort is one of: profit, best, time, recent, name, price",
    "Days is the number of days to look back",
    "Page is the page to show (default 1)")]
public class FlipsCommand : ReadOnlyListCommand<Shared.FlipDetails>
{
    public override bool IsPublic => true;
    public FlipsCommand()
    {
        sorters.Add("profit", e => e.OrderByDescending(f => f.Profit));
        sorters.Add("best", e => e.OrderByDescending(f => f.Profit));
        sorters.Add("time", e => e.OrderByDescending(f => f.SellTime));
        sorters.Add("recent", e => e.OrderByDescending(f => f.SellTime));
        sorters.Add("name", e => e.OrderBy(f => f.ItemName));
        sorters.Add("price", e => e.OrderByDescending(f => f.SoldFor));
    }

    protected override void Format(MinecraftSocket socket, DialogBuilder db, Shared.FlipDetails f)
    {
        var changes = string.Join("\n", f.PropertyChanges.Select(p => $"{p.Description:g} {socket.formatProvider.FormatPrice(p.Effect)}"));
        db.Msg($"{socket.formatProvider.GetRarityColor(Enum.Parse<Tier>(f.Tier, true))}{f.ItemName} {(f.Profit > 0 ? McColorCodes.GREEN : McColorCodes.RED)}Profit: {socket.formatProvider.FormatPrice(f.Profit)}",
                        $"https://sky.coflnet.com/auction/{f.OriginAuction}",
                        $"Sold at: {f.SellTime:g}\nFound first by: {(LowPricedAuction.FinderType)f.Finder}"
                        + $"Profit Changes: \n{changes}")
            .Msg($" Sell", $"https://sky.coflnet.com/auction/{f.SoldAuction}", "Opens the flip sell on the website");
    }

    protected override async Task<IEnumerable<Shared.FlipDetails>> GetElements(MinecraftSocket socket, string val)
    {
        // [sort] [days] [page]
        var argCount = val.Split(' ').Length;
        var dasys = val.Split(' ').Where(p => int.TryParse(p, out _)).FirstOrDefault();
        if (int.TryParse(dasys, out int days))
        {
            val = val.Substring(0, val.Length - dasys.Length);
        }
        else if (dasys == null)
        {
            days = 7;
            socket.Dialog(db => db.MsgLine($"No days/sort order specified, \n"
                    + "using 7 days and most recent first, \n"
                    + $"format is: {McColorCodes.AQUA}/flips [sort] [days] [page]", null,
                $"Available sorters: {string.Join(", ", sorters.Keys)}\n"
                + $"Sorters are optional\n"
                ));
        }
        else
        {
            throw new CoflnetException("invalid_days", "Format is: /flips [sort] [days] [page]");
        }
        var denied = DeniedMessage(days, await socket.UserAccountTier());
        if (denied != null)
            throw new CoflnetException("not_allowed", denied);
        var accounts = await socket.sessionLifesycle.GetMinecraftAccountUuids();
        var response = await socket.GetService<FlipTrackingService>().GetPlayerFlips(accounts, TimeSpan.FromDays(days));
        return response.Flips;
    }

    /// <summary>Returns why the tier may not see this many days of flips, or null when allowed.</summary>
    internal static string DeniedMessage(int days, Shared.AccountTier tier)
    {
        if (tier >= Shared.AccountTier.PREMIUM_PLUS)
            return null;
        if (tier >= Shared.AccountTier.PREMIUM)
            return days > FlipHistoryLimit.PremiumDays
                ? $"You need to be premium plus to see more than {FlipHistoryLimit.PremiumDays} days of flips" : null;
        return days > FlipHistoryLimit.FreeDays
            ? $"You need to be premium to see more than {FlipHistoryLimit.FreeDays} days of flips" : null;
    }

    protected override string RemoveNonPageArguments(string arguments)
    {
        // the first number is the day count, the page comes after it
        var tokens = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var dayIndex = tokens.FindIndex(t => int.TryParse(t, out _));
        if (dayIndex >= 0)
            tokens.RemoveAt(dayIndex);
        return string.Join(" ", tokens);
    }

    protected override string GetTitle(string arguments)
    {
        return "Your flips for the last " + arguments.Split(' ').Where(p => int.TryParse(p, out _)).FirstOrDefault() + " days";
    }

    protected override string GetId(Shared.FlipDetails elem)
    {
        return elem.ItemName + elem.ItemTag + elem.PricePaid;
    }
}

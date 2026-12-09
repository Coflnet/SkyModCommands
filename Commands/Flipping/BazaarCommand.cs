using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coflnet.Sky.Bazaar.Flipper.Client.Api;
using Coflnet.Sky.Bazaar.Flipper.Client.Model;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.PlayerState.Client.Api;
using static Coflnet.Sky.Commands.MC.BazaarCommand;
using Coflnet.Sky.ModCommands.Services;
namespace Coflnet.Sky.Commands.MC;

[CommandDescription(
    "A list of the top bazaar flips",
    "Allows you to see the most profitable",
    "bazaar flips currently available",
    "It assumes that you make buy and sellers",
    "and includes the §b1.125% sell-side fee",
    "(as used by the planner)",
    "/bz [active|investing|both] [hours] [budget] - personal plan",
    "/bz track <quoteId> <itemTag> - follow a recommendation",
    "/bz history [days] - default is 7 days")]
public partial class BazaarCommand : ReadOnlyListCommand<Element>
{
    public override bool IsPublic => true;
    protected override string Title => "Top Bazaar Flips";
    protected override string NoMatchText => $"No match found, maybe a typo or manipulated items are hidden";

    protected override async Task<bool> CanRun(MinecraftSocket socket, string args)
    {
        var trimmed = Convert<string>(args).ToLower();
        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var subCommand = parts.FirstOrDefault();
        var isList = subCommand == "l" || subCommand == "list";
        
        // Parse days parameter
        float days = 7; // default to 7 days
        if (parts.Length > 0 && float.TryParse(parts.Last(), out var parsedDays))
        {
            days = parsedDays;
            // Remove the days parameter from subCommand if it was the only part
            if (parts.Length == 1)
            {
                subCommand = null;
            }
            else if (parts.Length == 2 && (subCommand == "h" || subCommand == "history" || isList))
            {
                // Keep subCommand, just remove days from consideration
            }
        }
        
        if (subCommand != "h" && subCommand != "history" && !isList)
        {
            socket.Dialog(db => db.MsgLine("Check out your profit with /cl bz history", "/cofl bz history", $"Click to view your bazaar profit history\nOr run {McColorCodes.AQUA}/cofl bz h"));
            return true;
        }
        var bazaarProfitService = socket.GetService<IBazaarProfitApi>();

        // gather all verified MC accounts for this user
        var allAccounts = (await socket.sessionLifesycle.GetMinecraftAccountUuids()).ToList();
        // the list always contains the account connected as, which is only a claim
        if (!await socket.GetService<PlayerDataAccess>().CanReadOwn(socket))
            allAccounts.Remove(socket.SessionInfo.McUuid);
        IEnumerable<string> accounts;
        string who = null;
        if (parts.Length > 1 && !int.TryParse(parts[1], out _))
        {
            // single account name specified, resolve and verify ownership
            var accountName = parts[1];
            var uuid = await socket.GetPlayerUuid(accountName);
            if (!allAccounts.Contains(uuid))
                throw new CoflnetException("not_verified", $"The account {accountName} is not one of your verified accounts");
            accounts = new[] { uuid };
            who = accountName;
        }
        else
        {
            accounts = allAccounts;
        }

        if (isList)
        {
            // request completed flips for all linked accounts in parallel and merge
            var flipsPerAccount = await Task.WhenAll(accounts.Select(a =>
                bazaarProfitService.BazaarProfitFlipsPlayerUuidGetAsync(Guid.Parse(a), DateTime.UtcNow.AddDays(-days), DateTime.UtcNow, 10)));
            var completedFlips = flipsPerAccount.SelectMany(x => x).OrderBy(f => f.SoldAt).ToList();
            var accountCount = accounts.Count();

            socket.Dialog(db =>
            {
                var header = who != null ? $"§6Last Completed Bazaar Flips for {who}§r"
                    : accountCount > 1 ? $"§6Last Completed Bazaar Flips (across {accountCount} accounts)§r"
                    : $"§6Last Completed Bazaar Flips§r";
                db.MsgLine(header);
                if (completedFlips.Count == 0)
                {
                    db.MsgLine($"§7No completed flips in the last {days} days§r");
                    return db;
                }
                foreach (var flip in completedFlips.AsEnumerable().Reverse())
                {
                    var profit = (double)flip.Profit/10;
                    var color = profit >= 0 ? McColorCodes.GREEN : McColorCodes.RED;
                    db.MsgLine($"{McColorCodes.GOLD}{flip.Amount}{McColorCodes.GRAY}x§7{flip.ItemName}§r: {McColorCodes.YELLOW}{socket.FormatPrice(flip.BuyPrice/10)}§r -> §a{socket.FormatPrice(flip.SellPrice/10)}§r => {color}{socket.FormatPrice(profit)}§r",
                        $"https://sky.coflnet.com/bazaar/item/{flip.ItemTag}",
                        $"{McColorCodes.GRAY}Bought: {McColorCodes.AQUA}{socket.FormatPrice((double)flip.BuyPrice / 10)}\n" +
                        $"{McColorCodes.GRAY}Sold:  {McColorCodes.AQUA}{socket.FormatPrice((double)flip.SellPrice / 10)}\n" +
                        $"{McColorCodes.GRAY}Profit: {(profit >= 0 ? McColorCodes.GREEN : McColorCodes.RED)}{socket.FormatPrice(profit)}{McColorCodes.GRAY}\n" +
                        $"{McColorCodes.GRAY}Items flipped: {McColorCodes.GOLD}{flip.Amount}\n" +
                        $"{McColorCodes.GRAY}Completed: {McColorCodes.DARK_GRAY}{socket.formatProvider.FormatTime(DateTime.UtcNow - flip.SoldAt)}\n" +
                        $"{McColorCodes.YELLOW}Click to view {McColorCodes.AQUA}{flip.ItemName}{McColorCodes.GRAY} on the website");
                }
                return db;
            });
            return false;
        }

        // request summaries for all linked accounts and aggregate totals
        var summaries = await Task.WhenAll(accounts.Select(a =>
            bazaarProfitService.BazaarProfitSummaryPlayerUuidGetAsync(Guid.Parse(a), DateTime.UtcNow.AddDays(-days), DateTime.UtcNow, 1500)));

        var totalProfit = summaries.Sum(s => s.TotalProfit);
        var flipCount = summaries.Sum(s => s.FlipCount);
        var outstanding = summaries.Sum(s => s.OutstandingValue);
        var accountCountSummary = accounts.Count();

        socket.Dialog(db =>
            db.MsgLine(who != null ? $"§6Bazaar Profit History for {who} (last {days} days)§r" : $"§6Bazaar Profit History (last {days} days)§r")
            .If(() => who == null && accountCountSummary > 1, d => d.MsgLine($"§7(considering {accountCountSummary} accounts)"))
            .MsgLine($"§7Total Profit: §a{socket.FormatPrice(totalProfit)}")
            .MsgLine($"§7Average Daily Profit: §a{socket.FormatPrice(totalProfit / 7)}")
            .MsgLine($"§7Flips completed: §a{socket.FormatPrice(flipCount)}", "/cofl bz l", "Click to view your last completed flips")
            .MsgLine($"§7Not yet sold: §a{socket.FormatPrice(outstanding)}", null, "Not sold or not claimed\nFlips are only completed when claimed")
        );
        return false;
    }

    protected override async Task<IEnumerable<Element>> GetElements(MinecraftSocket socket, string val)
    {
        var api = socket.GetService<IBazaarFlipperApi>();
        var items = socket.GetService<Items.Client.Api.IItemsApi>();
        var purse = socket.SessionInfo.Purse <= 0 ? 1_000_000 : socket.SessionInfo.Purse;
        if (val.Length > 2) // don't limit if searching for something
            purse = 500_000_000;
        var topFlips = await api.FlipsGetAsync();
        var names = (await items.ItemNamesGetAsync()).ToDictionary(i => i.Tag, i => i.Name);
        var all = topFlips.Where(f => f.BuyPrice < purse).Select(f =>
        {
            var profitmargin = f.BuyPrice / f.MedianBuyPrice;
            var isManipulated = profitmargin > 2 || profitmargin > 1.5 && f.BuyPrice > 7_500_000;
            return new Element
            {
                Flip = f,
                ItemName = names[f.ItemTag],
                IsManipulated = isManipulated
            };
        }).Where(f => !f.IsManipulated || !(socket.Settings?.Visibility?.HideManipulated ?? false))
            .OrderByDescending(e => (int)e.Flip.ProfitPerHour - e.Flip.BuyPrice * 0.0125 * (int)e.Flip.Volume / 168)
            .ToList();
        if (!IsStarterPremium(socket) && val.Length > 2 && !int.TryParse(val, out _))
        {
            // searching for a specific item: everything stays findable, the top 2 spread entries stay hidden
            // behind a placeholder row without hover or click
            foreach (var hidden in all.Take(2))
                hidden.IsHidden = true;
        }
        else if (!IsStarterPremium(socket))
        {
            var shown = FreeTierPlanSampler.SampleIndices(all.Count, socket.UserId, DateTime.UtcNow).Select(i => all[i]).ToList();
            if (all.Count > shown.Count)
                shown.Add(new Element { UpsellHidden = all.Count - shown.Count });
            return shown;
        }
        return all;
    }

    protected override void Format(MinecraftSocket socket, DialogBuilder db, Element elem)
    {
        if (elem.IsHidden)
        {
            db.MsgLine($"{McColorCodes.RED}requires at least starter premium");
            return;
        }
        if (elem.UpsellHidden > 0)
        {
            // deliberately no hover or click: nothing about the hidden entries may leak
            db.MsgLine($"{McColorCodes.GRAY}{elem.UpsellHidden} more recommendations with starter premium");
            return;
        }
        var hourlyVolume = (double)elem.Flip.Volume / 168;
        // its assumed the user has the free bazaar upgrade, maybe load this in the future to be exact
        var fees = elem.Flip.EstimatedFees;
        var profit = elem.Flip.ProfitPerHour;
        var isManipulated = elem.IsManipulated;
        var color = isManipulated ? McColorCodes.GRAY : McColorCodes.GREEN;
        db.MsgLine($"{McColorCodes.GRAY}>{(isManipulated ? "[!]" + McColorCodes.STRIKE : McColorCodes.YELLOW)}{elem.ItemName}{McColorCodes.GRAY}: est {color}{socket.FormatPrice((long)profit)} per hour",
                $"/bz {BazaarUtils.GetSearchValue(elem.Flip.ItemTag, elem.ItemName)}",
                $"{(isManipulated ? McColorCodes.RED + $"Probably manipulated preceed with caution\nYou can hide manipulated items with \n{McColorCodes.AQUA}/cl s hideManipulated true\n\n" : "")}"
                + $"{McColorCodes.YELLOW}{socket.FormatPrice((long)elem.Flip.SellPrice)}->{McColorCodes.GREEN}{socket.FormatPrice((long)elem.Flip.BuyPrice)} {McColorCodes.GRAY}incl. {socket.FormatPrice((long)fees)} fees"
                + $"\n{McColorCodes.GRAY}avg {socket.FormatPrice(hourlyVolume)} sales per hour"
                + $"\n Click to view in bazaar\n{McColorCodes.DARK_GRAY}Requires booster cookie");
    }

    protected override string GetId(Element elem)
    {
        return elem.Flip == null ? "" : elem.Flip.ItemTag + elem.ItemName;
    }

    public class Element
    {
        public BazaarFlip Flip { get; set; }
        public string ItemName { get; set; }
        public bool IsManipulated { get; internal set; }
        /// <summary>Set on the single placeholder entry that tells free users how many entries are hidden.</summary>
        public int UpsellHidden { get; set; }
        /// <summary>Row is shown as a plain placeholder (no hover, no click) because the tier may not see it.</summary>
        public bool IsHidden { get; set; }
    }
}
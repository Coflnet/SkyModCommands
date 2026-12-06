using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using System.Linq;
using Coflnet.Sky.ModCommands.Services;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Coflnet.Sky.Proxy.Client.Api;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Net.Http;

namespace Coflnet.Sky.Commands.MC
{
    /// <summary>
    /// Upload a batch of chat
    /// </summary>
    public class ChatBatchCommand : McCommand
    {

        public override async Task Execute(MinecraftSocket socket, string arguments)
        {
            var batch = JsonConvert.DeserializeObject<List<string>>(arguments);
            if (batch.Count == 0)
                return;
            if (batch[0] == "You cannot view this auction!")
                socket.SendMessage(COFLNET + "You have to use a booster cookie or be on the hub island to open auctions. \nClick to warp to hub", "/hub", "warp to hub");
            if (batch.All(l => l.Contains("§a❈ Defense")))
                return; // dismiss stat update
            var config = socket.GetService<IConfiguration>();
            var playerId = socket.SessionInfo?.McName;
            if (playerId == "Ekwav" || MinecraftSocket.IsDevMode)
                Console.WriteLine("produced chat batch " + string.Join(',', batch));
            WatchAuctionErrors(socket, batch);
            var receivedAt = DateTime.UtcNow;
            _ = BazaarInstantBuy.Forward(socket, batch, receivedAt);
            try
            {
                socket.GetService<IStateUpdateService>().Produce(playerId, new()
                {
                    ChatBatch = batch,
                    ReceivedAt = receivedAt,
                    PlayerId = playerId,
                    Kind = UpdateMessage.UpdateKind.CHAT,
                    UserId = socket.UserId
                });
            }
            catch (Exception e)
            {
                Console.WriteLine("chat produce failed " + e);
                return;
            }
            // one failing line must not drop the remaining lines of the batch
            foreach (var item in batch)
            {
                try
                {
                    await ProcessLine(socket, batch, item);
                }
                catch (Exception e)
                {
                    Console.WriteLine("chat line failed " + e);
                }
            }
        }

        /// <summary>A failing watch must not drop the rest of the batch.</summary>
        private static void WatchAuctionErrors(MinecraftSocket socket, List<string> batch)
        {
            try
            {
                socket.SessionInfo.AuctionWatch?.OnChat(socket, batch);
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "auction watch on chat batch");
            }
        }

        /// <summary>Completes goal steps from confirming chat lines (tests replace it).</summary>
        internal GoalChatHandler GoalHandler { get; set; } = new();

        private async Task ProcessLine(MinecraftSocket socket, List<string> batch, string item)
        {
            if (item.Contains("was filled!"))
            {
                var fillMatch = Regex.Match(item, @"(Buy Order|Sell Offer) for ([\d,]+)x (.+) was filled!");
                if (fillMatch.Success)
                {
                    var fillKey = fillMatch.Groups[2].Value.Replace(",", "") + "x" + fillMatch.Groups[3].Value;
                    socket.SessionInfo.RecentlyFilledOrders.Add((fillKey, DateTime.UtcNow));
                    socket.SessionInfo.RecentlyFilledOrders.RemoveAll(f => f.FilledAt < DateTime.UtcNow.AddSeconds(-30));
                }
            }
            if (item.StartsWith("You purchased"))
            {
                socket.GetService<PreApiService>().PurchaseMessage(socket, item);
            }
            if (GoalChatHandler.IsCandidate(item))
                await GoalHandler.Handle(socket, item);
            if (item.StartsWith("BIN Auction started"))
                await socket.GetService<PreApiService>().ListingMessage(socket, item);
            var secondLine = batch.Last();
            if (secondLine.StartsWith("You claimed"))
                await UpdateSellerAuction(socket, secondLine);
            if (item.StartsWith("Bid of"))
                await CheckBid(socket, item);
            if (item.StartsWith("You must set it to at least"))
                socket.SessionInfo.ToLowListingAttempt = item;
            if(item.Contains("claimed ", StringComparison.OrdinalIgnoreCase) && socket.ModAdapter is AfVersionAdapter af)
            {
                // there is room to place orders/auctions again
                await af.TryToListAuction();
            }
            if (Regex.IsMatch(item, @"\[\d+\] .*: (\d+)m$") && socket.SessionInfo.Purse > 50_000_000)
            {
                socket.Dialog(db => db.MsgLine("It looks like you are lowballing, is that correct? If not please report this on our discord.", null,
                "We are trying to auto detect\nand help with lowballing"));
            }
            if (item.StartsWith("Profile ID: "))
            {
                Console.WriteLine("found profile id " + item);
                socket.SessionInfo.ProfileId = item.Substring("Profile ID: ".Length);
            }
            if (item.Contains("Chameleon"))
            {
                Console.WriteLine("Chameleon: " + item);
            }

            // Process museum donation messages
            if (item.Contains("You donated your") && item.Contains("to the Museum!"))
            {
                var museumService = socket.GetService<IMuseumDonationService>();
                await museumService.ProcessChatMessage(socket.SessionInfo?.McName, item);
            }

            if (item.StartsWith("\nClick th"))
            {
                Console.WriteLine("found reward link");
                var match = Regex.Match(item, @"(https://rewards.hypixel.net/claim-reward/[a-f0-9-]+)");
                if (match.Success)
                {
                    try
                    {
                        await RewardHandler.SendRewardOptions(socket, match);
                    }
                    catch (Exception e)
                    {
                        dev.Logger.Instance.Error(e, "Failed to get reward options");
                        socket.Dialog(db => db.MsgLine("Failed to get reward options. Please report this on our discord."));
                    }
                }
            }

            // Notify Autotip service about tip failures so it can update per-socket state.
            // The Autotip service should track the last tipped person per socket and expose
            // a method such as NotifyTipFailedAsync(MinecraftSocket socket, string targetName).
            if (item.StartsWith("That player is not online, try another user", StringComparison.OrdinalIgnoreCase)
                || item.StartsWith("can't find a player by the name of", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var autotip = socket.GetService<AutotipService>();
                    if (autotip != null)
                    {
                        // Try to extract the target name when present in the message:
                        // e.g. "can't find a player by the name of Foo"
                        string target = null;
                        var m = Regex.Match(item, @"can't find a player by the name of '?\""?(?<name>[^'\""]+)'?\""?", RegexOptions.IgnoreCase);
                        if (m.Success)
                            target = m.Groups["name"].Value.Trim();

                        await autotip.NotifyTipFailedAsync(socket, target, item);
                    }
                }
                catch (Exception ex)
                {
                    Activity.Current?.Log("Autotip notify failed: " + ex);
                }
            }
        }



        internal static bool TryParseBid(string line, out int bid)
        {
            bid = 0;
            var match = Regex.Match(line ?? string.Empty, @"Bid of ([\d,]+) coins");
            return match.Success && int.TryParse(match.Groups[1].Value.Replace(",", ""), out bid);
        }

        private async Task CheckBid(MinecraftSocket socket, string line)
        {
            var uuid = socket.SessionInfo.VerificationBidAuctioneer;
            Activity.Current?.Log("checking bid for player " + uuid);
            if (string.IsNullOrEmpty(uuid))
                return;
            if (!TryParseBid(line, out var bid))
            {
                Activity.Current?.Log("no bid amount found in " + line);
                return;
            }
            if (bid != socket.SessionInfo.VerificationBidAmount)
            {
                socket.Dialog(db => db.MsgLine($"You bid the wrong amount. Please bid the correct amount of {socket.SessionInfo.VerificationBidAmount} to verify your account."));
                return;
            }
            var baseApi = socket.GetService<IBaseApi>();
            await baseApi.BaseAhPlayerIdPostWithHttpInfoAsync(uuid);
            socket.Dialog(db => db.MsgLine($"Registered your verification bid. Waiting for the hypixel api to update to verify the bid.", null, "This can take up to 1 minute."));
        }

        private static async Task UpdateSellerAuction(MinecraftSocket socket, string secondLine)
        {
            var name = Regex.Match(secondLine, @"from (\[.*\] |)(.*)'s auction!").Groups[2];
            if (string.IsNullOrEmpty(name.Value))
            {
                Activity.Current?.Log("no name found in " + secondLine);
                return;
            }
            Activity.Current?.Log("claiming " + name.Value);
            var uuid = await socket.GetPlayerUuid(name.Value, true);
            if (string.IsNullOrEmpty(uuid))
            {
                Activity.Current?.Log("could not resolve uuid for " + name.Value);
                return;
            }
            var baseApi = socket.GetService<IBaseApi>();
            var info = await baseApi.BaseAhPlayerIdPostWithHttpInfoAsync(uuid);
            if (info.StatusCode != System.Net.HttpStatusCode.OK)
            {
                Activity.Current?.Log($"failed to get auction info for {name.Value} {info.StatusCode}");
                return;
            }
        }
    }
}
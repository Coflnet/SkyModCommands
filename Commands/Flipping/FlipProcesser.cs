using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.ModCommands.Tutorials;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;

namespace Coflnet.Sky.Commands.MC
{
    public class FlipProcesser
    {
        private static Prometheus.Counter sentFlipsCount = Prometheus.Metrics.CreateCounter("sky_mod_sent_flips", "How many flip messages were sent");
        private static Prometheus.Counter sentFlipProfit = Prometheus.Metrics.CreateCounter("sky_mod_flip_profit", "Adds up the estimated profit of flips sent");
        private static Prometheus.Counter sentFlipValue = Prometheus.Metrics.CreateCounter("sky_mod_flip_value", "Adds up the estimated value of flips sent");
        private static Prometheus.Histogram flipSendTiming = Prometheus.Metrics.CreateHistogram("sky_mod_send_time", "Full run through time of flips");
        private static Prometheus.Histogram processingTiming = Prometheus.Metrics.CreateHistogram("sky_mod_process_time", "Processing time of flips");
        private static Prometheus.Counter preApiFlipSent = Prometheus.Metrics.CreateCounter("sky_mod_flips_sent_preapi", "Flips sent to a preapi user");

        private readonly ConcurrentDictionary<long, (DateTime SentAt, InstantReason? LocalReason)> SentFlips = new();
        protected MinecraftSocket socket;
        private FlipSettings Settings => socket.Settings;
        private ISpamController spamController;
        private IDelayHandler delayHandler;
        private IDelayExemptList delayExemptList;
        private IFlipMatchTracker matchTracker;
        private ApiUpdateClock apiClock;
        private int waitingBedFlips = 0;
        private int _blockedFlipCounter = 0;
        public int BlockedFlipCount => _blockedFlipCounter;

        public FlipProcesser(MinecraftSocket socket, ISpamController spamController, IDelayHandler delayHandler)
        {
            this.socket = socket;
            this.spamController = spamController;
            this.delayHandler = delayHandler;
            delayExemptList = socket.GetService<IDelayExemptList>();
        }

        public async Task ProcessFlip(LowPricedAuction flip)
        {
            var match = await TryFilter(flip).ConfigureAwait(false);
            if (match == null)
                return;
            await SendMatched(match.Value).ConfigureAwait(false);
        }

        /// <summary>
        /// Filters the whole batch and reports all matches before the first (fairness) wait happens
        /// </summary>
        public async Task ProcessBatch(IEnumerable<LowPricedAuction> flips)
        {
            var matches = new List<(LowPricedAuction f, FlipInstance instance)>();
            foreach (var flip in flips.DistinctBy(f => f.Auction?.Uuid))
            {
                var match = await TryFilterSafe(flip).ConfigureAwait(false);
                if (match != null)
                    matches.Add(match.Value);
            }
            foreach (var match in matches)
            {
                try
                {
                    await SendMatched(match).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    socket.Error(e, "processing flip batch");
                }
            }
        }

        private async Task<(LowPricedAuction f, FlipInstance instance)?> TryFilterSafe(LowPricedAuction flip)
        {
            try
            {
                return await TryFilter(flip).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                socket.Error(e, "processing flip batch");
                return null;
            }
        }

        private async Task<(LowPricedAuction f, FlipInstance instance)?> TryFilter(LowPricedAuction flip)
        {
            if (Settings == null || socket.HasFlippingDisabled())
                return null;
            if (socket.ModAdapter is FullAfVersionAdapter && socket.sessionLifesycle.IsSignedOut)
                return null; // the login prompt tells them what to do

            if (!Settings.IsCompiled)
            {
                BlockedFlip(flip, "loading settings");
                return null;
            }

            var start = DateTime.UtcNow;

            // Early exit conditions
            if (SentFlips.ContainsKey(flip.UId) || !FinderEnabled(flip) || !NotSold(flip) || socket.ModAdapter is not AfVersionAdapter && !CheckHighCompetition(flip))
                return null;
            long maxCostFromPurse = GetMaxCostFromPurse();
            if (flip.Auction.StartingBid >= maxCostFromPurse && socket.SessionInfo.Purse > 0 && flip.Finder != LowPricedAuction.FinderType.USER)
            {
                BlockedFlip(flip, "purse check");
                return null;
            }

            var instance = FlipperService.LowPriceToFlip(flip);

            if (Settings != null && !Settings.FastMode && (Settings.BasedOnLBin || (Settings.Visibility?.LowestBin ?? false) || (Settings.Visibility?.Seller ?? false)))
            {
                await LoadAdditionalInfo(new[] { (flip, instance) }).ConfigureAwait(false);
            }

            if (!IsNoDupplicate(flip) || !FlipMatchesSetting(flip, instance) || !NotBlockedForSpam(instance, flip))
                return null;

            ReportMatch(flip);

            // Add timing info
            var timeToSend = DateTime.UtcNow - flip.Auction.FindTime;
            flip.AdditionalProps["dl"] = timeToSend.ToString();
            flip.AdditionalProps["ft"] = (DateTime.UtcNow - start).ToString();
            return (flip, instance);
        }

        private void ReportMatch(LowPricedAuction flip)
        {
            if (socket.SessionInfo.SessionTier <= AccountTier.NONE)
                return;
            try
            {
                matchTracker ??= DiHandler.ServiceProvider.GetService<IFlipMatchTracker>();
                matchTracker?.ReportMatch(flip.UId, socket.SessionInfo.SessionTier);
            }
            catch (Exception)
            {
                // reporting is best effort and must never block sending
            }
        }

        private async Task SendMatched((LowPricedAuction f, FlipInstance instance) match)
        {
            var flip = match.f;
            var instance = match.instance;
            using (var span = socket.CreateActivity("Flip", socket.ConSpan)
            ?.AddTag("uuid", flip.Auction.Uuid)
            .AddTag("batchSize", 1))
            {
                try
                {
                    span.Log($"Before send {DateTime.UtcNow.TimeOfDay:hh\\:mm\\:ss\\.fff}");
                    await SendAfterDelay(new[] { (flip, instance) }).ConfigureAwait(false);
                    span.Log($"After send {DateTime.UtcNow.TimeOfDay:hh\\:mm\\:ss\\.fff}");
                    span.Log(JsonConvert.SerializeObject(new[] { new Dictionary<string, string>(flip.AdditionalProps) }));
                }
                catch (Exception e)
                {
                    socket.Error(e, "sending flip");
                }
            }

            // Clean up old sent flips
            if (SentFlips.Count > 700)
            {
                foreach (var item in SentFlips.Where(i => i.Value.SentAt < DateTime.UtcNow - TimeSpan.FromMinutes(2)).ToList())
                {
                    SentFlips.TryRemove(item.Key, out _);
                }
            }

            // Prune the LastSent queue
            while (socket.LastSent.Count > 30)
                socket.LastSent.TryDequeue(out _);
        }

        public long GetMaxCostFromPurse()
        {
            return socket.SessionInfo.Purse * (Settings.ModSettings.MaxPercentOfPurse == 0 ? 100 : Settings.ModSettings.MaxPercentOfPurse) / 100;
        }

        private bool CheckHighCompetition(LowPricedAuction f)
        {
            if (!Settings.BlockHighCompetitionFlips)
                return true;
            var profit = f.TargetPrice - f.Auction.StartingBid;
            if (!delayExemptList.IsExempt(f) && profit < 8_000_000 && (f.DailyVolume < 20 || profit < 3_500_000))
                return true;
            return BlockedFlip(f, "high competition");
        }

        public bool IsSent(string uuid)
        {
            return SentFlips.ContainsKey(AuctionService.Instance.GetId(uuid));
        }

        public void AddSentFlip(string uuid)
        {
            TryAddSentFlip(AuctionService.Instance.GetId(uuid), null);
        }

        internal bool TryAddSentFlip(long id, InstantReason? localReason)
            => SentFlips.TryAdd(id, (DateTime.UtcNow, localReason));

        public bool TryDropServerDuplicate(string uuid)
        {
            var id = AuctionService.Instance.GetId(uuid);
            if (!SentFlips.TryGetValue(id, out var sent))
                return false;

            // Keep suppressing repeats, but give the server credit for this local decision only once.
            if (sent.LocalReason is { } reason && SentFlips.TryUpdate(id, (sent.SentAt, null), sent))
                CountFlips(-1, reason == InstantReason.Exempt ? -1 : 0);
            return true;
        }

        private async Task LoadAdditionalInfo(IEnumerable<(LowPricedAuction f, FlipInstance instance)> prefiltered)
        {
            foreach (var flipSum in prefiltered)
            {
                var flipInstance = flipSum.instance;
                Settings.GetPrice(flipInstance, out _, out long profit);
                if (!Settings.BasedOnLBin && Settings.MinProfit > profit)
                    continue;
                try
                {
                    await FlipperService.FillVisibilityProbs(flipInstance, Settings).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    socket.Error(e, "filling visibility");
                }
            }
        }

        private bool NotBlockedForSpam(FlipInstance flipInstance, LowPricedAuction f)
        {
            if (Settings.ModSettings.DisableSpamProtection)
                return true;
            if (socket.LastSent.Where(l => l.Auction.Tag == f.Auction.Tag && f.Auction.Start - l.Auction.Start < TimeSpan.FromMinutes(3) && !flipInstance.IsWhitelisted()).Count() >= 3)
                return BlockedFlip(f, "listing spam");
            if (socket.ModAdapter is AfVersionAdapter)
                return true; // doesn't care about being spammed, wants more flips
            if (!spamController.ShouldBeSent(flipInstance))
                return BlockedFlip(f, "spam");
            return true;
        }

        private bool IsNoDupplicate(LowPricedAuction flip)
        {
            // this check is down here to avoid filling up the list
            return !SentFlips.ContainsKey(flip.UId);  // make sure flips are not sent twice
        }

        public bool FlipMatchesSetting(LowPricedAuction flip, FlipInstance flipInstance)
        {
            if (flip == null || Settings == null)
                return false;
            var isMatch = (false, "");
            try
            {
                isMatch = Settings.MatchesSettings(flipInstance);
                if (flip.AdditionalProps == null)
                    flip.AdditionalProps = [];
                flip.AdditionalProps["match"] = isMatch.Item2;
                if (flipInstance.Context == null)
                    flipInstance.Context = [];
                flipInstance.Context["match"] = isMatch.Item2;
            }
            catch (Exception e)
            {
                var id = socket.Error(e, "matching flip settings", JSON.Stringify(flip) + "\n\n" + JSON.Stringify(flip.Auction.Context) + "\n\n" + JSON.Stringify(Settings));
                if (e is CoflnetException c && c.Slug == "compile_error")
                {
                    if (FindCompileError(flipInstance, Settings.WhiteList) || FindCompileError(flipInstance, Settings.BlackList))
                        return false;
                    socket.Dialog(d => d.MsgLine("Your black or whitelist contain an invalid filter that could not be handled automatically, please check your filters or contact support, flip with issue is " + id));
                    return false;
                }
                dev.Logger.Instance.Error(e, "minecraft socket flip settings matching " + id);
                return BlockedFlip(flip, "Error " + e.Message);
            }
            if (Settings != null && !isMatch.Item1)
                return BlockedFlip(flip, isMatch.Item2);
            return true;
        }

        private bool FindCompileError(FlipInstance flipInstance, List<ListEntry> targetList)
        {
            if (targetList == null)
                return false;

            var probeWhiteList = ReferenceEquals(targetList, Settings.WhiteList);
            foreach (var item in targetList.ToList())
            {
                var virtualS = new FlipSettings();
                virtualS.PlayerInfo = socket.SessionInfo;
                if (probeWhiteList)
                    virtualS.WhiteList = [item];
                else
                    virtualS.BlackList = [item];
                try
                {
                    virtualS.MatchesSettings(flipInstance);
                }
                catch (System.Exception ex)
                {
                    targetList.Remove(item);
                    socket.Dialog(d => d.MsgLine(BlacklistCommand.FormatEntry(item) + McColorCodes.RED + " was ignored in your filters because it had an error, please correct or remove it: " + ex.Message));
                    return true;
                }
            }
            return false;
        }

        private bool NotSold(LowPricedAuction flip)
        {
            if (flip.AdditionalProps?.ContainsKey("sold") ?? false)
                return BlockedFlip(flip, "sold");
            else
                return true;
        }

        private bool FinderEnabled(LowPricedAuction flip)
        {
            // Check if Rust finder is enabled but user doesn't own the addon
            if (flip.Finder == LowPricedAuction.FinderType.Rust)
            {
                // Only check rust addon ownership if Rust finder is actually enabled in settings
                if (Settings?.AllowedFinders.HasFlag(LowPricedAuction.FinderType.Rust) ?? false)
                {
                    // Lazy check: only verify ownership when needed
                    if (socket.SessionInfo.RustAddonOwned != true)
                    {
                        if (flip.TargetPrice > 2_000_000 || Random.Shared.NextDouble() < 0.1)
                            return BlockedFlip(flip, "rust addon not owned");
                        else
                            return false;
                    }
                }
                else
                {
                    // Rust finder not enabled in settings, skip it
                    return false;
                }
            }

            if (Settings?.IsFinderBlocked(flip.Finder) ?? false)
                if (flip.Finder == LowPricedAuction.FinderType.USER)
                    return false;
                else if (flip.TargetPrice > 2_000_000 || Random.Shared.NextDouble() < 0.1)
                    return BlockedFlip(flip, "finder " + flip.Finder);
                else
                    return false;
            else
                return true;
        }

        private async Task SendAfterDelay(IEnumerable<(LowPricedAuction f, FlipInstance instance)> flips)
        {
            var flipsWithTime = flips.Select(f => (f.instance, f.f.Auction.Start + TimeSpan.FromSeconds(20) - DateTime.UtcNow, lp: f.f));
            var bedsToWaitFor = flipsWithTime.Where(f => f.Item2 > TimeSpan.FromSeconds(3.1) && !(Settings?.ModSettings.NoBedDelay ?? false));
            var noBed = flipsWithTime.ExceptBy(bedsToWaitFor.Select(b => b.lp.Auction.Uuid), b => b.lp.Auction.Uuid).Select(f => (f.instance, f.lp));
            var toSendInstant = SelectInstant(noBed);
            if (socket?.SessionInfo?.SessionTier >= AccountTier.PREMIUM_PLUS)
                foreach (var item in flips)
                {
                    var fullTime = DateTime.UtcNow - item.f.Auction.FindTime;
                    if (TimeSpan.TryParse(item.f.Auction.Context?.GetValueOrDefault("fT", "xy"), out var ft))
                    {
                        var estimate = (fullTime - ft).TotalSeconds;
                        if (estimate < 5) // ignore outliers
                            processingTiming.Observe(estimate);
                    }
                    flipSendTiming.Observe(fullTime.TotalSeconds);
                }
            if (toSendInstant.Count > 0)
                Activity.Current.Log("Sending instant flips");
            foreach (var item in toSendInstant)
            {
                await SendAndTrackFlip(item.instance, item.lp, DateTime.UtcNow, item.reason).ConfigureAwait(false);
            }
            var toSendDelayed = noBed.ExceptBy(toSendInstant.Select(b => b.lp.Auction.Uuid), b => b.lp.Auction.Uuid).ToList();
            await SendDelayed(noBed, toSendDelayed).ConfigureAwait(false);
            if (bedsToWaitFor.Count() == 0)
                return;
            _ = socket.TryAsyncTimes(async () =>
            {
                Activity.Current.Log("Waiting for beds");
                // beds
                foreach (var item in bedsToWaitFor.OrderBy(b => b.Item2))
                {
                    item.lp.AdditionalProps["bed"] = item.Item2.ToString();
                    if (socket.sessionLifesycle.CurrentDelay > DelayHandler.MaxSuperPremiumDelay && Random.Shared.NextDouble() < 0.8)
                    {
                        await Task.Delay(item.Item2).ConfigureAwait(false);
                        Activity.Current.Log("Bed await");
                        await SendAndTrackFlip(item.instance, item.lp, DateTime.UtcNow).ConfigureAwait(false);
                        continue;
                    }
                    await WaitForBedToSend(item).ConfigureAwait(false);
                }
            }, "bed wait", 1);
        }

        public enum InstantReason
        {
            None,
            Exempt,
            LikelyBot
        }

        /// <summary>
        /// Decides why (if at all) a flip is sent without the fairness delay.
        /// Evaluation order matches the original inline condition: exemption (only on a lucky draw), then bot check, pre api never instant.
        /// </summary>
        /// <param name="draw">random number in [0,1) drawn for this flip</param>
        public static InstantReason GetInstantReason(double draw, LowPricedAuction lp, FlipInstance instance, IDelayExemptList exemptList, IDelayHandler handler)
        {
            var reason = InstantReason.None;
            if (draw < 0.33 && exemptList.IsExempt(lp))
                reason = InstantReason.Exempt;
            else if (handler.IsLikelyBot(instance))
                reason = InstantReason.LikelyBot;
            if (reason != InstantReason.None && lp.IsPreApi())
                return InstantReason.None;
            return reason;
        }

        internal List<(FlipInstance instance, LowPricedAuction lp, InstantReason reason)> SelectInstant(IEnumerable<(FlipInstance instance, LowPricedAuction lp)> noBed)
        {
            var instant = new List<(FlipInstance instance, LowPricedAuction lp, InstantReason reason)>();
            int total = 0, exempt = 0;
            foreach (var f in noBed)
            {
                total++;
                var reason = GetInstantReason(Random.Shared.NextDouble(), f.lp, f.instance, delayExemptList, delayHandler);
                if (reason == InstantReason.None)
                    continue;
                if (reason == InstantReason.Exempt)
                    exempt++;
                instant.Add((f.instance, f.lp, reason));
            }
            CountFlips(total, exempt);
            return instant;
        }

        private readonly Lock countLock = new();
        private (int Exempt, int Total) delayCounts;
        public (int Exempt, int Total) DelayCounts
        {
            get { lock (countLock) return delayCounts; }
        }

        /// <summary>
        /// Flips of this connection that went through the delay decision (no bed wait)
        /// </summary>
        public int NoBedFlipCount => DelayCounts.Total;
        /// <summary>
        /// Part of <see cref="NoBedFlipCount"/> sent without delay because the item is on the exempt list
        /// </summary>
        public int ExemptInstantFlipCount => DelayCounts.Exempt;

        internal void CountFlips(int total, int exempt)
        {
            if (total == 0)
                return;
            lock (countLock)
            {
                delayCounts.Total = Math.Max(0, delayCounts.Total + total);
                delayCounts.Exempt = Math.Max(0, delayCounts.Exempt + exempt);
            }
        }

        private async Task SendDelayed(IEnumerable<(FlipInstance instance, LowPricedAuction lp)> noBed, IEnumerable<(FlipInstance instance, LowPricedAuction lp)> toSendDelayed)
        {
            var bestFlip = noBed.Select(f => f.instance).MaxBy(f => f.Profit);
            if (bestFlip == null)
                return;
            var beforeWait = DateTime.UtcNow;
            var sendTime = await delayHandler.AwaitDelayForFlip(bestFlip);
            Activity.Current.Log($"Sending flip delayed {sendTime}");
            foreach (var item in toSendDelayed)
            {
                await SendAndTrackFlip(item.instance, item.lp, DateTime.UtcNow, InstantReason.None).ConfigureAwait(false);
                item.lp.AdditionalProps["it"] = beforeWait.ToString();
            }
        }

        private async Task WaitForBedToSend((FlipInstance instance, TimeSpan, LowPricedAuction lp) item)
        {
            Interlocked.Increment(ref waitingBedFlips);
            var flip = item.instance;
            var endsIn = flip.Auction.Start + TimeSpan.FromSeconds(17) - DateTime.UtcNow;
            if (socket.Settings.ModSettings.DisplayTimer)
                socket.sessionLifesycle.StartTimer(endsIn.TotalSeconds, McColorCodes.GREEN + "Bed in: §c");
            socket.SendSound("note.bass");
            if (endsIn > TimeSpan.Zero)
                await Task.Delay(endsIn).ConfigureAwait(false);
            Interlocked.Decrement(ref waitingBedFlips);
            if (waitingBedFlips == 0)
            {
                socket.sessionLifesycle.StartTimer(0, "clear timer");
                socket.ScheduleTimer();
            }
            // update interesting props because the bed time is different now
            flip.Interesting = Helper.PropertiesSelector.GetProperties(flip.Auction)
                            .OrderByDescending(a => a.Rating).Select(a => a.Value).ToList();

            await SendAndTrackFlip(flip, item.lp, flip.Auction.Start + TimeSpan.FromSeconds(19.9)).ConfigureAwait(false);
        }

        private async Task SendAndTrackFlip(FlipInstance item, LowPricedAuction flip, DateTime sendTime, InstantReason? noBedReason = null)
        {
            var isSold = socket.GetService<IIsSold>().IsSold(flip.Auction.Uuid);
            if (isSold)
            {
                BlockedFlip(flip, "sold");
                if (noBedReason.HasValue && (Settings?.Visibility?.HideSoldAuction ?? false))
                    return;
            }
            if (!TryAddSentFlip(flip.Auction.UId, noBedReason))
            {
                // The server can win while a local flip is waiting for its delay.
                if (noBedReason is { } reason)
                    CountFlips(-1, reason == InstantReason.Exempt ? -1 : 0);
                BlockedFlip(flip, "already sent");
                return;
            }
            Activity.Current?.Log("Initiating send");
            await socket.ModAdapter.SendFlip(item).ConfigureAwait(false);
            Activity.Current?.Log("Sent flip");
            ObserveApiRelative(flip);
            if (flip.AdditionalProps.ContainsKey("isRR") && socket.sessionLifesycle.TierManager.HasAtLeast(AccountTier.SUPER_PREMIUM))
                await socket.TriggerTutorial<RoundRobinTutorial>().ConfigureAwait(false);
            if (flip.Finder == LowPricedAuction.FinderType.SNIPER_MEDIAN && flip.Auction.FlatenedNBT.Count >= 3)
                await socket.TriggerTutorial<Flipping>().ConfigureAwait(false);

            var timeToSend = DateTime.UtcNow - item.Auction.FindTime;
            if (isSold)
                return; // no need to track sold flips
            _ = socket.TryAsyncTimes(async () =>
            {
                if (socket.sessionLifesycle.TierManager?.HasAtLeast(AccountTier.SUPER_PREMIUM) ?? false)
                    preApiFlipSent.Inc();
                await Task.Delay(500);

                flip.AdditionalProps["csend"] = (timeToSend).ToString();

                socket.LastSent.Enqueue(flip);
                sentFlipsCount.Inc();
                if (item.Profit > 0)
                {
                    sentFlipProfit.Inc(item.Profit);
                    sentFlipValue.Inc(item.Target);
                }
                if (Settings.DebugMode)
                    socket.SendMessage($"Sent flip {flip.Auction.ItemName} {flip.Auction.StartingBid}->{flip.TargetPrice}", $"https://sky.coflnet.com/auction/{flip.Auction.Uuid}", "Open in browser");

                socket.sessionLifesycle.PingTimer?.Change(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(59));

                if (flip.Auction.FlatenedNBT.TryGetValue("uuid", out var uuid) && !string.IsNullOrEmpty(uuid))
                {
                    var target = (flip.Finder == LowPricedAuction.FinderType.USER && !item.Context.ContainsKey("target")) ? -1 : item.Target;
                    await socket.GetService<IPriceStorageService>().SetPrice(Guid.Parse(socket.SessionInfo.McUuid), Guid.Parse(uuid), target);
                }
                // this has to run after IPriceStorageService.SetPrice to ensure the flip is tracked correctly on prem+
                await socket.GetService<IFlipReceiveTracker>()
                    .ReceiveFlip(item.Auction.Uuid, socket.sessionLifesycle.SessionInfo.McUuid, sendTime);

                if (timeToSend > TimeSpan.FromSeconds(15) && socket.sessionLifesycle.TierManager.HasAtLeast(AccountTier.PREMIUM)
                    && flip.Finder != LowPricedAuction.FinderType.FLIPPER && !(item.Interesting.FirstOrDefault()?.StartsWith("Bed") ?? false))
                {
                    // very bad, this flip was very slow, create a report
                    using var slowSpan = socket.CreateActivity("slowFlip", socket.ConSpan);
                    slowSpan.Log(JsonConvert.SerializeObject(flip.Auction.Context));
                    slowSpan.Log(JsonConvert.SerializeObject(flip.AdditionalProps));
                    ReportCommand.TryAddingAllSettings(socket, slowSpan);
                }

                if (flip.TargetPrice - flip.Auction.StartingBid > 6_000_000 && socket.CurrentRegion == Region.EU)
                    socket.GetService<PreApiService>().CheckHighProfitpurchaser(socket, flip);
            }, "tracking flip");
        }

        private void ObserveApiRelative(LowPricedAuction flip)
        {
            try
            {
                apiClock ??= DiHandler.ServiceProvider.GetService<ApiUpdateClock>();
                ApiRelativeSendMetric.Record(socket.SessionInfo.SessionTier.ToString(), flip, apiClock, DateTime.UtcNow);
            }
            catch (Exception)
            {
                // metrics are best effort
            }
        }

        public bool BlockedFlip(LowPricedAuction flip, string reason)
        {
            if (socket.TopBlocked.Take(100).Any(b => b.Flip.Auction.Uuid == flip.Auction.Uuid && b.Flip.TargetPrice == flip.TargetPrice))
                return false; // don't count block twice
            if (flip.Finder == LowPricedAuction.FinderType.TFM && Random.Shared.Next(0, 100) > 5 && socket.AccountInfo?.UserIdOld > 10)
                return false; // ignore 95% of tfm flips until finished
            socket.TopBlocked.Enqueue(new()
            {
                Flip = flip,
                Reason = reason
            });
            Activity.Current?.SetTag("blocked", reason);
            Interlocked.Increment(ref _blockedFlipCounter);
            return false;
        }

        /// <summary>
        /// Has to be execute once a minute to clean up state 
        /// </summary>
        public void MinuteCleanup()
        {
            spamController.Reset();
        }

        public void PingUpdate()
        {
            _blockedFlipCounter = 0;
        }
    }
}

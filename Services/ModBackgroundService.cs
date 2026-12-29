using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Leaderboard.Client.Api;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Core.Services;
using Coflnet.Sky.FlipTracker.Client.Api;
using fNbt.Tags;
using MessagePack;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using StackExchange.Redis;
using WebSocketSharp;

#nullable enable

namespace Coflnet.Sky.ModCommands.Services;

public class ModBackgroundService : BackgroundService
{
    private IServiceScopeFactory scopeFactory;
    private IConfiguration config;
    private ILogger<ModBackgroundService> logger;
    private FlipperService flipperService;
    private CounterService? counterService;
    IDelayExemptList delayExemptList;
    FilterStateService filterStateService;
    HypixelItemService hypixelItemService;
    DateTime lastFastest = DateTime.UtcNow;
    ItemDetails itemDetails;
    private readonly RedisFlipMatchTracker? matchTracker;
    /// <summary>Keeps the multiplexers referenced for as long as the service lives</summary>
    private RedisBrokerConnector? redisConnector;
    object compareLock = new object();
    private readonly RecentFlipFilter alreadyProcessed = new(TimeSpan.FromMinutes(1));

    private static Prometheus.Counter fastTrackSnipes = Prometheus.Metrics.CreateCounter("sky_fast_snipes", "Count of received fast track redis snipes");
    private static readonly Prometheus.Counter redisFlipTasks = Prometheus.Metrics.CreateCounter(
        "sky_mod_redis_flip_tasks_total", "Redis flip tasks scheduled");
    private static readonly Prometheus.Gauge redisFlipTasksOutstanding = Prometheus.Metrics.CreateGauge(
        "sky_mod_redis_flip_tasks_outstanding", "Redis flip tasks queued or executing");
    private static readonly Prometheus.Gauge redisFlipTasksRunning = Prometheus.Metrics.CreateGauge(
        "sky_mod_redis_flip_tasks_running", "Redis flip tasks whose delegate has started and not completed");
    private static readonly Prometheus.Histogram redisFlipTaskDuration = Prometheus.Metrics.CreateHistogram(
        "sky_mod_redis_flip_task_duration_seconds", "Redis flip task execution duration");

    public ModBackgroundService(
        IServiceScopeFactory scopeFactory,
        IConfiguration config,
        ILogger<ModBackgroundService> logger,
        FlipperService flipperService,
        CounterService? counterService,
        IDelayExemptList iDelayExemptList,
        FilterStateService filterStateService,
        HypixelItemService hypixelItemService,
        ItemDetails itemDetails,
        RedisFlipMatchTracker? matchTracker = null)
    {
        this.matchTracker = matchTracker;
        this.scopeFactory = scopeFactory;
        this.config = config;
        this.logger = logger;
        this.flipperService = flipperService;
        this.counterService = counterService;
        delayExemptList = iDelayExemptList;
        this.filterStateService = filterStateService;
        this.hypixelItemService = hypixelItemService;
        this.itemDetails = itemDetails;
    }
    /// <summary>
    /// Called by asp.net on startup
    /// </summary>
    /// <param name="stoppingToken">is canceled when the applications stops</param>
    /// <returns></returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await itemDetails.LoadLookup();
        await filterStateService.UpdateState();
        logger.LogInformation("Loaded flip filter data");
        await SubscribeToRedisSnipes(stoppingToken);
        logger.LogInformation("set up fast track flipper");
        if (counterService != null)
            await counterService.GetTable().CreateIfNotExistsAsync();
        else
            logger.LogInformation("CounterService not configured, skipping counter table initialization");
        StartDelayExemptRefresh(stoppingToken);
        await hypixelItemService.GetItemsAsync();
        await Task.Delay(1000);
        var client = new WebSocket("ws://localhost:8008/modsocket?SId=123123123123123123&player=test&version=1.5.6-Alpha");
        client.OnOpen += (s, e) =>
        {
            logger.LogInformation("established test connection");
        };
        client.OnError += (s, e) =>
        {
            logger.LogInformation("Could not establish test connection");
        };
        client.Connect();
        await Task.Delay(3000);
        client.Close();
        // Check the closed board on startup and each Monday UTC, including players who are offline.
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;
            try
            {
                using var scope = scopeFactory.CreateScope();
                await EmblemService.AwardChampions(scope.ServiceProvider.GetRequiredService<IScoresApi>(),
                    scope.ServiceProvider.GetRequiredService<IStateUpdateService>(), now, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Failed to award weekly Champion emblems");
                await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
                continue;
            }
            await Task.Delay(now.RoundDown(TimeSpan.FromDays(7)).AddDays(7) - now, stoppingToken);
        }
    }

    private void StartDelayExemptRefresh(CancellationToken stoppingToken)
        => StartDelayExemptRefresh(FetchDelayExemptKeys, delayExemptList, logger, stoppingToken);

    /// <summary>
    /// Starts the periodic reload in the background (does not block the caller)
    /// </summary>
    internal static Task StartDelayExemptRefresh(
        Func<CancellationToken, Task<HashSet<(string, string)>>> fetch, IDelayExemptList list, ILogger logger,
        CancellationToken stoppingToken, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        var refresher = new DelayExemptRefresher(fetch, list, logger, delay);
        return Task.Run(() => refresher.RunAsync(DelayExemptRefresher.DefaultInterval, stoppingToken), stoppingToken);
    }

    private async Task<HashSet<(string, string)>> FetchDelayExemptKeys(CancellationToken token)
    {
        using var scope = scopeFactory.CreateScope();
        var trackerApi = scope.ServiceProvider.GetRequiredService<ITrackerApi>();
        var keys = await trackerApi.GetExemptFlipsAsync(cancellationToken: token);
        return keys.Select(k => (k.ItemTag, k.Key)).ToHashSet();
    }

    public Task SubscribeToRedisSnipes(CancellationToken stoppingToken)
    {
        var entries = config.GetSection("REDIS_FLIP_INSTANCES").Get<string[]>();
        var connector = new RedisBrokerConnector(
            async options => await ConnectionMultiplexer.ConnectAsync(options).ConfigureAwait(false),
            SubscribeConnection,
            logger);
        redisConnector = connector;
        return connector.StartAsync(entries, stoppingToken);
    }

    internal void SubscribeConnection(IConnectionMultiplexer multiplexer, CancellationToken stoppingToken)
    {
        ISubscriber? subscriber = null;
        TryStep("get subscriber", () => subscriber = multiplexer.GetSubscriber(), stoppingToken);
        if (subscriber != null)
        {
            TryStep("subscribe flip match tracker", () => matchTracker?.SubscribeRemote(subscriber), stoppingToken);
            TryStep("subscribe snipes", () => SubscribeSnipes(subscriber), stoppingToken);
        }
        TryStep("log subscribed endpoint", () => LogSubscribedEndpoint(multiplexer), stoppingToken);
        if (subscriber != null)
            TryStep("subscribe heart beat", () => SubscribeBeat(subscriber), stoppingToken);
        TryStep("start background loops", () => StartBackgroundLoops(multiplexer, subscriber, stoppingToken), stoppingToken);
    }

    private void TryStep(string step, Action action, CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        try
        {
            action();
        }
        catch (Exception e)
        {
            stoppingToken.ThrowIfCancellationRequested();
            logger.LogError("redis step '{step}' failed, keeping the connection: {error}", step, RedisErrorText.Describe(e));
        }
    }

    private void SubscribeSnipes(ISubscriber subscriber)
    {
        var hostName = System.Net.Dns.GetHostName();
        subscriber.Subscribe(RedisChannel.Literal("snipes"), (chan, val) =>
        {
            _ = RunRedisFlipTask(async () =>
            {
                try
                {
                    var flip = MessagePackSerializer.Deserialize<LowPricedAuction>(val);
                    if (flip.AdditionalProps.GetValueOrDefault("server") == hostName)
                        return; // already processed
                    if (flip.Finder == LowPricedAuction.FinderType.TFM)
                    {
                        FixTfmMetadata(flip);
                        logger.LogInformation($"scheduled tfm {flip.Auction.Uuid}");
                    }
                    if (flip.Finder == LowPricedAuction.FinderType.Rust)
                    {
                        logger.LogInformation($"Received Rust {JsonConvert.SerializeObject(flip)}");
                        FixRustMetadata(flip);
                        if(flip.Auction.Tag.Contains("DRILL"))
                        {
                            logger.LogInformation($"skipping drill because it is probably wrong");
                            return;
                        }
                    }
                    if (flip.TargetPrice < flip.Auction.StartingBid + 100_000)
                        return; // not actually flipable abort
                    if (!alreadyProcessed.TryAccept((flip.Auction.Uuid, flip.Finder, flip.TargetPrice), DateTime.UtcNow))
                        return; // already processed, possibly by a concurrent delivery from another broker
                    if (flip.Auction.Context.ContainsKey("cname"))
                        flip.Auction.Context["cname"] += McColorCodes.DARK_GRAY + "!";
                    flip.AdditionalProps?.TryAdd("bfcs", "redis");
                    await DistributeFlipOnServer(flip).ConfigureAwait(false);
                    if (flip.TargetPrice - flip.Auction.StartingBid > 2000000)
                        logger.LogInformation($"scheduled bfcs {flip.Auction.Uuid} from {flip.AdditionalProps.GetValueOrDefault("server")} {DateTime.UtcNow.Second}.{DateTime.UtcNow.Millisecond} >{flip.TargetPrice}");
                    var time = DateTime.UtcNow - flip.Auction.FindTime;
                    if (time < TimeSpan.FromSeconds(11))
                    {
                        lock (compareLock)
                            if (lastFastest < DateTime.UtcNow - TimeSpan.FromSeconds(10))
                            {
                                logger.LogInformation($"fastest flip {flip.Auction.Uuid} {time.TotalSeconds:0.00} from {flip.AdditionalProps.GetValueOrDefault("server")}");
                                lastFastest = DateTime.UtcNow;
                            }
                    }
                    fastTrackSnipes.Inc();
                }
                catch (Exception e)
                {
                    logger.LogError(e, "bfcs error on '{val}'", val.ToString());
                }
            });
        });
    }

    private void LogSubscribedEndpoint(IConnectionMultiplexer multiplexer)
    {
        logger.LogInformation("Subscribed to " + multiplexer.IsConnected + multiplexer.GetEndPoints().Select(e =>
        {
            var server = multiplexer.GetServer(e);
            return $" {server.EndPoint.AddressFamily}-" + e.ToString();
        }).First());
    }

    private void SubscribeBeat(ISubscriber subscriber)
    {
        subscriber.Subscribe(RedisChannel.Literal("beat"), (chan, val) =>
        {
            if (val == System.Net.Dns.GetHostName())
                logger.LogInformation("redis heart beat " + val);
        });
    }

    internal virtual void StartBackgroundLoops(IConnectionMultiplexer multiplexer, ISubscriber? subscriber, CancellationToken stoppingToken)
    {
        _ = RunUntilStopped(TimeSpan.FromMinutes(2), () =>
            HeartbeatTick(alreadyProcessed, () => subscriber?.Publish(RedisChannel.Literal("beat"), System.Net.Dns.GetHostName()),
                DateTime.UtcNow, logger), stoppingToken);
        _ = RunUntilStopped(TimeSpan.FromSeconds(150), () =>
            logger.LogInformation($"Status of Redis multiplexer: {multiplexer.IsConnected}"), stoppingToken);
    }

    private async Task RunUntilStopped(TimeSpan interval, Action tick, CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
                stoppingToken.ThrowIfCancellationRequested();
                tick();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception e)
        {
            logger.LogError("redis background loop failed: {error}", RedisErrorText.Describe(e));
        }
    }

    /// <summary>
    /// Prunes the flip dedup map before publishing the heart beat, so a broker that is down
    /// (Publish throws) can neither stop the pruning nor end the heart beat loop.
    /// </summary>
    public static void HeartbeatTick(RecentFlipFilter processed, Action publishBeat, DateTime now, ILogger logger)
    {
        processed.RemoveOlderThan(now - TimeSpan.FromMinutes(2));
        try
        {
            publishBeat();
        }
        catch (Exception e)
        {
            logger.LogWarning("redis heart beat publish failed: {type}", e.GetType().Name);
        }
    }

    private static async Task RunRedisFlipTask(Func<Task> action)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        redisFlipTasksOutstanding.Inc();
        redisFlipTasks.Inc();
        try
        {
            await Task.Run(async () =>
            {
                var startedAt = Stopwatch.GetTimestamp();
                redisFlipTasksRunning.Inc();
                try
                {
                    await action().ConfigureAwait(false);
                }
                finally
                {
                    redisFlipTaskDuration.Observe(Stopwatch.GetElapsedTime(startedAt).TotalSeconds);
                    redisFlipTasksRunning.Dec();
                }
            }, cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            redisFlipTasksOutstanding.Dec();
        }
    }

    protected virtual Task DistributeFlipOnServer(LowPricedAuction flip)
        => flipperService.DeliverLowPricedAuction(flip);

    private static void FixTfmMetadata(LowPricedAuction flip)
    {
        // rarange nbt
        var compound = flip.Auction.NbtData.Root().Get<NbtList>("i")
            ?.Get<NbtCompound>(0);
        if (flip.Auction.Context == null)
            flip.Auction.Context = new();
        NBT.FillFromTag(flip.Auction, compound, true);
        var lore = string.Join("\n", NBT.GetLore(compound));
        flip.Auction.Context["lore"] = lore;
        if (flip.AdditionalProps.TryGetValue("lbin", out var lbin))
        {
            flip.TargetPrice = (long)Math.Min(long.Parse(lbin), flip.TargetPrice);
        }
        else
        {
            flip.AdditionalProps?.TryAdd("capped", "not tfm");
        }
        if (Constants.Vanilla.Contains(flip.Auction.Tag.ToLower()) || flip.Auction.Tag.Contains("MIDAS"))
        {
            flip.TargetPrice = 0;
        }
    }
    private static void FixRustMetadata(LowPricedAuction flip)
    {
        flip.Auction = ConvertAuction(JsonConvert.DeserializeObject<HypixelAuction>(flip.AdditionalProps["auction"]), DateTime.UtcNow);
        // rarange nbt
        var compound = flip.Auction.NbtData.Root().Get<NbtList>("i")
            ?.Get<NbtCompound>(0);
        if (flip.Auction.Context == null)
            flip.Auction.Context = new();
        Console.WriteLine($"Fixing rust metadata for {JsonConvert.SerializeObject(flip.Auction)}");
        var lore = string.Join("\n", NBT.GetLore(compound));
        flip.Auction.Context["lore"] = lore;
        if (flip.AdditionalProps.TryGetValue("lbin", out var lbin))
        {
            flip.TargetPrice = (long)Math.Min(long.Parse(lbin), flip.TargetPrice);
        }
        else
        {
            flip.AdditionalProps?.TryAdd("capped", "not tfm");
        }
        if (Constants.Vanilla.Contains(flip.Auction.Tag.ToLower()) || flip.Auction.Tag.Contains("MIDAS"))
        {
            flip.TargetPrice = 0;
        }
    }

    public static SaveAuction ConvertAuction(HypixelAuction auction, DateTime apiUpdate, DateTime findTime = default)
    {
        if (findTime == default)
            findTime = DateTime.Now;
        var a = new SaveAuction()
        {
            StartingBid = auction.StartingBid,
            ItemName = auction.ItemName,
            End = auction.End,
            Start = auction.Start,

            ProfileId = auction.ProfileId,
            AuctioneerId = auction.Auctioneer,
            Uuid = auction.Uuid,
            Bids = new List<SaveBids>(),
            Bin = auction.BuyItNow, // missing from nuget package
            UId = AuctionService.Instance.GetId(auction.Uuid),
            Context = new Dictionary<string, string>() { { "upT", apiUpdate.ToString() }, { "fT", (findTime - apiUpdate).ToString() }, { "lore", auction.ItemLore } }
        };

        NBT.FillDetails(a, auction.ItemBytes);
        if (Enum.TryParse(auction.Tier, true, out Tier tier))
            a.Tier = tier;
        else
            a.OldTier = auction.Tier;
        if (Enum.TryParse(auction.Category, true, out Category category))
            a.Category = category;
        else
            a.OldCategory = auction.Category;

        if (apiUpdate != default)
            a.FindTime = apiUpdate;
        return a;
    }
    public class HypixelAuction
    {
        public string Uuid { get; set; }
        public string Auctioneer { get; set; }
        [Newtonsoft.Json.JsonProperty("profile_id")]
        public string ProfileId { get; set; }

        [Newtonsoft.Json.JsonProperty("start")]
        public long _start { get; set; }
        [JsonIgnore]
        public DateTime Start
        {
            get
            {
                var convertToDateTime = new DateTime(1970, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc);
                convertToDateTime = convertToDateTime.AddMilliseconds(_start).ToLocalTime();
                return convertToDateTime;
            }
        }

        [Newtonsoft.Json.JsonProperty("end")]
        public long _end { get; set; }
        [JsonIgnore]
        public DateTime End
        {
            get
            {
                var convertToDateTime = new DateTime(1970, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc);
                convertToDateTime = convertToDateTime.AddMilliseconds(_end).ToLocalTime();
                return convertToDateTime;
            }
        }

        [Newtonsoft.Json.JsonProperty("item_name")]
        public string ItemName { get; set; }

        [Newtonsoft.Json.JsonProperty("item_lore")]
        public string ItemLore { get; set; }

        [Newtonsoft.Json.JsonProperty("category")]
        public string Category { get; set; }

        [Newtonsoft.Json.JsonProperty("tier")]
        public string Tier { get; set; }

        [Newtonsoft.Json.JsonProperty("starting_bid")]
        public long StartingBid { get; set; }

        [Newtonsoft.Json.JsonProperty("item_bytes")]
        public virtual string ItemBytes { get; set; }

        [Newtonsoft.Json.JsonProperty("bin")]
        public bool BuyItNow { get; set; }
    }
}

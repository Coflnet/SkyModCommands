using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using System.Diagnostics;
using Newtonsoft.Json;
using WebSocketSharp;
using WebSocketSharp.Server;
using Microsoft.Extensions.DependencyInjection;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using System.Collections.Specialized;
using System.Globalization;
using System.Threading;
using System.Text.RegularExpressions;
#nullable enable
namespace Coflnet.Sky.Commands.MC
{
    /// <summary>
    /// Main connection point for the mod.
    /// Handles establishing, authorization and handling of messages for a session
    /// </summary>
    public class MinecraftSocket : WebSocketBehavior, IFlipConnection, IMinecraftSocket
    {
        public static string COFLNET = "[§1C§6oflnet§f]§7: ";
        public virtual string CurrentRegion => "eu";
        private static readonly Prometheus.Gauge PremUserCount = Prometheus.Metrics.CreateGauge("sky_mod_users", "How many premium users are connected");
        private static readonly ConcurrentDictionary<MinecraftSocket, byte> ActiveSockets = new();

        public long Id { get; private set; }

        internal static System.Collections.Generic.IEnumerable<MinecraftSocket> GetActiveSockets(string userId) =>
            ActiveSockets.Keys.Where(s => !s.IsClosed && s.sessionLifesycle?.AccountInfo?.Value?.UserId == userId);

        internal static IEnumerable<MinecraftSocket> ActiveGuides =>
            ActiveSockets.Keys.Where(s => !s.IsClosed && s.SessionInfo.Guide?.Refresher != null);

        public SessionInfo SessionInfo { get; } = new SessionInfo();

        public FlipSettings Settings
        {
            get
            {
                var settings = sessionLifesycle?.FlipSettings?.Value;
                if (settings != null && !ReferenceEquals(settings.PlayerInfo, SessionInfo))
                    settings.PlayerInfo = SessionInfo;
                return settings!;
            }
        }
        public AccountInfo AccountInfo => sessionLifesycle?.AccountInfo;

        public string Version { get; private set; } = string.Empty;
        public ActivitySource tracer => DiHandler.ServiceProvider.GetRequiredService<ActivitySource>();
        public Activity ConSpan { get; protected set; } = null!;
        public IModVersionAdapter ModAdapter = null!;

        public FormatProvider formatProvider { get; private set; }
        public ModSessionLifesycle sessionLifesycle { get; protected set; } = null!;

        public static bool IsDevMode { get; internal set; } = System.Net.Dns.GetHostName().Contains("ekwav");
        public string ClientIp => DetermineUserIp();
        public virtual string? ConnectionHost => Headers["Host"]?.Split(':')[0];

        internal Task<string> GetLoginOriginIp() => ModLoginOrigin.ResolveAsync(
            GetService<Microsoft.Extensions.Configuration.IConfiguration>(), UserEndPoint?.Address, name => Headers[name]);

        private string DetermineUserIp()
        {
            var directIp = Headers["CF-Connecting-IP"];
            if (string.IsNullOrWhiteSpace(directIp))
                directIp = Headers["X-Forwarded-For"]?.Split(',')[0].Trim();
            if (string.IsNullOrWhiteSpace(directIp))
                directIp = UserEndPoint.Address.ToString();
            if (directIp == "107.152.37.100")
            {
                var forwardedIp = QueryString["ip"];
                return string.IsNullOrWhiteSpace(forwardedIp) ? directIp : forwardedIp;
            }
            return directIp;
        }

        public static readonly ClassNameDictonary<McCommand?> Commands = new ClassNameDictonary<McCommand?>();

        public readonly ConcurrentDictionary<string, FlipInstance> ReceivedConfirm = new();

        public static event Action? NextUpdateStart;
        /// <summary>
        /// The time flips are expected to come in
        /// </summary>
        public static DateTime NextFlipTime { get; internal set; }

        //int IFlipConnection.UserId => int.Parse(sessionLifesycle?.UserId?.Value ?? "0");
        public string UserId
        {
            get
            {
                if (IsDevMode)
                    return "1";
                var id = (sessionLifesycle?.UserId?.Value
                    ?? sessionLifesycle?.AccountInfo?.Value?.UserId)
                    ?? throw new NoLoginException();
                return id;
            }
        }

        public virtual bool IsClosed => ReadyState == WebSocketState.Closed || ReadyState == WebSocketState.Closing;

        public string GameServer => SessionInfo.GameServer;

        public List<LowPricedAuction> LastPurchased { get; } = new List<LowPricedAuction>();

        private static Timer? tenSecTimer;
        private static IAhActive ahActive => DiHandler.GetService<IAhActive>();
        public IAhActive AhActive => ahActive;

        public ConcurrentQueue<BlockedElement> TopBlocked { get; } = new ConcurrentQueue<BlockedElement>();
        public ConcurrentQueue<LowPricedAuction> LastSent { get; } = new ConcurrentQueue<LowPricedAuction>();
        /// <summary>
        /// Triggered when the connection closes
        /// </summary>
        public event Action? OnConClose;
        private int proxySyncRegistered;

        /// <summary>
        /// True when this session is served through a proxy (edge) instance
        /// </summary>
        public bool IsProxySession => Volatile.Read(ref proxySyncRegistered) == 1;

        internal bool TryRegisterProxySync()
        {
            return Interlocked.CompareExchange(ref proxySyncRegistered, 1, 0) == 0;
        }

        public class BlockedElement
        {
            public LowPricedAuction Flip = null!;
            public string Reason = null!;
            public DateTime Now = DateTime.UtcNow;
        }

        public MinecraftSocket()
        {
            formatProvider = new FormatProvider(this);
        }

        public static void BroadcastApplicationStopping()
        {
            foreach (var socket in ActiveSockets.Keys)
                socket.SendMessage(COFLNET + "Server is restarting for an update.",
                    "/cofl start", $"you may experience connection issues for a few seconds.\n{McColorCodes.YELLOW}if it doesn't auto reconnect click this");
        }

        static MinecraftSocket()
        {
            Commands.Add<TestCommand>();
            Commands.Add<SoundCommand>();
            Commands.Add<ReferenceCommand>();
            Commands.Add<ReportCommand>();
            Commands.Add<PurchaseStartCommand>();
            Commands.Add<PurchaseConfirmCommand>();
            Commands.Add<ClickedCommand>();
            Commands.Add<TrackCommand>();
            Commands.Add<ResetCommand>();
            Commands.Add<OnlineCommand>();
            Commands.Add<DelayCommand>();
            Commands.Add<DebugSCommand>();
            Commands.Add<FResponseCommand>();
            Commands.Add<DerpyCommand>();
            Commands.Add<BlacklistCommand>("bl");
            Commands.Add<WhitelistCommand>("wl");
            Commands.Add<MuteCommand>();
            Commands.Add<UnMuteCommand>();
            Commands.Add<VoidCommand>();
            Commands.Add<BlockedCommand>();
            Commands.Add<BlockedImportCommand>();
            Commands.Add<ChatCommand>("c");
            Commands.Add<NickNameCommand>("nick");
            Commands.Add<RateCommand>();
            Commands.Add<TimeCommand>();
            Commands.Add<DialogCommand>();
            Commands.Add<ProfitCommand>();
            Commands.Add<WorstFlipsCommand>();
            Commands.Add<BestFlipsCommand>();
            Commands.Add<LoadFlipHistory>();
            Commands.Add<LeaderboardCommand>("lb");
            Commands.Add<LoserboardCommand>();
            Commands.Add<BuyspeedboardCommand>("bsb");
            Commands.Add<TradesCommand>();
            Commands.Add<FlipsCommand>();
            Commands.Add<AhOpenCommand>();
            Commands.Add<ProfileOpenCommand>();
            Commands.Add<GetMcNameForCommand>();
            Commands.Add<SetCommand>("s");
            Commands.Add<GetCommand>();
            Commands.Add<TopUpCommand>();
            Commands.Add<PurchaseCommand>("buy");
            Commands.Add<RustAddonCommand>("rust");
            Commands.Add<TransactionsCommand>();
            Commands.Add<BalanceCommand>();
            Commands.Add<HelpCommand>("h");
            Commands.Add<LogoutCommand>();
            Commands.Add<UpdatePurseCommand>();
            Commands.Add<UpdateServerCommand>();
            Commands.Add<ChatBatchCommand>();
            Commands.Add<UpdateLocationCommand>();
            Commands.Add<UpdateBitsCommand>();
            Commands.Add<UploadTabCommand>();
            Commands.Add<UploadInventory>();
            Commands.Add<UploadBazaarOrders>();
            Commands.Add<UploadUpperInventory>();
            Commands.Add<UploadScoreboardCommand>();
            Commands.Add<BackupCommand>();
            Commands.Add<RestoreCommand>();
            Commands.Add<CaptchaCommand>();
            Commands.Add<ImportTfmCommand>();
            Commands.Add<ReplayActiveCommand>();
            Commands.Add<WhichBLEntryCommand>();
            Commands.Add<ReminderCommand>();
            Commands.Add<FiltersCommand>();
            Commands.Add<EmojiCommand>();
            Commands.Add<AddReminderTimeCommand>();
            Commands.Add<LoreCommand>();
            Commands.Add<GlobalMuteCommand>();
            Commands.Add<FactCommand>();
            Commands.Add<TutorialCommand>();
            Commands.Add<FlipCommand>();
            Commands.Add<PreApiCommand>();
            Commands.Add<FoundModsCommand>();
            Commands.Add<ShareItemCommand>();
            Commands.Add<ItemInfoCommand>();
            Commands.Add<SellInventoryCommand>();
            Commands.Add<ClientErrorCommand>();
            Commands.Add<CompensateCommand>();
            Commands.Add<ProxyReqSyncCommand>();
            Commands.Add<LbinCommand>("l");
            Commands.Add<RecentCommand>("r");
            Commands.Add<PingCommand>();
            Commands.Add<SetGuiCommand>();
            Commands.Add<FlipperEstimateCommand>();
            Commands.Add<BazaarCommand>("bz");
            Commands.Add<BzOrderCommand>();
            Commands.Add<SwitchRegionCommand>();
            Commands.Add<CopySettingsCommand>();
            Commands.Add<CraftBreakDownCommand>();
            Commands.Add<CookieCommand>();
            Commands.Add<GoalCommand>();
            Commands.Add<OptimizeCommand>("op");
            Commands.Add<FlipSentOnProxy>();
            Commands.Add<SlowDownCommand>();
            Commands.Add<CheapAttribCommand>("ca");
            Commands.Add<OpenUidAuctionCommand>();
            Commands.Add<AttributeUpgradeCommand>("au");
            Commands.Add<SellConfigCommand>();
            Commands.Add<RemoveConfigCommand>();
            Commands.Add<OwnConfigsCommand>();
            Commands.Add<ConfigsCommand>("config");
            Commands.Add<BuyConfigCommand>();
            Commands.Add<LoadConfigCommand>();
            Commands.Add<GiftConfigCommand>();
            Commands.Add<TakeConfigCommand>();
            Commands.Add<RewardHandler.ClaimHypixelRewardCommand>();
            Commands.Add<LicensesCommand>("license");
            Commands.Add<AgreementTermsCommand>("terms");
            Commands.Add<VerifyCommand>("login");
            Commands.Add<UnVerifyCommand>();
            Commands.Add<AttributeFlipCommand>();
            Commands.Add<ForgeCommand>();
            Commands.Add<CraftsCommand>("craft");
            Commands.Add<UpgradePlanCommand>();
            Commands.Add<ConnectCommand>();
            Commands.Add<UpdateCurrentConfigCommand>();
            Commands.Add<SellProfitCommand>();
            Commands.Add<SetTimezoneCommand>();
            Commands.Add<CheapMuseumCommand>("cm");
            Commands.Add<CheapAccessoriesCommand>("mp");
            Commands.Add<LimitsCommand>();
            Commands.Add<AdventCommand>();
            Commands.Add<ShareLoreCommand>();
            Commands.Add<ReplayFlips>();
            Commands.Add<NECCommand>();
            Commands.Add<AhTaxCommand>("t");
            Commands.Add<HotkeyCommand>();
            Commands.Add<KeyBindCommand>();
            Commands.Add<NetworthCommand>();
            Commands.Add<RecipeCommand>();
            Commands.Add<NoLoginCommand>();
            Commands.Add<InstanceSettingsCommand>();
            Commands.Add<AnankeCommand>();
            Commands.Add<Tasks.TaskCommand>();
            Commands.Add<Tasks.TaskDetailsCommand>();
            Commands.Add<Tasks.TaskClaimCommand>();
            Commands.Add<LowballCommand>();
            Commands.Add<BzMoveCommand>();
            Commands.Add<UploadSettingsCommand>();
            Commands.Add<MinionCommand>();
            Commands.Add<FusionFlipCommand>();
            Commands.Add<SearchCommand>();
            Commands.Add<HighlightItemCommand>();
            Commands.Add<GetBazaarFlipsCommand>();
            Commands.Add<AhFlipsCommand>();
            Commands.Add<ApiCommand>();
            Commands.Add<MayorFlipsCommand>();
            Commands.Add<SettingsCommand>();
            Commands.Add<ProxyCommand>();
            Commands.Add<AutoTipCommand>();
            Commands.Add<ConfirmCommand>();
            Commands.Add<BitsCommand>();
            Commands.Add<NpcCommand>();
            Commands.Add<CopperCommand>();
            Commands.Add<EmblemCommand>();

            new MinecraftSocket().TryAsyncTimes(async () =>
            {
                NextUpdateStart += () => Console.WriteLine("next update memmory used " + GC.GetTotalMemory(false));
                NextFlipTime = DateTime.UtcNow + TimeSpan.FromSeconds(70);
                Timer selfTimer = null!;
                selfTimer = new Timer((t) =>
                {
                    try
                    {
                        NextFlipTime = DateTime.UtcNow + TimeSpan.FromSeconds(70);
                        NextUpdateStart?.Invoke();
                        if (DateTime.UtcNow.Minute % 2 == 0)
                            UpdateTimer();
                        if (selfTimer != tenSecTimer)
                            selfTimer?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        dev.Logger.Instance.Error(ex, "sending next update");
                    }
                }, null, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
                tenSecTimer = selfTimer;
                var next = await GetNext10SecTime();
                Console.WriteLine($"started timer to start at {next} now its {DateTime.UtcNow}");
            }, "starting timer");
        }

        private static void UpdateTimer()
        {
            Task.Run(async () =>
            {
                try
                {
                    using var updateSpan = DiHandler.ServiceProvider.GetRequiredService<ActivitySource>().StartActivity("timeupdate");
                    await RefreshTimer(GetNext10SecTime,
                        () => PremUserCount.Set(DiHandler.GetService<FlipperService>().PremiumUserCount),
                        delay => tenSecTimer?.Change(delay, TimeSpan.FromMinutes(1)),
                        next => updateSpan?.SetTag("time", next.ToString(CultureInfo.InvariantCulture)));
                }
                catch (Exception ex)
                {
                    dev.Logger.Instance.Error(ex, "updating ten second timer");
                }
            }, new CancellationTokenSource(15000).Token);
        }

        /// <summary>
        /// Sets the gauge first so a failing or slow update time source can't skip it, then reschedules the timer.
        /// </summary>
        internal static async Task RefreshTimer(Func<Task<DateTime>> getNext, Action setGauge, Action<TimeSpan> changeTimer, Action<DateTime>? onNext = null)
        {
            setGauge();
            var next = await getNext();
            onNext?.Invoke(next);
            changeTimer(DelayUntil(next, DateTime.UtcNow));
        }

        /// <summary>
        /// Delay until <paramref name="next"/>, moved forward by whole steps (minutes by default) while it is in the past.
        /// The timer fires exactly at the previous due time so the delay is often a few ms negative,
        /// which Timer.Change rejects (below -1) or treats as Infinite (-1ms) and disables the timer.
        /// A due time closer than <see cref="MinTimerLead"/> counts as the one that just fired, so the timer can't fire twice in a row.
        /// </summary>
        internal static TimeSpan DelayUntil(DateTime next, DateTime now, TimeSpan? step = null)
        {
            var delay = next - now;
            var stepSize = step ?? TimeSpan.FromMinutes(1);
            var lead = stepSize < MinTimerLead * 2 ? TimeSpan.Zero : MinTimerLead;
            if (delay >= lead)
                return delay;
            var stepsLate = Math.Ceiling((lead - delay) / stepSize);
            return delay + stepSize * stepsLate;
        }

        private static readonly TimeSpan MinTimerLead = TimeSpan.FromSeconds(1);

        private static async Task<DateTime> GetNext10SecTime()
        {
            return (await new NextUpdateRetriever().Get()) - TimeSpan.FromSeconds(12);
        }

        private Activity? CreateActivity(string name, ActivityContext? parent)
        {
            if (parent != null)
                return tracer.StartActivity(name, ActivityKind.Server, parent.Value);
            else
                return tracer.StartActivity(name, ActivityKind.Server);
        }

        public virtual Activity? CreateActivity(string name, Activity? parent = null)
        {
            return CreateActivity(name, parent?.Context);
        }

        protected override void OnOpen()
        {
            StartNewConnectionSpan();
            this.SessionInfo.SessionId = ConSpan.Context.TraceId.ToString();
            SendMessage($"{McColorCodes.BLACK}Connected to SkyCofl",
                        $"https://discord.gg/wvKXfTgCfb",
                        $"Attempting to load your settings on {System.Net.Dns.GetHostName()} conId: {ConSpan.Context.TraceId}");
            base.OnOpen();
            Task.Run(() =>
            {
                using var openSpan = CreateActivity("open", ConSpan)?.AddTag("clientIp", ClientIp);
                try
                {
                    StartConnection();
                }
                catch (Exception e)
                {
                    Error(e, "starting connection");
                }
            }, new CancellationTokenSource(TimeSpan.FromMinutes(5)).Token).ConfigureAwait(false);

            NextUpdateStart -= TenSecBeforeUpdate;
            NextUpdateStart += TenSecBeforeUpdate;
            ActiveSockets.TryAdd(this, 0);
        }

        public void StartNewConnectionSpan()
        {
            var previous = ConSpan;
            ConSpan = CreateActivity("connection") ?? new Activity("connection");
            if (previous != null)
            {
                using var span = CreateActivity("previous", ConSpan);
                span?.SetTag("previous", previous.Context.TraceId);
                using (var previousSpan = CreateActivity("previous", previous))
                {
                    previousSpan?.SetTag("next", ConSpan.Context.TraceId);
                }
                previous?.Dispose();
            }
        }

        protected override void OnError(ErrorEventArgs e)
        {
            Log(e.Message, Microsoft.Extensions.Logging.LogLevel.Error);
            // Errors (eg. a failed send) never close the library session by themselves, only
            // ever raise OnError. Without this the session stays "Open" in the library's session
            // manager forever, even though our app-level state may already be torn down. Abnormal
            // (1006) is a reserved code that is never written to the wire, so this is a safe
            // local-only close for a connection that may already be dead - it mirrors what
            // WebSocketSessionManager.Sweep uses when it reaps stale sessions.
            Close(CloseStatusCode.Abnormal, string.Empty);
        }

        private void StartConnection()
        {
            NameValueCollection args = SetupModAdapter();

            var passedId = args["player"] ?? args["uuid"];
            var playerLoaded = TryAsyncTimes(() => LoadPlayerName(passedId!), "loading PlayerName");
            Activity.Current?.SetTag("player", passedId);

            (Id, var stringId) = GetService<IdConverter>().ComputeConnectionId(passedId, SessionInfo.clientSessionId);
            ConSpan.SetTag("conId", stringId);

            GetService<FlipperService>().AddNonConnection(this, false);
            SetLifecycleVersion(Version);
            Task.Run(async () =>
            {
                try
                {
                    await playerLoaded;
                    await sessionLifesycle.SetupConnectionSettings(stringId);
                }
                catch (Exception e)
                {
                    Error(e, "failed to setup connection");
                    SendMessage(new DialogBuilder().CoflCommand<ReportCommand>("Whoops, we are very sorry but the connection setup failed. If this persists please click this message to create a report.", "failed to setup connection", "create a report"));
                }
            }).ConfigureAwait(false);

            if (ClientIp.StartsWith("147.235.218.") || ClientIp.StartsWith("2a06:c701"))
            {
                using var span = CreateActivity("badIp", ConSpan);
                span?.SetTag("ip", ClientIp)
                    .SetTag("player", passedId)
                    .SetTag("uuid", SessionInfo.McUuid)
                    .SetTag("name", SessionInfo.McName)
                    .SetTag("server", SessionInfo.GameServer)
                    .SetTag("version", Version)
                    .SetTag("SId", SessionInfo.clientSessionId)
                    .SetTag("type", SessionInfo.ConnectionType);
            }

            // sent without waiting for login so tab completion is complete on a fresh install
            HelpCommand.SendCommandList(this);
        }

        protected NameValueCollection SetupModAdapter()
        {
            var args = QueryString;
            if (args["uuid"] == null && args["player"] == null)
                Send(Response.Create("error", "the connection query string needs to include 'player'"));
            if (args["SId"] == null)
            {
                Send(Response.Create("error", "the connection query string needs to include 'SId' with a random string to save login to"));
                SendMessage("§cYou client did not specify a 'SId', your account is vurnable, please update your client to the latest version");
            }
            SessionInfo.clientSessionId = args["SId"].Truncate(60);
            SessionInfo.clientConId = args["cId"]?.Truncate(60);
            if (args["version"] == null)
            {
                Send(Response.Create("error", "the connection query string needs to include 'version' with client version"));
                // return;
            }
            if (args["type"] != null)
            {
                SessionInfo.ConnectionType = args["type"]!;
            }
            Version = args["version"].Truncate(14);

            ModAdapter = Version switch
            {
                "1.3.3-Alpha" => new ThirdVersionAdapter(this),
                "1.3-Alpha" => new ThirdVersionAdapter(this),
                "1.2-Alpha" => new SecondVersionAdapter(this),
                "1.5.0-af" => new FullAfVersionAdapter(this),
                "1.5.1-af" => new FullAfVersionAdapter(this),
                "af-3.0" => new FullAfVersionAdapter(this),
                "af-2.0.0" => new FullAfVersionAdapter(this),
                "af-2.0.1" => new FullAfVersionAdapter(this),
                "1.5.0-afclient" => new AfVersionAdapter(this),
                string v when v.StartsWith("2.") => new BinGuiVersionAdapter(this),
                string v when v.StartsWith("1.9.") => new BinGuiVersionAdapter(this),
                string v when v.StartsWith("1.8.") => new BinGuiVersionAdapter(this),
                string v when v.StartsWith("1.7.") => new BinGuiVersionAdapter(this),
                string v when v.StartsWith("1.6.") => new BinGuiVersionAdapter(this),
                string v when v.StartsWith("1.5.") => new BinGuiVersionAdapter(this),
                string v when v.StartsWith("1.4.") => new InventoryVersionAdapter(this),
                _ => new FirstModVersionAdapter(this)
            };
            Activity.Current?.SetTag("version", Version);
            Activity.Current?.SetTag("server", SessionInfo.GameServer);
            return args;
        }

        public void SetLifecycleVersion(string version)
        {
            sessionLifesycle = version switch
            {
                _ => new InventoryModSession(this)
            };
        }

        public System.Runtime.CompilerServices.ConfiguredTaskAwaitable TryAsyncTimes(Func<Task> action, string errorMessage, int times = 3)
        {
            return Task.Run(async () =>
            {
                for (int i = 0; i < times; i++)
                    try
                    {
                        await action().ConfigureAwait(false);
                        return;
                    }
                    catch (CoflnetException e)
                    {
                        Error(e, errorMessage + $" | run {i}");
                        if (i >= times - 1) // last fail
                            Dialog(db => db.MsgLine(e.Message).AsRed());
                    }
                    catch (Exception e)
                    {
                        Error(e, errorMessage);
                        if (IsClosed)
                            return;
                    }
            }, new CancellationTokenSource(TimeSpan.FromMinutes(5)).Token).ConfigureAwait(false);
        }

        public void RecheckVerifiedAccounts()
        {
            _ = TryAsyncTimes(async () =>
            {
                foreach (var item in AccountInfo.McIds.Where(id => !id.Equals(SessionInfo.McUuid)))
                {
                    var connectedCheck = await GetService<McAccountService>().ConnectAccount(UserId, item);
                    if (connectedCheck.IsConnected)
                        continue;
                    AccountInfo.McIds.Remove(item);
                    await sessionLifesycle.AccountInfo.Update(AccountInfo);
                    Dialog(db => db.MsgLine($"Removed an invalid account from your connected accounts. We are sorry for the inconvenience caused by us working hard to find abusive users"));
                }
            }, "rechecking verification");
        }

        public async Task<string> GetPlayerName(string uuid)
        {
            return await DiHandler.GetService<PlayerName.PlayerNameService>()
                    .GetName(uuid) ?? "unknown";
        }
        public virtual async Task<string> GetPlayerUuid(string name, bool blockError = false)
        {
            for (int i = 0; i < 3; i++)
                try
                {
                    if (name.Length == 32)
                        return name; // already a uuid
                    return await DiHandler.GetService<PlayerName.PlayerNameService>()
                            .GetUuid(name);
                }
                catch (Exception e)
                {
                    Error(e, $"loading uuid for name '{name}'");
                    await Task.Delay(500 * (i * i + 1));
                }
            if (!blockError)
                throw new CoflnetException("name_retrieve", "Could not find the player " + name);
            return string.Empty;
        }

        /// <summary>
        /// Gets a service from DI
        /// </summary>
        /// <typeparam name="T">The type to get</typeparam>
        /// <returns></returns>
        public virtual T GetService<T>() where T : class
        {
            return DiHandler.ServiceProvider.GetRequiredService<T>();
        }

        private async Task LoadPlayerName(string passedId)
        {
            using var loadSpan = CreateActivity("loadPlayerName", ConSpan);
            SessionInfo.McName = passedId;
            var uuid = passedId;
            if (passedId.Length >= 32)
                SessionInfo.McName = await GetPlayerName(passedId);
            else
                uuid = await GetPlayerUuid(passedId, true);
            if (SessionInfo.McName == null || string.IsNullOrEmpty(uuid))
            {
                loadSpan?.SetTag("loading", "externally");
                try
                {
                    var profile = await PlayerSearch.Instance.GetMcProfile(passedId);
                    uuid = profile.Id;
                    SessionInfo.McName = profile.Name;
                    await IndexerClient.TriggerNameUpdate(uuid);
                }
                catch (Exception)
                {
                    throw new CoflnetException("player_not_found", $"Mojang doesn't seem to know a player with the name `{passedId}`. Please check for typos and reconnect.");
                }
            }
            SessionInfo.McUuid = uuid;
            loadSpan?.SetTag("playerId", passedId);
            loadSpan?.SetTag("uuid", uuid);
        }


        private int waiting = 0;
        private readonly AsyncLocal<string?> currentCommand = new();
        private string? premiumPlusRetryCommand;

        protected override void OnMessage(MessageEventArgs e)
        {
            Response a;
            try
            {
                a = JsonConvert.DeserializeObject<Response>(e.Data)
                    ?? throw new JsonSerializationException("The message payload was null");
            }
            catch (JsonException ex)
            {
                SendMessage(COFLNET + "Your command could not be executed.\n" +
                    "Make sure you send a valid json string eg '{\"type\":\"chat\",\"data\":\"\\\\\"Testing\\\\\"\"}' where the data is another json string");
                Error(ex, "parsing command", e.Data);
                return;
            }

            try
            {
                var parallelAllowed = 4;
                var tierManager = sessionLifesycle?.TierManager;
                if (tierManager?.HasAtLeast(AccountTier.PREMIUM_PLUS) == true)
                    parallelAllowed = 8;
                else if (tierManager?.HasAtLeast(AccountTier.STARTER_PREMIUM) == true)
                    parallelAllowed = 6;

                if (waiting > parallelAllowed && (a.type != "chatbatch" && a.type != "uploadScoreboard" && a.type != "updatePurse" || waiting > parallelAllowed + 2))
                {
                    SendMessage(COFLNET + $"You are executing too many commands please wait a bit");
                    return;
                }
                if (e.Data.Contains("dialog") && e.Data.Contains("nobestflip"))
                {
                    HandleCommand(e, null, a);
                    return;
                }
                using var span = CreateActivity("command", ConSpan);
                HandleCommand(e, span, a);
            }
            catch (Exception ex)
            {
                var id = Error(ex, "handling command", e.Data);
                SendMessage(COFLNET + $"An internal error occurred while handling a client message. The error was recorded and can be referenced by {id}");
            }
        }

        private void HandleCommand(MessageEventArgs e, Activity? span, Response? a)
        {
            if (a?.type == null)
            {
                Send(new Response("error", "the payload has to have the property 'type'"));
                return;
            }
            if (IsClosed)
            {
                return;
            }
            span?.SetTag("type", a.type);
            span.Log(a.data);
            if (SessionInfo.clientSessionId.StartsWith("debug"))
                SendMessage("executed " + a.data, "");

            // tokenLogin is the legacy version of clicked
            if (a.type is "tokenLogin" or "clicked")
            {
                ClickCallback(a);
                return;
            }
            var commandType = a.type.ToLower().Trim(' ', '"');
            if (!Commands.TryGetValue(commandType, out var command))
            {
                var closest = Commands.Where(c => c.Value is { IsPublic: true }).Select(c => c.Key).Concat(SetCommand.Options)
                    .Select(c => (cmd: c, dist: Fastenshtein.Levenshtein.Distance(c.ToLower(), commandType))).MinBy(x => x.dist);
                if (SetCommand.Options.Contains(commandType, StringComparer.OrdinalIgnoreCase))
                {
                    closest = (cmd: "s", dist: 0); // set command is always available
                    a.data = a.data.Insert(1, commandType + " ");
                    Dialog(db => db.MsgLine($"You didn't use {McColorCodes.AQUA}/cofl s <setting Name>{McColorCodes.RESET} so we corrected that for you. {McColorCodes.GRAY}(changing settings is done with set command, or s for short)"));
                }
                else if (closest.dist > 1 || SetCommand.Options.Contains(closest.cmd))
                {
                    var altCommand = $"/cofl {closest.cmd} {a.data.Trim('"')}";
                    SendMessage($"{COFLNET}The command '{McColorCodes.ITALIC + commandType + McColorCodes.RESET + McCommand.DEFAULT_COLOR}' is not known. Maybe you meant '{closest}\n",
                                altCommand.Trim('"'),
                                $"Did you mean '{McColorCodes.ITALIC + closest + McColorCodes.RESET + McCommand.DEFAULT_COLOR}'?\nClick to execute\n{McColorCodes.WHITE + altCommand}");
                    return;
                }
                command = Commands[closest.cmd];
            }

            TryAsyncTimes(async () =>
            {
                waiting++;
                if (string.IsNullOrEmpty(SessionInfo?.McUuid))
                    await Task.Delay(1200).ConfigureAwait(false);
                if (sessionLifesycle?.FlipSettings == null)
                    await Task.Delay(2200).ConfigureAwait(false);
                try
                {
                    var chatBatch = commandType == "chatbatch"
                        ? JsonConvert.DeserializeObject<string[]>(a.data)
                        : null;
                    if (commandType == "chatbatch" && (chatBatch == null || chatBatch.Length == 0 || !Regex.IsMatch(chatBatch[0], sessionLifesycle?.PrivacySettings?.Value?.ChatRegex ?? "noMatch")))
                    {
                        waiting--;
                        Console.WriteLine("dropped chatbatch due to regex " + a.data);
                        return; // drop unecessary chatbatch
                    }
                }
                catch (Exception ex)
                {
                    Error(ex, "chatbatch regex");
                }

                if (e.Data == "nobestflip")
                    await InvokeCommand(a, command!);
                else
                {
                    using var commandSpan = CreateActivity(a.type, span);
                    await InvokeCommand(a, command!);
                }
            }, "run client command");
        }

        internal async Task InvokeCommand(Response a, McCommand command)
        {
            var previousCommand = currentCommand.Value;
            try
            {
                currentCommand.Value = FormatCommand(command, a.data);
                if (IsClosed)
                    return;
                await command.Execute(this, a.data).ConfigureAwait(false);
                GuideSession.NotifyActivity(this, command);
            }
            catch (Coflnet.Sky.PlayerState.Client.Client.ApiException e)
            {
                Error(e, "mod command playerstate");
                SendMessage(COFLNET + $"{McColorCodes.RED}{GetApiErrorMessage(e.Message)}");
            }
            catch (Coflnet.Payments.Client.Client.ApiException e)
            {
                Error(e, "mod command payments");
                SendMessage(COFLNET + $"{McColorCodes.RED}{GetApiErrorMessage(e.Message)}");
            }
            catch (CoflnetException e)
            {
                if (e.Slug == UsageRejectionSlug)
                    LogRejection(e, "mod command coflnet");
                else
                    Error(e, "mod command coflnet");
                SendMessage(COFLNET + $"{McColorCodes.RED}{e.Message}");
            }
            catch (Exception ex)
            {
                var id = Error(ex, "mod command");
                SendMessage(COFLNET + $"An error occured while processing your command. The error was recorded and will be investigated soon. You can refer to it by {id}",
                    $"http://{id}", "click to open the id as link (and be able to copy)");
            }
            finally
            {
                currentCommand.Value = previousCommand;
                waiting--;
            }
        }

        internal static string FormatCommand(McCommand command, string data)
        {
            return $"/cofl {command.Slug} {ParseCommandArguments(data)}".TrimEnd();
        }

        private static string ParseCommandArguments(string data)
        {
            // arrays and objects can never be deserialized as string, skip the throw+catch for them
            var trimmed = data.AsSpan().TrimStart();
            if (trimmed.StartsWith("[") || trimmed.StartsWith("{"))
                return data.Trim('"');
            try
            {
                return JsonConvert.DeserializeObject<string>(data) ?? string.Empty;
            }
            catch (JsonException)
            {
                return data.Trim('"');
            }
        }

        public void StoreCurrentCommandForPremiumPlusRetry()
        {
            if (!string.IsNullOrEmpty(currentCommand.Value))
                Interlocked.Exchange(ref premiumPlusRetryCommand, currentCommand.Value);
        }

        public string? TakePremiumPlusRetryCommand()
        {
            return Interlocked.Exchange(ref premiumPlusRetryCommand, null);
        }

        private static string GetApiErrorMessage(string message)
        {
            var json = Regex.Replace(message, "^Error calling [^:]+: ", "");
            try
            {
                return JsonConvert.DeserializeObject<CoflnetException>(json)?.Message ?? json;
            }
            catch (JsonException)
            {
                return json;
            }
        }

        private void ClickCallback(Response? a)
        {
            if (!a?.data?.Contains("/viewauction ") ?? true)
                return;
            TryAsyncTimes(async () =>
            {
                var auctionUuid = JsonConvert.DeserializeObject<string>(a!.data)?.Trim('"').Replace("/viewauction ", "");
                var flip = LastSent.Where(f => f.Auction.Uuid == auctionUuid).FirstOrDefault();
                if (flip != null && flip.Auction.Context != null && !flip.AdditionalProps.ContainsKey("clickT"))
                    flip.AdditionalProps["clickT"] = (DateTime.UtcNow - flip.Auction.FindTime).ToString();
                if (flip != null)
                    SessionInfo.GetAuctionWatch().Opened(flip.Auction.AuctioneerId);
                await GetService<FlipTrackingService>().ClickFlip(auctionUuid, SessionInfo.McUuid);

            }, "click callback", 1);
        }

        protected override void OnClose(CloseEventArgs? e)
        {
            ActiveSockets.TryRemove(this, out _);
            NextUpdateStart -= TenSecBeforeUpdate;
            using var closingSpan = CreateActivity("closing", ConSpan);
            base.OnClose(e);
            try
            {
                GetService<FlipperService>().RemoveConnection(this);
            }
            catch (Exception er)
            {
                dev.Logger.Instance.Error(er, "on close");
            }
            ConSpan.SetTag("close reason", e?.Reason);

            ConSpan?.Dispose();
            OnConClose?.Invoke();
            SessionInfo?.Guide?.Close();
            sessionLifesycle?.Dispose();
            TopBlocked.Clear();
            LastSent.Clear();
            LastPurchased.Clear();
            ReceivedConfirm.Clear();
            sessionLifesycle = null!;
        }

        public new void Close()
        {
            ConSpan?.SetTag("force close", true);
            base.Close();
        }

        public virtual void SendMessage(string text, string? clickAction = null, string? hoverText = null)
        {
            if (ReadyState != WebSocketState.Open)
            {
                RemoveMySelf();
                return;
            }
            try
            {
                if (ModAdapter is BinGuiVersionAdapter && Version.StartsWith("1.6"))
                {
                    ModAdapter.SendMessage(new ChatPart(text, clickAction, hoverText));
                    return;
                }
                Send(Response.Create("writeToChat", new { text, onClick = clickAction, hover = hoverText }));
            }
            catch (Exception e)
            {
                CloseBecauseError(e);
            }
        }

        public virtual void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation)
        {
            var dialog = creation.Invoke(new SocketDialogBuilder(this)).Build();
            if (ModAdapter is not FullAfVersionAdapter && !SessionInfo.IsDebug)
            {
                SendMessage(dialog);
                return;
            }
            // get click command and print them as text
            var commands = new List<string>();
            foreach (var item in dialog)
            {
                if (item.onClick == null)
                    continue;
                commands.Add(item.onClick.ToString());
                item.text += $"{McColorCodes.DARK_AQUA}({commands.Count})";
            }
            SendMessage(dialog.Concat(commands.Select(c => new ChatPart($"{McColorCodes.DARK_AQUA}({commands.IndexOf(c) + 1}){McColorCodes.GRAY} {c} \n"))).ToArray());
        }


        /// <summary>
        /// Execute a command on the client
        /// use with CAUTION
        /// </summary>
        /// <param name="command">The command to execute</param>
        public virtual void ExecuteCommand(string command)
        {
            Send(Response.Create("execute", command));
        }

        public Activity? RemoveMySelf()
        {
            var span = CreateActivity("removing", ConSpan);
            GetService<FlipperService>().RemoveConnection(this);
            sessionLifesycle?.Dispose();
            Task.Run(async () =>
            {
                await Task.Delay(1000).ConfigureAwait(false);
                span?.Dispose();
            });
            return span;
        }

        public virtual bool SendMessage(params ChatPart[] parts)
        {
            if (ReadyState != WebSocketState.Open && ReadyState != WebSocketState.Connecting)
            {
                RemoveMySelf();
                return false;
            }
            try
            {
                ModAdapter.SendMessage(parts);
                return true;
            }
            catch (Exception e)
            {
                CloseBecauseError(e);
                return false;
            }
        }

        public void SendSound(string soundId, float pitch = 1f)
        {
            ModAdapter.SendSound(soundId, pitch);
        }

        private void CloseBecauseError(Exception e)
        {
            dev.Logger.Instance.Log("removing connection because ");
            dev.Logger.Instance.Error(e);
            using var span = CreateActivity("error", ConSpan)?.AddTag("message", e.Message).AddTag("error", "true");
            span?.Dispose();
            Close();
            sessionLifesycle.Dispose();
        }

        public virtual string Error(Exception exception, string? message = null, string? additionalLog = null)
        {
            using var error = CreateActivity("error", ConSpan)?.AddTag("message", message).AddTag("error", "true");
            if (IsDevMode || QueryString["player"] =="Ekwav")
                dev.Logger.Instance.Error(exception, message);

            error?.Log(exception.ToString());
            error?.Log(additionalLog?.Truncate(10_000) ?? "");
            // session state of the error above, not an error of its own
            using var errorContext = CreateActivity("errorContext", error)?.AddTag("message", message);
            errorContext.Log(JsonConvert.SerializeObject(sessionLifesycle?.AccountInfo?.Value));
            errorContext.Log($"session: {JsonConvert.SerializeObject(SessionInfo)}");
            errorContext.Log(JsonConvert.SerializeObject(Settings).Truncate(10_000));
            return error?.Context.TraceId.ToString() ?? string.Empty;
        }

        /// <summary>
        /// Slug of exceptions that only tell the user how a command has to be used
        /// </summary>
        private const string UsageRejectionSlug = "invalid_usage";

        /// <summary>
        /// Records a wrong command usage that was explained to the user, it is no service error
        /// </summary>
        /// <param name="rejection"></param>
        /// <param name="message"></param>
        private void LogRejection(CoflnetException rejection, string message)
        {
            using var span = CreateActivity("rejected", ConSpan)?.AddTag("message", message).AddTag("slug", rejection.Slug);
            span.Log(rejection.Message);
        }

        /// <summary>
        /// Log a message to the connection
        /// </summary>
        /// <param name="message"></param>
        /// <param name="level"></param>
        public void Log(string message, Microsoft.Extensions.Logging.LogLevel level = Microsoft.Extensions.Logging.LogLevel.Information)
        {
            if (level == Microsoft.Extensions.Logging.LogLevel.Error)
            {
                using var error = CreateActivity("error", ConSpan)?.AddTag("message", message).AddTag("error", "true");
            }
            Activity.Current.Log(message);
        }

        public virtual void Send(Response response)
        {
            if (ReadyState == WebSocketState.Closed)
            {
                RemoveMySelf();
                return;
            }
            var json = JsonConvert.SerializeObject(response);
            base.Send(json);
        }

        public async Task<bool> SendFlip(LowPricedAuction flip)
        {
            try
            {
                if (ReadyState != WebSocketState.Open)
                {
                    Log("con check was false " + ReadyState);
                    return false;
                }
                await sessionLifesycle.SendFlipBatch(flip);
            }
            catch (Exception e)
            {
                Error(e, "sending flip", JsonConvert.SerializeObject(flip));
                return false;
            }
            return true;
        }


        public string GetFlipMsg(FlipInstance flip)
        {
            return formatProvider.FormatFlip(flip);
        }


        public string FormatPrice(double price)
        {
            if (Settings?.ModSettings?.ShortNumbers ?? false)
                return FormatProvider.FormatPriceShort(price);
            return string.Format("{0:n0}", price);
        }


        /// <summary>
        /// Tell the client that a flip isn't available anymore
        /// </summary>
        /// <param name="uuid"></param>
        /// <returns></returns>
        public Task<bool> SendSold(string uuid)
        {
            if (ReadyState != WebSocketState.Open)
                return Task.FromResult(false);
            // don't send extra messages
            return Task.FromResult(true);
        }


        private void TenSecBeforeUpdate()
        {
            using var timer = CreateActivity("timer", ConSpan);
            if (ReadyState == WebSocketState.Closed)
            {
                NextUpdateStart -= TenSecBeforeUpdate;
                return;
            }
            sessionLifesycle.HouseKeeping();
            if (HasFlippingDisabled())
            {
                // ping is sent to keep the connection open (after 60 seconds inactivity its disconnected by cloudflare)
                Send(Response.Create("ping", 0));
                timer.Log("flips disabled");
                _ = TryAsyncTimes(() => this.TriggerTutorial<ModCommands.Tutorials.FlipToggling>(), "sending flip tutorial");
                return;
            }

            if (ahActive.IsAhDisabledDerpy)
            {
                Send(Response.Create("ping", 0));
                timer.Log("ah disabled");
                return;
            }

            if (Settings?.ModSettings?.DisplayTimer ?? false)
            {
                var mod = Settings.ModSettings;
                if (mod.TimerSeconds == 0)
                    sessionLifesycle.StartTimer(10 - SessionInfo.RelativeSpeed.TotalSeconds);
                else
                {
                    ScheduleTimer(mod, timer);
                }
            }
            else
                timer.Log("timer disabled");
            if (!(Settings?.ModSettings?.BlockTenSecondsMsg ?? true))
            {
                SendMessage(
                            COFLNET + "Flips in 10 seconds",
                            null,
                            $"The Hypixel API will update in about 10 seconds. Get ready to receive the latest flips. \n"
                            + "(this is an automated message being sent 50 seconds after the last update)\n"
                            + $"you can toggle this message with {McColorCodes.AQUA}/cofl set modblockTenSecMsg");

                if (Settings?.ModSettings?.PlaySoundOnFlip ?? false)
                    SendSound("note.hat", 1);
            }
            if (!SessionInfo.VerifiedMc)
            {
                timer.Log("not verified");
                return;
            }
            var expiresAt = sessionLifesycle.TierManager.ExpiresAt;
            if (sessionLifesycle.TierManager.HasAtLeast(AccountTier.PREMIUM) && expiresAt > DateTime.UtcNow && expiresAt < DateTime.UtcNow + TimeSpan.FromMinutes(2)
                && AccountInfo?.ExpiresAt < DateTime.UtcNow + TimeSpan.FromMinutes(2))
            {
                TryAsyncTimes(async () =>
                {
                    using var tierSpan = CreateActivity("tierExpire", timer);
                    await sessionLifesycle.TierManager.RefreshTier();
                    var updated = await sessionLifesycle.TierManager.GetCurrentTierWithExpire();
                    if (updated.expiresAt > DateTime.UtcNow.AddMinutes(2))
                        return;
                    tierSpan?.Log($"reloaded tier {JsonConvert.SerializeObject(updated)} userId:{sessionLifesycle?.UserId?.Value}");
                    var minutesLeft = (int)(expiresAt - DateTime.UtcNow).TotalMinutes;
                    (string? name, string? slug) = updated.tier switch
                    {
                        AccountTier.SUPER_PREMIUM => ($"{McColorCodes.RED}pre api", "pre_api"),
                        AccountTier.PREMIUM_PLUS => ($"{McColorCodes.GOLD}premium+", "premium_plus"),
                        AccountTier.PREMIUM => ($"{McColorCodes.GREEN}premium", "premium"),
                        AccountTier.STARTER_PREMIUM => ($"{McColorCodes.WHITE}starter premium", "starter_premium"),
                        _ => (null, null)
                    };
                    if (slug != null)
                        Dialog(db => db.MsgLine($"{McColorCodes.RED}-----------------------------")
                        .CoflCommand<PurchaseCommand>($"Your {name}{McColorCodes.WHITE} is about to expire in {minutesLeft} minutes. {McColorCodes.YELLOW}[CLICK to extend]", slug, $"{McColorCodes.WHITE}Starts the purchase to extend your {name}")
                        .Break.Msg($"{McColorCodes.RED}-----------------------------"));
                    else
                        Dialog(db => db.MsgLine($"{McColorCodes.RED}-----------------------------")
                        .CoflCommand<PurchaseCommand>($"Your premium tier is about to expire in {minutesLeft} minutes. {McColorCodes.YELLOW}[CLICK to see options]", "", "show purchase menu")
                        .Break.Msg($"{McColorCodes.RED}-----------------------------"));
                }, "reloading tier");

            }
            if (AccountInfo?.BadActionCount > 0 || AccountInfo?.Region == "us" && Random.Shared.NextDouble() < 0.1)
            {
                using var track = CreateActivity("skipCheck", timer)?.AddTag("actioncount", AccountInfo.BadActionCount);
                if (sessionLifesycle.UserId.Value == default)
                {
                    Log("bad action count but no user id");
                    return;
                }
                var tracker = DiHandler.GetService<CircumventTracker>();
                if (Math.Min(AccountInfo.BadActionCount + 2, 30d) / 100 > Random.Shared.NextDouble())
                    tracker.Callenge(this);
                tracker.Shedule(this);
            }
        }

        public bool HasFlippingDisabled()
        {
            return ModAdapter is not AfVersionAdapter && (!SessionInfo.FlipsEnabled && Settings != null || SessionInfo.IsNotFlipable || (Settings?.DisableFlips ?? false) || (Settings?.ModSettings?.AhDataOnlyMode ?? false));
        }

        public void ScheduleTimer(ModSettings? mod = null, Activity? timerSpan = null)
        {
            if (IsClosed)
                return;
            if (mod == null)
                mod = Settings.ModSettings;

            var timerSeconds = mod.TimerSeconds == 0 ? 10 : mod.TimerSeconds;

            var nextUpdateIn = NextFlipTime - DateTime.UtcNow;
            var countdownSize = TimeSpan.FromSeconds(timerSeconds);
            if (nextUpdateIn < countdownSize)
            {
                sessionLifesycle.StartTimer(nextUpdateIn.TotalSeconds);
                timerSpan?.Log("scheduled timer to " + nextUpdateIn.TotalSeconds + " seconds");
                return;
            }
            var delay = nextUpdateIn - countdownSize - SessionInfo.RelativeSpeed;
            timerSpan?.Log($"delaying timer for {delay.TotalSeconds} seconds");
            TryAsyncTimes(async () =>
            {
                await Task.Delay(delay).ConfigureAwait(false);
                sessionLifesycle.StartTimer(timerSeconds);
            }, "scheduling timer", 1);
        }

        private static string GetEnableMessage(object newSettings, System.Reflection.FieldInfo prop)
        {
            if (prop.GetValue(newSettings)?.Equals(true) ?? false)
                return prop.Name + " got enabled";
            return prop.Name + " was disabled";
        }

        public LowPricedAuction? GetFlip(string uuid)
        {
            var fromSent = LastSent.Where(s => s.Auction.Uuid == uuid).FirstOrDefault();
            if (fromSent != null)
                return fromSent;
            return TopBlocked.Select(b => b.Flip).Where(s => s.Auction.Uuid == uuid).FirstOrDefault();
        }

        public async Task<bool> SendFlip(FlipInstance flip)
        {
            var props = flip.Context;
            if (props == null)
                props = new Dictionary<string, string>();
            if (flip.Sold)
                props["sold"] = "y";
            var result = await SendFlip(new LowPricedAuction()
            {
                Auction = flip.Auction,
                DailyVolume = flip.Volume,
                Finder = flip.Finder,
                TargetPrice = flip.MedianPrice,
                AdditionalProps = props
            }).ConfigureAwait(false);
            if (!result)
            {
                Log("failed");
                Log(ReadyState.ToString());
            }


            return true;
        }

        public async Task<AccountTier> UserAccountTier()
        {
            return await sessionLifesycle.TierManager.GetCurrentCached();
        }

        public async Task SendBatch(IEnumerable<LowPricedAuction> flips)
        {
            await sessionLifesycle.SendFlipBatch(flips);
        }

        public override bool Equals(object? obj)
        {
            return obj is MinecraftSocket socket &&
                   ID == socket.ID &&
                   StartTime == socket.StartTime &&
                   Id == socket.Id;
        }

        public override int GetHashCode()
        {
            HashCode hash = new HashCode();
            hash.Add(ID);
            hash.Add(StartTime);
            return hash.ToHashCode();
        }
    }
#nullable restore
}

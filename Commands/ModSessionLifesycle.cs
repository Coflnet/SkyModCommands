using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Cassandra;
using Coflnet.DiscordBot.Client.Api;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Models;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.ModCommands.Services.RealizedProfit;
using Coflnet.Sky.ModCommands.Tutorials;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using RestSharp;
using WebSocketSharp;

namespace Coflnet.Sky.Commands.MC
{
    /// <summary>
    /// Represents a mod session
    /// </summary>
    public class ModSessionLifesycle : IDisposable, IAuthUpdate
    {
        public MinecraftSocket socket { get; private set; }
        private readonly Guid loginId = Guid.NewGuid();
        public SessionInfo SessionInfo => socket.SessionInfo;
        public readonly string COFLNET = MinecraftSocket.COFLNET;
        public SelfUpdatingValue<FlipSettings> FlipSettings;
        public SelfUpdatingValue<string> UserId;
        public SelfUpdatingValue<AccountInfo> AccountInfo;
        public SelfUpdatingValue<AccountSettings> AccountSettings;
        public SelfUpdatingValue<PrivacySettings> PrivacySettings;
        public SessionFilterState FilterState;
        public IAccountTierManager TierManager;
        public Activity ConSpan => socket.ConSpan;
        public Timer PingTimer;
        public SpamController spamController { get; private set; } = new SpamController();
        public IDelayHandler DelayHandler { get; set; }
        public VerificationHandler VerificationHandler;
        public FlipProcesser FlipProcessor;

        public event EventHandler<string> OnLogin;
        /// <summary>
        /// Raised after <see cref="AccountInfo"/> or <see cref="FlipSettings"/> was replaced (and the old one disposed),
        /// listeners that attached handlers to the old instance have to attach them to the current one
        /// </summary>
        public event Action ValuesReplaced;
        internal void RaiseValuesReplaced() => ValuesReplaced?.Invoke();
        /// <summary>
        /// Raised when the settings store echoes a flip settings write of this connection.
        /// The echo is not applied again (the session already has the change), listeners that mirror the settings still have to send it
        /// </summary>
        public event Action OwnSettingsEchoed;

        private readonly CancellationTokenSource sessionCts = new();
        private const int MaxPendingLoreChanges = 20;
        /// <summary>
        /// Guards the instance settings writes, the description read-modify-write steps and <see cref="pendingLoreChanges"/>
        /// </summary>
        private readonly SemaphoreSlim instanceLock = new(1, 1);
        private readonly List<(string Key, string Value)> pendingLoreChanges = new();
        private volatile bool disposed;
        internal bool IsDisposed => disposed;
        /// <summary>
        /// True once the connection closed or the session was disposed, setup steps that are still running stop then
        /// </summary>
        internal bool IsReleased => disposed || socket.IsClosed;
        private StackExchange.Redis.ChannelMessageQueue commandSub;
        /// <summary>
        /// Cancelled when the session is disposed, use it for every per session loop or delay
        /// </summary>
        public CancellationToken SessionToken => sessionCts.Token;
        /// <summary>
        /// The login prompt is only repeated for this long
        /// </summary>
        internal static readonly TimeSpan LoginPromptMaxDuration = TimeSpan.FromHours(1);
        internal Func<TimeSpan, CancellationToken, Task> LoginPromptDelay { get; set; } = (delay, token) => Task.Delay(delay, token);
        private volatile bool loginPromptsStopped;
        /// <summary>
        /// Has to stay well below the expiry in <see cref="ModLoginOrigin.Record"/> so a failed refresh can be made up for
        /// </summary>
        internal static readonly TimeSpan LoginOriginRefreshInterval = TimeSpan.FromMinutes(10);
        internal Func<TimeSpan, CancellationToken, Task> LoginOriginDelay { get; set; } = (delay, token) => Task.Delay(delay, token);
        private string loginOriginIp;
        private const int MaxLoadAttempts = 10;
        internal Func<TimeSpan, CancellationToken, Task> LoadRetryDelay { get; set; } = (delay, token) => Task.Delay(delay, token);

        public TimeSpan CurrentDelay => DelayHandler?.CurrentDelay ?? MC.DelayHandler.DefaultDelay;
        public TimeSpan MacroDelay => DelayHandler?.MacroDelay ?? default;
        public event Action<TimeSpan> OnDelayChange
        {
            add
            {
                DelayHandler.OnDelayChange += value;
            }
            remove
            {
                DelayHandler.OnDelayChange -= value;
            }
        }

        public static FlipSettings DefaultSettings => new FlipSettings()
        {
            MinProfit = 100000,
            MinProfitPercent = 5,
            MinVolume = 3,
            AllowedFinders = LowPricedAuction.FinderType.FLIPPER_AND_SNIPERS,
            ModSettings = new ModSettings() { ShortNumbers = true },
            BlackList = [],
            WhiteList = [],
            Visibility = new VisibilitySettings() { SellerOpenButton = true, ExtraInfoMax = 3, Lore = true }
        };

        public ModSessionLifesycle(MinecraftSocket socket)
        {
            this.socket = socket;
            FilterState = new(this);
            SetupFlipProcessor();
            VerificationHandler = new VerificationHandler(socket);
        }

        private void SetupFlipProcessor()
        {
            // reads the current account info, SubToSettings replaces and disposes the instance
            DelayHandler = new DelayHandler(Shared.TimeProvider.Instance, socket.GetService<IFlipTrackingService>(), SessionInfo, () => AccountInfo?.Value);

            FlipProcessor = new FlipProcesser(socket, spamController, DelayHandler);
        }

        internal void EnsureSessionContextOnFlipSettings(FlipSettings settings, FlipSettings previousSettings = null)
        {
            if (settings == null)
                return;
            var defaults = DefaultSettings;
            settings.ModSettings ??= defaults.ModSettings;
            settings.Visibility ??= defaults.Visibility;
            if (!ReferenceEquals(settings.PlayerInfo, socket.SessionInfo))
                settings.PlayerInfo = socket.SessionInfo;
            if (previousSettings != null && !ReferenceEquals(settings, previousSettings))
                settings.CopyListMatchers(previousSettings);
        }

        /// <param name="current">the instance this call created, not the field: overlapping setups may have replaced the field already</param>
        internal void InitializeCurrentFlipSettings(SelfUpdatingValue<FlipSettings> current, SelfUpdatingValue<FlipSettings> previousSettings = null)
        {
            if (current?.Value == null)
                throw new Exception("flipSettings.Value is null");

            EnsureSessionContextOnFlipSettings(current.Value, previousSettings?.Value);
            current.OnChange += UpdateSettings;
            current.ShouldPreventUpdate = IsOwnSettingsEcho;
        }

        /// <summary>
        /// Own writes are already applied, their echo is suppressed but announced via <see cref="OwnSettingsEchoed"/>
        /// </summary>
        private bool IsOwnSettingsEcho(FlipSettings settings)
        {
            if (settings?.Changer != SessionInfo.ConnectionId)
                return false;
            OwnSettingsEchoed?.Invoke();
            return true;
        }

        /// <summary>
        /// Swaps in the given settings, they are disposed instead when the session was released meanwhile
        /// </summary>
        public async Task ReplaceFlipSettings(SelfUpdatingValue<FlipSettings> flipSettings)
        {
            if (flipSettings == null)
                throw new Exception("flipSettings is null");
            // initialized before the swap, the list matchers are copied from the previous value before it is disposed
            InitializeCurrentFlipSettings(flipSettings, FlipSettings);
            if (!TryAdopt(ref FlipSettings, flipSettings))
                return;
            RaiseValuesReplaced();
            await ApplyFlipSettings(flipSettings.Value, ConSpan);
            Registerkeybinds(flipSettings.Value, true);
        }

        public async Task SetupConnectionSettings(string stringId)
        {
            /*    socket.Dialog(db => db.Lines("The welcome pig greets you",
    "           __,---.__",
    "        ,-'          `-.__",
    @"      &/           `._\ _\",
    "       /               ' '._",
    @"      |   ,               ("")",
    @"      |__,'`-..--|__|--''"));

    */
            if (disposed)
                return;
            using var loadSpan = socket.CreateActivity("loadSession", ConSpan);
            SessionInfo.SessionId = stringId;

            PingTimer = new Timer((_) =>
            {
                SendPing();
            }, null, TimeSpan.FromSeconds(59), TimeSpan.FromSeconds(59));
            this.TierManager = new AccountTierManager(socket, this);
            ReplaceValue(ref UserId, await LoadValue<string>(stringId, "userId"));
            if (AbortIfDisposed())
                return;
            await RefreshLoginOrigin(stringId);
            _ = KeepLoginOriginRecorded(stringId);
            _ = socket.TryAsyncTimes(() => SendLoginPromptMessage(stringId), "login prompt");
            _ = socket.TryAsyncTimes(() => new WinterSaleReminder(socket, TierManager.GetCurrentCached).Run(SessionToken), "winter sale reminder", 1);
            if (MinecraftSocket.IsDevMode)
            {
                SendMessage(COFLNET + "You are in dev mode, login link would be " + GetAuthLink(stringId));
                await UserId.Update("1");
            }
            if (UserId.Value == default)
            {
                ReplaceValue(ref UserId, await LoadValue<string>(stringId, "userId"));
                if (AbortIfDisposed())
                    return;
                if (UserId.Value != default)
                    Console.WriteLine("UserId was recovered");
            }
            if (UserId.Value == default)
            {
                using var waitLogin = socket.CreateActivity("waitLogin", ConSpan);
                waitLogin.Log(GetAuthLink(stringId));
                UserId.OnChange += (newset) => Task.Run(async () => await SubToSettings(newset));
                // OnChange runs before the value is replaced, a logout would still look logged in
                UserId.AfterChange += _ => Task.Run(() => RefreshLoginOrigin(stringId));
                await SetupSignedOutSettings(stringId);
                await SubscribeToPlayerEvents();
            }
            else
            {
                using var sub2SettingsSpan = socket.CreateActivity("sub2Settings", ConSpan);
                FollowAccountSwitch(UserId);
                await SubToSettings(UserId);
            }
            if (AbortIfDisposed())
                return;

            loadSpan?.Dispose();
            UpdateExtraDelay();
            // subscribes synchronously, the replay may recalculate the tier and must not delay loading
            _ = SubscribeToTierChanges();
            if (AbortIfDisposed())
                return;
            await SubscribetoCommands();
            if (disposed)
                return;
            if (!(socket.sessionLifesycle.AccountSettings?.Value?.BlockLowballs ?? false) && socket.ModAdapter is not AfVersionAdapter)
                socket.GetService<LowballSerivce>().Enable(socket);
            await socket.TryAsyncTimes(SendLastChangeInfo, "latest change message");
        }

        private async Task SendLastChangeInfo()
        {
            if (!TierManager.IsNewConnection())
                return;
            var messageService = socket.GetService<IMessageApi>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            List<Coflnet.DiscordBot.Client.Model.DiscordMessage> devlog;
            try
            {
                devlog = await messageService.GetMessagesAsync("devlog", DateTime.UtcNow.RoundDown(TimeSpan.FromHours(1)), cancellationToken: timeout.Token);
            }
            catch (Exception) when (timeout.IsCancellationRequested)
            {
                return;
            }
            var mostRecent = devlog.Where(d => d.CreatedAt > DateTime.UtcNow.AddDays(-1) && d.Content.Contains("➡️")).OrderByDescending(m => m.CreatedAt).FirstOrDefault();
            if (mostRecent == null)
                return;
            var content = GetDisplayableContent(mostRecent);
            var match = Regex.Match(content, @"https://[^\s\)\]]+", RegexOptions.IgnoreCase);
            var commandLink = Regex.Match(content, @"`(\/[^´]+?)`", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var url = match.Value;
                content = Regex.Replace(content, @"\[([^\]]*)\]\(([^\)]+)\)", m => $"{McColorCodes.AQUA}{m.Groups[2].Value}{McColorCodes.WHITE}");
                SendMessage(COFLNET + "Latest change:\n" + content, url, url);
            }
            else if (commandLink.Success)
            {
                var command = commandLink.Groups[1].Value;
                content = content.Replace('`' + command + '`', McColorCodes.AQUA + command + McColorCodes.WHITE);
                socket.Dialog(db => db.MsgLine($"Latest change:\n" + content, command, $"Click to execute {command}"));
            }
            else
            {
                SendMessage(COFLNET + "Latest change:\n" + content, "https://discord.com/channels/267680588666896385/888932870318612490", "Open Discord for full update log");
            }

            try
            {
                if (!socket.Version.Contains("af") && (!Version.TryParse(socket.Version, out var clientVer) || clientVer < new Version(1, 7, 5)) && !socket.Version.Contains("2.0.0-pre"))
                {
                    socket.Dialog(db => db.MsgLine($"Your mod version is outdated, please update to the latest version to get bug fixes.\n" +
                        $"Click here to open the github release page.", "https://github.com/Coflnet/SkyblockMod/tags", "Open github page")
                        .Button("Open modrinth", "https://modrinth.com/mod/skycofl/versions", "Open modrinth page"));
                }
            }
            catch
            {
                // ignore parse errors
            }

            static string GetDisplayableContent(DiscordBot.Client.Model.DiscordMessage mostRecent)
            {
                return (mostRecent?.Content ?? "").Replace("➡️", "➡"); // minecraft can't display the box
            }
        }

        private async Task SubscribetoCommands()
        {
            var commands = await socket.GetService<CommandSyncService>().Subscribe(socket.SessionInfo, h =>
            {
                if (socket.IsClosed)
                    return false;
                socket.ExecuteCommand(h);
                return true;
            });
            commandSub = commands;
            // when the session was disposed while subscribing nobody would unsubscribe later
            AbortIfDisposed();
        }

        /// <summary>
        /// Releases everything created so far when the session was disposed while still being set up.
        /// Returns true if the caller should stop setting up.
        /// </summary>
        private bool AbortIfDisposed()
        {
            if (!disposed)
                return false;
            ReleaseResources();
            return true;
        }

        /// <summary>
        /// Loads a value the session can't work without. Retries for a few minutes, because nothing repeats the setup
        /// and a short outage of the settings store would leave the connection broken until the user reconnects
        /// </summary>
        internal virtual async Task<SelfUpdatingValue<T>> LoadValue<T>(string id, string key, Func<T> defaultGetter = null)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await SelfUpdatingValue<T>.Create(id, key, defaultGetter);
                }
                catch (Exception e) when (attempt < MaxLoadAttempts && !IsReleased)
                {
                    ConSpan.Log($"loading {key} failed, attempt {attempt}: {e.Message}");
                }
                await LoadRetryDelay(TimeSpan.FromSeconds(10), sessionCts.Token);
            }
        }

        /// <summary>
        /// Stores the new value and disposes the previous one, so a repeated setup leaves only the latest value subscribed
        /// </summary>
        internal static void ReplaceValue<T>(ref SelfUpdatingValue<T> field, SelfUpdatingValue<T> created)
        {
            Interlocked.Exchange(ref field, created)?.Dispose();
        }

        /// <summary>
        /// Swaps a freshly created value into <paramref name="field"/> and disposes the previous one.
        /// Returns false and disposes <paramref name="created"/> when the session was released before the swap (field unchanged)
        /// or disposed during it (ReleaseResources may have run before the swap and missed the new value)
        /// </summary>
        internal bool TryAdopt<T>(ref SelfUpdatingValue<T> field, SelfUpdatingValue<T> created)
        {
            if (IsReleased)
            {
                created?.Dispose();
                return false;
            }
            ReplaceValue(ref field, created);
            // only disposal counts here: a closing socket still disposes the session, which releases the field itself
            if (!disposed)
                return true;
            created?.Dispose();
            return false;
        }

        private static void DisposeWhenDone<T>(Task<SelfUpdatingValue<T>> pending)
        {
            pending.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                    t.Result?.Dispose();
            }, TaskScheduler.Default);
        }

        private volatile bool tierChangeHandled;

        /// <summary>
        /// Subscribes to tier changes and replays the already calculated tier if the event fired
        /// before the subscription (login completes while settings are still loading).
        /// </summary>
        protected async Task SubscribeToTierChanges()
        {
            tierChangeHandled = false;
            TierManager.OnTierChange += TierChangedHandler;
            await socket.TryAsyncTimes(ReplayMissedTierChange, "replay missed tier change");
        }

        private async Task ReplayMissedTierChange()
        {
            var tier = await TierManager.GetCurrentCached();
            if (tierChangeHandled || disposed)
                return;
            TierChangedHandler(this, tier);
        }

        private void TierChangedHandler(object sender, AccountTier Newtier)
        {
            tierChangeHandled = true;
            if (Newtier != AccountTier.NONE)
                Console.WriteLine("tier changed to " + Newtier);
            if (Newtier < AccountTier.PREMIUM_PLUS && socket.SessionInfo.SessionTier >= AccountTier.PREMIUM_PLUS
                && socket.SessionInfo.Guide?.Refresher is { } refresher)
                socket.TryAsyncTimes(() => refresher.Restrict(new GuideAccess(null, false, new Dictionary<string, string>()),
                    downgrade: true), "update advisor access", 1);
            socket.SessionInfo.SessionTier = Newtier;
            UpdateConnectionTier(Newtier);
            // the tier may only resolve after the welcome flow already ran with an unknown tier,
            // re-evaluate region routing so a now-known Premium+ user still gets redirected to their region
            if (Newtier >= AccountTier.PREMIUM_PLUS)
            {
                var retryCommand = socket.TakePremiumPlusRetryCommand();
                if (retryCommand != null)
                    socket.Dialog(db => db.MsgLine(
                        $"{McColorCodes.GREEN}Premium+ is active. {McColorCodes.YELLOW}[Click to retry your last command]",
                        retryCommand,
                        $"Run {retryCommand}"));
                socket.TryAsyncTimes(() => ApplyStoredRegionRouting(AccountInfo?.Value, knownTier: Newtier), "region routing on tier change", 1);
            }
        }

        private async Task SendLoginPromptMessage(string stringId)
        {
            var ignore = await socket.GetService<StayLoggedOutService>().WantsToBeLoggedout(stringId);
            if (ignore)
                return;
            await RunLoginPromptLoop(stringId);
        }

        internal async Task RunLoginPromptLoop(string stringId)
        {
            var index = 1;
            var waited = TimeSpan.Zero;
            while (ShouldKeepPrompting() && waited < LoginPromptMaxDuration)
            {
                socket.ModAdapter.SendLoginPrompt(GetAuthLink(stringId));
                var delay = TimeSpan.FromSeconds(300 * index++);
                var remaining = LoginPromptMaxDuration - waited;
                if (delay > remaining)
                    delay = remaining;
                if (!await WaitForNextLoginPrompt(delay))
                    return;
                waited += delay;
                if (!ShouldKeepPrompting())
                    return;
                socket.Dialog(d => d.MsgLine($"do {McColorCodes.AQUA}/cofl nologin{McColorCodes.RESET} to stop receiving this (or click this message)", "/cofl nologin"));
            }
        }

        /// <summary>
        /// Login links stay valid for the whole connection, so the origin they are matched against must not expire before.
        /// Keeps running while logged in because the user can log out without reconnecting.
        /// </summary>
        private async Task KeepLoginOriginRecorded(string stringId)
        {
            try
            {
                while (!IsReleased)
                {
                    await LoginOriginDelay(LoginOriginRefreshInterval, sessionCts.Token).ConfigureAwait(false);
                    await RefreshLoginOrigin(stringId);
                }
            }
            catch (OperationCanceledException)
            {
                // session ended
            }
        }

        private async Task RefreshLoginOrigin(string stringId)
        {
            if (IsLoggedIn() || IsReleased)
                return;
            await socket.TryAsyncTimes(() => RecordLoginOrigin(stringId), "recording mod login origin", 1);
        }

        internal virtual async Task RecordLoginOrigin(string stringId)
        {
            // the address of a connection can't change, its proxy may no longer be resolvable later on
            loginOriginIp ??= await socket.GetLoginOriginIp();
            await ModLoginOrigin.Record(socket.GetService<SettingsService>().Con?.GetDatabase(), stringId, loginId, loginOriginIp);
        }

        private bool IsLoggedIn() => UserId?.Value != null;

        private bool ShouldKeepPrompting() => !IsLoggedIn() && !disposed && !loginPromptsStopped;

        /// <summary>
        /// Stops the running login prompt loop, used when the user opts out with /cofl nologin
        /// </summary>
        public void StopLoginPrompts() => loginPromptsStopped = true;

        /// <returns>false if the session ended while waiting</returns>
        private async Task<bool> WaitForNextLoginPrompt(TimeSpan delay)
        {
            try
            {
                await LoginPromptDelay(delay, sessionCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            return !disposed;
        }

        public async Task LoggedIn(string userId)
        {
            await SubToSettings(userId);
        }

        /// <summary>
        /// True when the user opted into keeping settings for this mod instance without an account
        /// </summary>
        public bool SavesSettingsForInstance { get; private set; }

        private string AccountUserId => UserId?.Value ?? AccountInfo?.Value?.UserId;

        /// <summary>
        /// True when no account is attached to this session, the same condition under which <see cref="MinecraftSocket.UserId"/> throws
        /// </summary>
        public bool IsSignedOut => AccountUserId == null;

        /// <summary>
        /// Loads the other account when one is authorized for a connection that is already signed in
        /// </summary>
        internal void FollowAccountSwitch(SelfUpdatingValue<string> userId)
        {
            userId.OnChange += newUser =>
            {
                if (newUser != null && newUser != AccountUserId)
                    Task.Run(() => SubToSettings(newUser));
            };
        }

        /// <summary>
        /// Verification, tier, welcome and autotip belong to the previous account
        /// </summary>
        private void LeaveAccount(string userId)
        {
            VerificationHandler = new VerificationHandler(socket);
            SessionInfo.VerifiedMc = false;
            SessionInfo.MinecraftUuids = new();
            SessionInfo.SentWelcome = false;
            TierManager?.InvalidateCache();
            UnregisterAutotip(userId);
        }

        /// <summary>
        /// Uses the settings the mod instance opted to keep for a signed-out session, or the defaults
        /// </summary>
        internal async Task SetupSignedOutSettings(string sessionId)
        {
            var before = FlipSettings;
            var stored = await LoadInstanceSettings(sessionId);
            SavesSettingsForInstance = stored != null;
            var settings = SelfUpdatingValue<FlipSettings>.CreateNoUpdate(stored ?? DefaultSettings);
            if (!TryInstallSignedOutSettings(before, settings))
                return;
            if (stored == null)
                return;
            ConSpan.Log("loaded instance settings");
            await ApplyFlipSettings(settings.Value, ConSpan);
            Registerkeybinds(settings.Value, true);
            RefreshInstanceTtl(sessionId);
        }

        /// <summary>
        /// Settings are deleted after a period of not being used, so a connect counts as use.
        /// Fire and forget, a failed refresh must not hurt the session
        /// </summary>
        private void RefreshInstanceTtl(string sessionId)
        {
            var service = socket.GetService<IInstanceSettingsService>();
            _ = Task.Run(async () =>
            {
                try
                {
                    await service.RefreshTtl(sessionId);
                }
                catch (Exception e)
                {
                    dev.Logger.Instance.Error(e, "refreshing instance settings ttl");
                }
            });
        }

        /// <summary>
        /// Makes the settings the instance already stored the ones of this session
        /// </summary>
        private async Task AdoptStoredInstanceSettings(FlipSettings stored)
        {
            var settings = SelfUpdatingValue<FlipSettings>.CreateNoUpdate(stored);
            if (!TryInstallSignedOutSettings(FlipSettings, settings))
                return;
            ConSpan.Log("adopted stored instance settings");
            await ApplyFlipSettings(settings.Value, ConSpan);
            Registerkeybinds(settings.Value, true);
        }

        /// <summary>
        /// Installs the signed-out settings only when the field is still <paramref name="expected"/>:
        /// a login landing while they loaded already installed the account settings, which must stay
        /// </summary>
        private bool TryInstallSignedOutSettings(SelfUpdatingValue<FlipSettings> expected, SelfUpdatingValue<FlipSettings> settings)
        {
            InitializeCurrentFlipSettings(settings);
            if (IsReleased || Interlocked.CompareExchange(ref FlipSettings, settings, expected) != expected)
            {
                settings.Dispose();
                return false;
            }
            expected?.Dispose();
            if (disposed)
            {
                // ReleaseResources may have run before the swap and missed the installed value
                settings.Dispose();
                return false;
            }
            RaiseValuesReplaced();
            return true;
        }

        /// <summary>
        /// Settings stored for the mod instance, null when there are none
        /// </summary>
        private async Task<FlipSettings> LoadInstanceSettings(string sessionId)
        {
            try
            {
                return await socket.GetService<IInstanceSettingsService>().Get(sessionId);
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "loading instance settings");
                return null;
            }
        }

        /// <summary>
        /// Saves the changed flip settings to exactly one place:
        /// the account when signed in, otherwise this mod instance
        /// </summary>
        /// <param name="newValue">replaces the current settings, null saves the changed current ones</param>
        public async Task SaveFlipSettings(FlipSettings newValue = null)
        {
            // signed-out settings are not bound to an account, there this only applies the change to the session
            await FlipSettings.Update(newValue ?? FlipSettings.Value);
            if (IsSignedOut)
                await SaveSettingsForInstance();
        }

        /// <summary>
        /// Keeps a settings change of a signed-out session for this mod instance,
        /// or asks the user to opt into that when they have not yet.
        /// Never called for signed-in sessions, their settings are saved with the account
        /// </summary>
        public async Task SaveSettingsForInstance()
        {
            if (!SavesSettingsForInstance)
            {
                SendInstanceOptInDialog();
                return;
            }
            await instanceLock.WaitAsync();
            try
            {
                await socket.GetService<IInstanceSettingsService>().Save(SessionInfo.SessionId, FlipSettings.Value);
            }
            finally
            {
                instanceLock.Release();
            }
        }

        private void SendInstanceOptInDialog()
        {
            socket.Dialog(db => db.CoflCommand<InstanceSettingsCommand>(
                $"You are not logged in, setting will reset when you stop the connection. {McColorCodes.AQUA}[Click to keep settings for this mod instance]",
                "enable",
                $"Keeps your settings for this mod install for 30 days after your last use, without an account\nSame as {McColorCodes.AQUA}/cofl instancesettings enable"));
        }

        private void SendLoreOptInDialog(bool applyAfterwards)
        {
            var followUp = applyAfterwards
                ? "Your change is applied after you click this, nothing is active yet."
                : "Nothing was changed yet, run the command again after clicking this.";
            socket.Dialog(db => db.CoflCommand<InstanceSettingsCommand>(
                $"You are not logged in, item description settings are only kept for this mod instance after you opt in. {followUp} {McColorCodes.AQUA}[Click to keep settings for this mod instance]",
                "enable",
                $"Keeps your settings for this mod install for 30 days after your last use, without an account\nSame as {McColorCodes.AQUA}/cofl instancesettings enable"));
        }

        /// <summary>
        /// The item description (lore) settings: of the account when signed in, otherwise the ones kept for this mod instance
        /// </summary>
        /// <exception cref="CoflnetException">when the stored settings could not be loaded</exception>
        public async Task<DescriptionSetting> GetDescriptionSetting()
        {
            if (!IsSignedOut)
                return await GetAccountDescription(AccountUserId);
            return await LoadInstanceDescription();
        }

        private Task<DescriptionSetting> GetAccountDescription(string userId)
        {
            return socket.GetService<SettingsService>().GetCurrentValue<DescriptionSetting>(userId, "description", () => DescriptionSetting.Default);
        }

        /// <summary>
        /// Reads the settings with a read that throws, so a failed read never turns into saving defaults over them
        /// </summary>
        private async Task<DescriptionSetting> LoadInstanceDescription()
        {
            if (!SavesSettingsForInstance)
                return DescriptionSetting.Default;
            try
            {
                return await socket.GetService<IInstanceSettingsService>().GetDescriptionStrict(SessionInfo.SessionId) ?? DescriptionSetting.Default;
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "loading instance description");
                throw new CoflnetException("settings_unavailable", "We could not load your settings, please try again");
            }
        }

        /// <summary>
        /// Changes the item description settings in one locked read-modify-write step.
        /// Signed-out sessions that did not opt in get the opt-in dialog (when <paramref name="promptOptIn"/>) and nothing is saved.
        /// </summary>
        /// <param name="change">receives the current settings, returns what to save or null to save nothing</param>
        /// <returns>The saved settings or null when nothing was saved</returns>
        public async Task<DescriptionSetting> UpdateDescriptionSetting(Func<DescriptionSetting, DescriptionSetting> change, bool promptOptIn = true)
        {
            await instanceLock.WaitAsync();
            try
            {
                if (!IsSignedOut)
                    return await UpdateAccountDescription(change);
                return await UpdateInstanceDescriptionLocked(change, promptOptIn);
            }
            finally
            {
                instanceLock.Release();
            }
        }

        private async Task<DescriptionSetting> UpdateAccountDescription(Func<DescriptionSetting, DescriptionSetting> change)
        {
            var userId = AccountUserId;
            var updated = change(await GetAccountDescription(userId));
            if (updated == null)
                return null;
            await socket.GetService<SettingsService>().UpdateSetting(userId, "description", updated);
            return updated;
        }

        private async Task<DescriptionSetting> UpdateInstanceDescriptionLocked(Func<DescriptionSetting, DescriptionSetting> change, bool promptOptIn)
        {
            if (!SavesSettingsForInstance)
            {
                if (promptOptIn)
                    SendLoreOptInDialog(false);
                return null;
            }
            var updated = change(await LoadInstanceDescription());
            if (updated == null)
                return null;
            if (await socket.GetService<IInstanceSettingsService>().SaveDescription(SessionInfo.SessionId, updated))
                return updated;
            // the row is gone (expired or deleted elsewhere), nothing was stored so the opt-in is void
            SavesSettingsForInstance = false;
            if (promptOptIn)
                SendLoreOptInDialog(false);
            return null;
        }

        /// <summary>
        /// Changes an item lore setting. Signed-in sessions save it to the account. Signed-out ones keep it for the mod instance
        /// when the user opted in, otherwise the opt-in dialog is shown and the change is applied once the user accepts it.
        /// </summary>
        /// <returns>Whether the change was saved and the new value of the setting</returns>
        public async Task<(bool Saved, object Value)> UpdateLoreSetting(string key, string value)
        {
            await instanceLock.WaitAsync();
            try
            {
                if (!IsSignedOut)
                    return await UpdateAccountLore(key, value);
                return await UpdateInstanceLoreLocked(key, value);
            }
            finally
            {
                instanceLock.Release();
            }
        }

        private async Task<(bool Saved, object Value)> UpdateAccountLore(string key, string value)
        {
            object result = null;
            var saved = await UpdateAccountDescription(d =>
            {
                result = SetCommand.updater.ApplyLoreUpdate(d, key, value);
                return d;
            });
            return (saved != null, result);
        }

        private async Task<(bool Saved, object Value)> UpdateInstanceLoreLocked(string key, string value)
        {
            object result = null;
            var saved = SavesSettingsForInstance
                ? await UpdateInstanceDescriptionLocked(d =>
                {
                    result = SetCommand.updater.ApplyLoreUpdate(d, key, value);
                    return d;
                }, false)
                : null;
            if (saved != null)
                return (true, result);
            // not opted in, or the row vanished: keep the change for when the user opts in
            RememberPendingLoreChange(key, value);
            SendLoreOptInDialog(true);
            return (false, null);
        }

        private void RememberPendingLoreChange(string key, string value)
        {
            // fails now with the parse error instead of after the user opted in
            SetCommand.updater.ApplyLoreUpdate(DescriptionSetting.Default, key, value);
            if (pendingLoreChanges.Count >= MaxPendingLoreChanges)
                pendingLoreChanges.RemoveAt(0);
            pendingLoreChanges.Add((key, value));
        }

        /// <summary>
        /// Applies the lore changes the user made before opting in, expects <see cref="instanceLock"/> to be held
        /// </summary>
        private async Task ApplyPendingLoreChanges()
        {
            var pending = pendingLoreChanges.ToList();
            pendingLoreChanges.Clear();
            var applied = 0;
            foreach (var (key, value) in pending)
            {
                if (await TryApplyPendingLoreChange(key, value))
                    applied++;
            }
            if (applied > 0)
                socket.Dialog(db => db.MsgLine($"Applied {applied} item description change(s) you made before"));
        }

        private async Task<bool> TryApplyPendingLoreChange(string key, string value)
        {
            try
            {
                var saved = await UpdateInstanceDescriptionLocked(d =>
                {
                    SetCommand.updater.ApplyLoreUpdate(d, key, value);
                    return d;
                }, false);
                return saved != null;
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "applying pending lore change");
                return false;
            }
        }

        public async Task EnableInstanceSettings()
        {
            await instanceLock.WaitAsync();
            try
            {
                await StartKeepingInstanceSettings();
                await ApplyPendingLoreChanges();
            }
            finally
            {
                instanceLock.Release();
            }
        }

        /// <summary>
        /// Opts in. The flag is only set once the settings are stored, so a failed write leaves no phantom opt-in.
        /// Settings the instance already stored win over the session ones, a failed connect read must not overwrite them.
        /// Expects <see cref="instanceLock"/> to be held
        /// </summary>
        private async Task StartKeepingInstanceSettings()
        {
            var service = socket.GetService<IInstanceSettingsService>();
            var stored = await service.GetStrict(SessionInfo.SessionId);
            if (stored != null)
            {
                SavesSettingsForInstance = true;
                await AdoptStoredInstanceSettings(stored);
                RefreshInstanceTtl(SessionInfo.SessionId);
                return;
            }
            await service.Save(SessionInfo.SessionId, FlipSettings.Value);
            SavesSettingsForInstance = true;
        }

        public async Task DisableInstanceSettings()
        {
            await instanceLock.WaitAsync();
            try
            {
                SavesSettingsForInstance = false;
                pendingLoreChanges.Clear();
                await socket.GetService<IInstanceSettingsService>().Delete(SessionInfo.SessionId);
            }
            finally
            {
                instanceLock.Release();
            }
        }

        /// <summary>
        /// After sign-in: offers to copy settings kept for this mod instance to the account.
        /// A session signed in at connect never loaded them, so look them up then.
        /// </summary>
        internal async Task OfferInstanceSettingsCopy()
        {
            if (!SavesSettingsForInstance)
                SavesSettingsForInstance = await LoadInstanceSettings(SessionInfo.SessionId) != null;
            if (!SavesSettingsForInstance)
                return;
            socket.Dialog(db => db.CoflCommand<InstanceSettingsCommand>(
                $"You kept settings for this mod instance before signing in. {McColorCodes.AQUA}[Click to copy them to your account]",
                "copy",
                $"Replaces the settings of your account with the ones of this mod instance\nSame as {McColorCodes.AQUA}/cofl instancesettings copy")
                .CoflCommand<InstanceSettingsCommand>($" {McColorCodes.GRAY}[Delete them]",
                "delete",
                $"Deletes the settings of this mod instance, you won't be asked about them again\nSame as {McColorCodes.AQUA}/cofl instancesettings delete"));
        }

        private async Task SubToUserCommands(string userId)
        {
            if (string.IsNullOrEmpty(userId))
                return;
            try
            {
                SessionInfo.UserCommandSub?.Unsubscribe();
                SessionInfo.UserCommandSub = null;
                var redis = DiHandler.ServiceProvider.GetRequiredKeyedService<StackExchange.Redis.IConnectionMultiplexer>("bazaar");
                SessionInfo.UserCommandSub = await ModUserChannel.SubscribeAsync(redis, userId,
                    msg => ModUserMessageHandler.HandleUserMessage(socket, msg));
                if (disposed)
                {
                    SessionInfo.UserCommandSub?.Unsubscribe();
                    SessionInfo.UserCommandSub = null;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"failed to subscribe to user command channel of {userId}: {e.Message}");
            }
        }

        protected virtual async Task SubToSettings(string userId)
        {
            using var span = socket.CreateActivity("subToSettings", ConSpan);
            ConSpan.Log("subbing to settings of " + userId);
            var flipSettingsTask = LoadValue<FlipSettings>(userId, "flipSettings", () => DefaultSettings);
            var accountSettingsTask = LoadValue<AccountSettings>(userId, "accountSettings", () => new());
            // also covers values that arrive after the session ended or were never adopted because another load failed
            sessionCts.Token.Register(() =>
            {
                DisposeWhenDone(flipSettingsTask);
                DisposeWhenDone(accountSettingsTask);
            });
            Activity.Current.Log("got settings");
            var createdAccountInfo = await LoadValue<AccountInfo>(userId, "accountInfo", () => new AccountInfo() { UserId = userId });
            if (AccountInfo?.Value?.UserId is { } previous && previous != userId)
                LeaveAccount(previous);
            ReplaceValue(ref AccountInfo, createdAccountInfo);
            if (AbortIfDisposed())
                return;
            OnLogin?.Invoke(this, userId);
            RaiseValuesReplaced();
            Activity.Current.Log("got accountInfo");
            var createdSettings = await flipSettingsTask ??
                throw new Exception("flipSettings is null");
            var oldSettings = Interlocked.Exchange(ref FlipSettings, createdSettings);
            if (AbortIfDisposed())
            {
                oldSettings?.Dispose();
                return;
            }
            Activity.Current.Log("got flipSettings");
            InitializeCurrentFlipSettings(createdSettings, oldSettings);
            oldSettings?.Dispose();
            RaiseValuesReplaced();

            SetActiveConIdToCurrent();
            Activity.Current.Log("single connection check");
            createdAccountInfo.OnChange += (ai) =>
            {
                TierManager.InvalidateCache();
                Task.Run(async () => await UpdateAccountInfo(ai), new CancellationTokenSource(TimeSpan.FromMinutes(1)).Token);
            };
            if (AccountInfo.Value != default)
                await UpdateAccountInfo(AccountInfo);
            else
                Console.WriteLine("accountinfo is default");
            _ = socket.TryAsyncTimes(
                () => CurrentAgreement.RequestOnLogin(socket),
                "agreement acceptance prompt",
                1);
            Activity.Current.Log("updated accountInfo");
            if (AccountInfo != createdAccountInfo)
                return; // another account was authorized meanwhile
            ReplaceValue(ref AccountSettings, await accountSettingsTask);
            if (AbortIfDisposed())
                return;
            if (userId != null)
                SubSessionToEventsFor(userId);
            await SubToUserCommands(userId);
            if (AbortIfDisposed())
                return;
            _ = GuideSession.WarmOnConnect(socket);
            Activity.Current.Log("subbed to events");
            await ApplyFlipSettings(FlipSettings.Value, ConSpan);
            Registerkeybinds(FlipSettings.Value, true);
            Activity.Current.Log("applied flip settings");
            if (disposed)
                return;
            await OfferInstanceSettingsCopy();
            await socket.TryAsyncTimes(FilterState.SubToConfigChanges, "config subscribe");
            if (AbortIfDisposed())
                return;

            // Register with autotip service
            try
            {
                var autotipService = socket.GetService<AutotipService>();
                autotipService?.RegisterConnection(socket);
                if (disposed)
                    autotipService?.UnregisterConnection(userId);
                Activity.Current.Log("registered with autotip service");
            }
            catch (Exception e)
            {
                Activity.Current.Log("failed to register with autotip service: " + e.Message);
            }
        }


        /// <summary>
        ///  make sure there is only one connection
        /// </summary>
        private void SetActiveConIdToCurrent()
        {
            _ = socket.TryAsyncTimes(async () =>
            {
                using var span = socket.CreateActivity("updateAccountInfo", ConSpan);
                AccountInfo.Value.ActiveConnectionId = SessionInfo.ConnectionId;
                await AccountInfo.Update(AccountInfo.Value);
                span.AddTag("activeConId", SessionInfo.ConnectionId);
            }, "accountInfo update");
        }

        private async Task SubscribeToPlayerEvents()
        {
            if (disposed || SessionInfo.EventBrokerSub != null || !PlayerDataAccess.TryNormalize(SessionInfo.McUuid, out var uuid))
                return;
            var access = socket.GetService<PlayerDataAccess>();
            async Task<bool> MayReceive() => !disposed && await access.CanReadOwn(socket) && !disposed;
            if (await MayReceive())
                SubSessionToEventsFor(uuid, MayReceive);
        }

        internal static string EventHover(object data, string link)
        {
            if (data is JObject obj && obj["hover"] is JValue { Type: JTokenType.String, Value: string hover }
                && !string.IsNullOrWhiteSpace(hover))
                return hover;
            return string.IsNullOrEmpty(link) ? "Has no clickable link" : $"Will click on\n{link}";
        }

        private void SubSessionToEventsFor(string val, Func<Task<bool>> mayReceive = null)
        {
            Console.WriteLine("subbing to events for" + val + " from " + SessionInfo.McName);
            var targetSub = socket.GetService<EventBrokerClient>().SubEvents(val, onchange =>
            {
                if (onchange.SourceType == "bazaar" && onchange.SourceSubId == "outbid")
                {
                    if (socket.Settings.ModSettings.BlockOutbidMessages)
                        return; // do not show outbid messages
                    if (onchange.Timestamp < DateTime.UtcNow.AddSeconds(-30))
                        return; // ignore old outbid messages
                    // Suppress outbid notifications for recently filled orders
                    var recentFills = SessionInfo.RecentlyFilledOrders;
                    recentFills.RemoveAll(f => f.FilledAt < DateTime.UtcNow.AddSeconds(-30));
                    if (recentFills.Count > 0 && onchange.Message != null)
                    {
                        // Extract "Nx ItemName" from the notification message (strips color codes)
                        var stripped = Regex.Replace(onchange.Message, "§.", "");
                        var m = Regex.Match(stripped, @"order for ([\d,]+)x (.+?) has been");
                        if (m.Success)
                        {
                            var notifKey = m.Groups[1].Value.Replace(",", "") + "x" + m.Groups[2].Value;
                            if (recentFills.Any(f => f.Message == notifKey))
                                return; // order was recently filled, suppress outbid notification
                        }
                    }
                    onchange.Link = "/managebazaarorders";
                    if (socket.Settings.ModSettings.PlaySoundOnOutbid)
                        socket.ModAdapter.SendSound("entity.experience_orb.pickup", 1);
                }
                SendMessage(COFLNET + onchange.Message, onchange.Link, EventHover(onchange.Data, onchange.Link));
            }, mayReceive);
            if (mayReceive == null)
                Interlocked.Exchange(ref SessionInfo.EventBrokerUserSub, targetSub)?.Unsubscribe();
            else if (Interlocked.CompareExchange(ref SessionInfo.EventBrokerSub, targetSub, null) != null)
                targetSub.Unsubscribe();
            AbortIfDisposed();
        }

        /// <summary>
        /// Makes sure given settings are applied
        /// </summary>
        /// <param name="settings"></param>
        /// <param name="span"></param>
        public async Task ApplyFlipSettings(FlipSettings settings, Activity span)
        {
            if (settings == null)
            {
                span.Log("settings are null, not applying");
                return;
            }
            EnsureSessionContextOnFlipSettings(settings, FlipSettings);
            var testFlip = BlacklistCommand.GetTestFlip("test");
            if (settings.AllowedFinders.HasFlag(LowPricedAuction.FinderType.CraftCost))
                testFlip.Finder = LowPricedAuction.FinderType.CraftCost;
            if (settings.AllowedFinders.HasFlag(LowPricedAuction.FinderType.SNIPER_MEDIAN))
                testFlip.Finder = LowPricedAuction.FinderType.SNIPER_MEDIAN;
            try
            {
                if (settings.BasedOnLBin && settings.AllowedFinders != LowPricedAuction.FinderType.SNIPER)
                {
                    socket.Dialog(db => db.CoflCommand<SetCommand>(McColorCodes.RED + "Your profit is based on lbin, therefore you should only use the `sniper` flip finder to maximise speed", "finders sniper", "Click to only use the sniper"));
                    _ = socket.TryAsyncTimes(async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5));
                        socket.Dialog(db => db.LineBreak().MsgLine(McColorCodes.RED + "Having profit set to lbin with other finders may lead to negative price estimations being displayed if you whitelisted an item"));
                    }, "sniper warning");
                }
                if (settings.Visibility.LowestBin && settings.AllowedFinders != LowPricedAuction.FinderType.SNIPER && !SessionInfo.LbinWarningSent)
                {
                    SessionInfo.LbinWarningSent = true;
                    socket.SendMessage(new DialogBuilder().CoflCommand<SetCommand>(McColorCodes.RED + "You enabled display of lbin on a flip finder that is not based on lbin (but median). " +
                        "That slows down flips because the lbin has to be searched for before the flip is sent to you." +
                        "If you are okay with that, ignore this warning. If you want flips faster click this to disable displaying the lbin",
                        "showlbin false",
                        $"You can also enable only lbin based flips \nby executing {McColorCodes.AQUA}/cofl set finders sniper.\nClicking this will hide lbin in flip messages. \nYou can still see lbin in item descriptions."));
                }
                // preload flip settings
                settings.MatchesSettings(testFlip);
                span.Log(JSON.Stringify(settings));
                socket.GetService<FlipperService>().UpdateFilterSumaries();
                if (settings?.ModSettings?.Chat ?? false)
                    await ChatCommand.MakeSureChatIsConnected(socket);
            }
            catch (Exception e)
            {
                socket.Error(e, "applying flip settings");
                CheckListValidity(testFlip, settings.BlackList);
                CheckListValidity(testFlip, settings.WhiteList, true);
            }
        }

        public void CheckListValidity(FlipInstance testFlip, List<ListEntry> blacklist, bool whiteList = false)
        {
            foreach (var item in blacklist.ToList())
            {
                try
                {
                    var expression = item.GetExpression(socket.SessionInfo);
                    expression.Compile()(testFlip);
                }
                catch (CoflnetException e)
                {
                    WhichBLEntryCommand.SendRemoveMessage(socket, item, e.Message, whiteList);
                }
                catch (Exception e)
                {
                    if (item.filter.Any(f => f.Key.ToLower() == "seller"))
                    {
                        blacklist.Remove(item);
                        socket.Dialog(db => db.Lines($"{McColorCodes.RED}You had a seller filter in your {(whiteList ? "whitelist" : "blacklist")} for a playername that does no longer exist.",
                            $"The following element was automatically removed: {BlacklistCommand.FormatEntry(item)}"));
                        continue;
                    }
                    var formatted = BlacklistCommand.FormatEntry(item);
                    socket.Error(e, "compiling expression " + formatted);
                    WhichBLEntryCommand.SendRemoveMessage(socket, item, McColorCodes.RED + "Please fix or remove this element on your blacklist, it is invalid: " + formatted, whiteList);
                }
            }
        }

        /// <summary>
        /// Called when setting were updated to apply them
        /// </summary>
        /// <param name="settings"></param>
        protected virtual void UpdateSettings(FlipSettings settings)
        {
            using var span = socket.CreateActivity("SettingsUpdate", ConSpan);
            var changed = settings.LastChanged;
            if (changed == null)
            {
                changed = "Settings changed";
            }
            if (changed != "preventUpdateMsg" && settings.Changer != SessionInfo.ConnectionId)
                SendMessage($"{COFLNET}{changed} updated");
            CreateBackupIfVeryDifferent(settings);
            Registerkeybinds(settings);
            span?.AddTag("changed", changed);
            ApplyFlipSettings(settings, span).Wait();
        }

        private void Registerkeybinds(FlipSettings settings, bool init = false)
        {
            if (init || settings.ModSettings?.Hotkeys?.Count > 0 && (socket.Settings.ModSettings.Hotkeys == null || !settings.ModSettings.Hotkeys.SequenceEqual(socket.Settings.ModSettings.Hotkeys ?? [])))
            {
                var converted = settings.ModSettings.Hotkeys.Select(kv => new KeybindRegister() { Name = kv.Value.StartsWith("/") ? kv.Key : kv.Value, DefaultKey = kv.Key }).ToArray();
                socket.Send(Response.Create("registerKeybind", converted));
            }
        }

        /// <summary>
        /// Creates a backup if the settings are very different from the current ones
        /// </summary>
        /// <param name="settings"></param>
        private void CreateBackupIfVeryDifferent(FlipSettings settings)
        {
            var current = FlipSettings.Value;
            var newSettings = settings;
            var diffCount = 0;
            if (current?.Visibility?.Volume != newSettings?.Visibility?.Volume)
                diffCount++;
            if (current?.WhiteList?.Count != newSettings?.WhiteList?.Count)
                diffCount++;
            if (current?.BlackList?.Count != newSettings?.BlackList?.Count)
                diffCount++;
            if (diffCount >= 2)
            {
                socket.TryAsyncTimes(async () =>
                {
                    if (current?.BlockExport == true)
                    {
                        await ConfigsCommand.Unloadconfig(socket);
                        socket.SendMessage(
                            "The protected Expert Config was unloaded without copying it into a backup.");
                        return;
                    }
                    socket.Dialog(db => db.MsgLine("Seems like you imported a different config, creating a backup of your current one")
                        .CoflCommand<BackupCommand>("Click to see your backups", "ls", "Click to see your backups\nRuns /cofl backup list"));
                    var backups = await BackupCommand.GetBackupList(socket);
                    var name = "Before last import";
                    backups.RemoveAll(b => b.Name == name);
                    var backup = await BackupCommand.WithoutPurchasedBase(socket.GetService<SettingsService>(), socket.UserId, current);
                    backups.Add(new BackupEntry() { Name = name, settings = backup });
                    await BackupCommand.SaveBackupList(socket, backups);

                    if (AccountSettings.Value.LoadedConfig?.Name == null)
                        return;
                    var loaded = AccountSettings.Value.LoadedConfig;
                    if (!string.IsNullOrEmpty(loaded.Name) && loaded.Name.Equals(settings.PublishedAs, StringComparison.OrdinalIgnoreCase))
                        return; // updated config
                    using var activity = socket.CreateActivity("backup", ConSpan).Log("created backup");
                    activity.Log($"previous config was {loaded.Name}, new one is {settings.PublishedAs}");
                    await ConfigsCommand.Unloadconfig(socket);
                    socket.SendMessage("Unloaded previous config you won't get automatic updates anymore.");
                }, "multiple settings warning");
            }
        }

        protected virtual async Task UpdateAccountInfo(AccountInfo info)
        {
            using var span = socket.CreateActivity("AuthUpdate", ConSpan)?
                .AddTag("premium", (await TierManager.GetCurrentCached()).ToString())
                .AddTag("userId", info.UserId);
            if (socket.IsClosed)
            {
                span?.Log("socket is closed");
                return;
            }
            if (AccountInfo?.Value is { } current && current.UserId != info.UserId)
                return; // another account was authorized meanwhile
            try
            {

                if (info.ConIds.Contains("logout"))
                {
                    SendMessage("You have been logged out");
                    span.Log("force loggout");
                    info.ConIds.Remove("logout");
                    await AccountInfo.Update(info);
                    socket.Close();
                    return;
                }
                if (info.CaptchaType == "vertical")
                {
                    if (info.LastMacroConnect < DateTime.Now.AddDays(-1))
                        info.LastMacroConnect = DateTime.Now.AddDays(-1);
                    SessionInfo.IsMacroBot = true;
                }

                var userIsVerifiedTask = VerificationHandler.MakeSureUserIsVerified(info, socket.SessionInfo);
                span.Log(JsonConvert.SerializeObject(info, Formatting.Indented));
                if (info.UserId != socket.UserId && socket.UserId?.Length > 2)
                {
                    info.UserId = socket.UserId;
                    await AccountInfo.Update(info);
                }
                var userIsTest = info.UserIdOld > 0 && info.UserIdOld < 10;
                if (info.ActiveConnectionId != SessionInfo.ConnectionId && !string.IsNullOrEmpty(info.ActiveConnectionId) && !userIsTest)
                {
                    // wait for settings sync
                    await Task.Delay(4500).ConfigureAwait(false);
                    var currentId = AccountInfo?.Value?.ActiveConnectionId;
                    if (currentId != SessionInfo.ConnectionId)
                    {
                        // multiple connections
                    }
                }

                _ = socket.TryAsyncTimes(async () =>
                {
                    await Task.Delay(100);
                    // Register or unregister with proxy service based on account info (no duplication on SessionInfo)
                    var proxyService = socket.GetService<ModCommands.Services.ProxyService>();
                    if (info.ProxyOptIn)
                        proxyService.RegisterSocket(socket);
                    else
                        proxyService.UnregisterSocket(socket);
                }, "proxy optin check", 1);
                var tier = await TierManager.GetCurrentCached();
                socket.SessionInfo.SessionTier = tier;
                // A silent reconnect is one where the same client reconnected (e.g. after a network blip).
                // Note: IsNewConnection() is derived asynchronously from the tier calculation and may not be
                // ready when this runs, so a genuinely new connection can be misdetected as a reconnect here.
                // Either way the setup below (settings wait, region routing, flip activation, flipper
                // registration) has to run so the connection actually works; only the user facing welcome
                // messages are suppressed on silent reconnects to avoid spamming them on every reconnect.
                var isSilentReconnect = !TierManager.IsNewConnection();

                // the welcome flow is only run once per connection, reconnects re-run the setup every time
                // (it is idempotent) so a connection misdetected as a reconnect still gets set up
                if (isSilentReconnect || !SessionInfo.SentWelcome)
                {
                    await SetupConnection(info, tier, span, isSilentReconnect);
                }

                await userIsVerifiedTask;
                await SubscribeToPlayerEvents();
                _ = socket.TryAsyncTimes(() => socket.GetService<BazaarSignalSubscriptionService>().RestoreAsync(socket),
                    "restore Bazaar orders", 2);
                socket.Send(Response.Create("loggedIn", new { uuid = SessionInfo.McUuid, verified = SessionInfo.VerifiedMc, tier = tier.ToString() }));
                if (isSilentReconnect)
                    Console.WriteLine("silent reconnect for " + socket.SessionInfo.McName + " conid " + socket.SessionInfo.clientConId);
            }
            catch (Exception) when (IsReleased)
            {
                span?.Log("connection closed during setup"); // its settings are disposed already
            }
            catch (Exception e)
            {
                socket.Error(e, "loading modsocket");
                span.AddTag("error", true);
                SendMessage(COFLNET + $"Your settings could not be loaded, please relink again :)");
            }
        }

        /// <summary>
        /// Runs the shared connection setup for both freshly opened connections and silent reconnects.
        /// Flip activation, flipper registration and region routing happen on both, while the user
        /// facing onboarding (hello, welcome message, tutorial) only runs for genuinely new connections.
        /// </summary>
        private async Task SetupConnection(AccountInfo info, AccountTier tier, Activity span, bool isSilentReconnect)
        {
            await WaitForSettingsLoaded(span);

            // (Re)activate flips and register with the flipper on every (re)connect so flips keep flowing.
            // This part must stay silent, it doesn't send any onboarding messages.
            if (FlipSettings.Value.ModSettings.AutoStartFlipper)
            {
                SessionInfo.FlipsEnabled = true;
                UpdateConnectionTier(tier, span);
                span?.AddTag("autoStart", isSilentReconnect ? "reconnect" : "true");
            }
            else
                span?.AddTag("autoStart", "false");

            // A silent reconnect is the same client reconnecting: it has already been welcomed, sending the
            // welcome again is spammy. Region routing still runs, it does nothing on the right server, but a
            // fresh connection misdetected as a reconnect lands on eu and would otherwise never reach us.
            if (isSilentReconnect)
            {
                await ApplyStoredRegionRouting(info, span);
                return;
            }

            SessionInfo.SentWelcome = true;
            await SendAuthorizedHello(info);
            await ApplyStoredRegionRouting(info, span);
            if (FlipSettings.Value.ModSettings.AutoStartFlipper)
            {
                SendMessage(socket.formatProvider.WelcomeMessage());
                ShowRegionHintIfApplicable(info);
            }
            else if (!FlipSettings.Value.ModSettings.AhDataOnlyMode)
            {
                socket.Dialog(db => db.Msg("What do you want to do?").Break
                    .CoflCommand<FlipCommand>($"> {McColorCodes.GOLD}AH flip  ", "true", $"{McColorCodes.GOLD}Show me flips!\n{McColorCodes.DARK_GREEN}(and reask on every start)\nexecutes {McColorCodes.AQUA}/cofl flip")
                    .CoflCommand<FlipCommand>(McColorCodes.DARK_GREEN + " always ah flip ", "always", McColorCodes.DARK_GREEN + "don't show this again and always show me flips")
                    .DialogLink<FlipDisableDialog>(McColorCodes.BLUE + " use the pricing data ", "never", "I don't want to flip")
                    .Break);
                await socket.TriggerTutorial<Welcome>();
            }
        }

        public async Task CheckRustOwnership(string userId)
        {
            try
            {
                var userApi = socket.GetService<Payments.Client.Api.UserApi>();
                var owns = await userApi.UserUserIdOwnsUntilPostAsync(userId, requestBody: new() { "rust-addon" });
                SessionInfo.RustAddonOwned = owns.Any(o => o.Key == "rust-addon" && o.Value > DateTime.UtcNow) || userId == "187605" || userId == "7"; // special case for developer
            }
            catch (Exception e)
            {
                socket.Error(e, "checking rust addon ownership");
            }
        }

        internal static bool UsesDirectConnectionType(string connectionType)
        {
            return string.IsNullOrWhiteSpace(connectionType);
        }

        internal static bool ShouldReconnectToEu(AccountInfo info, string connectionType)
        {
            return info.Region == "eu" && !UsesDirectConnectionType(connectionType);
        }

        internal enum RegionRoutingAction
        {
            None,
            ShowUnsupportedUsReconnect,
            RedirectToUs,
            RedirectToEu,
        }

        internal static bool SupportsRegionReconnect(bool isMacroBot, string version)
        {
            return !isMacroBot || !(version?.StartsWith("1.5.0") ?? false);
        }

        internal static string DeterminePreferredRegion(string storedRegion, string countryCode, bool hasPremiumPlus)
        {
            return hasPremiumPlus && string.Equals(countryCode, "US", StringComparison.OrdinalIgnoreCase)
                ? "us"
                : storedRegion;
        }

        internal static RegionRoutingAction DetermineRegionRoutingAction(AccountInfo info, string connectionType, bool hasPremiumPlus, bool supportsRegionReconnect, bool isDevMode)
        {
            if (hasPremiumPlus && UsesDirectConnectionType(connectionType))
            {
                if (info.Region == "us")
                {
                    if (!supportsRegionReconnect)
                        return RegionRoutingAction.ShowUnsupportedUsReconnect;
                    if (!isDevMode)
                        return RegionRoutingAction.RedirectToUs;
                }
                return RegionRoutingAction.None;
            }

            if (ShouldReconnectToEu(info, connectionType))
                return RegionRoutingAction.RedirectToEu;

            return RegionRoutingAction.None;
        }

        private int regionRoutingApplied;

        // knownTier overrides the cached tier, used when re-evaluating on a tier change before the cache is updated
        private async Task ApplyStoredRegionRouting(AccountInfo info, Activity span = null, AccountTier? knownTier = null)
        {
            if (info == null)
                return;
            var hasPremiumPlus = knownTier.HasValue
                ? knownTier.Value >= AccountTier.PREMIUM_PLUS
                : TierManager.HasAtLeast(AccountTier.PREMIUM_PLUS);
            var countryCode = socket.Headers["CF-IPCountry"];
            var preferredRegion = DeterminePreferredRegion(info.Region, countryCode, hasPremiumPlus);
            if (preferredRegion != info.Region)
            {
                info.Region = preferredRegion;
                await AccountInfo.Update(info);
            }
            var action = DetermineRegionRoutingAction(
                info,
                SessionInfo.ConnectionType,
                hasPremiumPlus,
                SupportsRegionReconnect(SessionInfo.IsMacroBot, socket.Version),
                MinecraftSocket.IsDevMode);
            span?.AddTag("countryCode", countryCode);
            span?.AddTag("regionRouting", action.ToString());

            if (action == RegionRoutingAction.None)
                return;
            // only route once per connection, the welcome flow and a later tier change can both reach this
            if (Interlocked.Exchange(ref regionRoutingApplied, 1) != 0)
                return;

            switch (action)
            {
                case RegionRoutingAction.ShowUnsupportedUsReconnect:
                    socket.Dialog(db => db.MsgLine("Your client doesn't seem to support switching regions"));
                    return;
                case RegionRoutingAction.RedirectToUs:
                    await SwitchRegionCommand.TryToConnect(socket);
                    return;
                case RegionRoutingAction.RedirectToEu:
                    socket.Dialog(db => db.MsgLine("Switching to eu server"));
                    socket.ExecuteCommand("/cofl connect wss://sky.coflnet.com/modsocket");
                    return;
                default:
                    return;
            }
        }

        private void ShowRegionHintIfApplicable(AccountInfo info)
        {
            var usesDirectConnection = UsesDirectConnectionType(SessionInfo.ConnectionType);
            if (TierManager.HasAtLeast(AccountTier.PREMIUM_PLUS)
                && usesDirectConnection
                && (socket.CurrentRegion == info.Region || info.Region == null)
                && info.Locale == "en")
            {
                socket.Dialog(db => db.CoflCommand<SwitchRegionCommand>(McColorCodes.GRAY + "Switching region is now done with /cofl switchregion <region>", "", "Click to see region options"));
            }
        }

        /// <summary>
        /// there can be a racecondition where the flipsettings are not yet loaded
        /// </summary>
        /// <param name="span"></param>
        /// <returns></returns>
        private async Task WaitForSettingsLoaded(Activity span)
        {
            for (int i = 1; i < 10; i++)
            {
                if (!string.IsNullOrEmpty(FlipSettings.Value?.Changer))
                    break;
                await Task.Delay(i * 100);
                span.Log("waiting for flipsettings");
            }
        }

        public async Task<IEnumerable<string>> GetMinecraftAccountUuids()
        {
            return (await GetAccountsHashSet()).OrderByDescending(o => o == SessionInfo.McUuid ? 1 : 0).ToList();
        }

        private async Task<HashSet<string>> GetAccountsHashSet()
        {
            if (SessionInfo.MinecraftUuids.Count() > 0)
                if (AccountInfo.Value != null)
                {
                    return SessionInfo.MinecraftUuids.Concat(AccountInfo.Value.McIds).ToHashSet();
                }
                else
                    return SessionInfo.MinecraftUuids;
            var result = (await socket.GetService<McAccountService>()
                .GetAllAccounts(UserId.Value, DateTime.UtcNow - TimeSpan.FromDays(60))).ToHashSet();
            var loadSuccess = result.Any();
            result.Add(SessionInfo.McUuid);
            if (!SessionInfo.McUuid.IsNullOrEmpty() && loadSuccess)
                SessionInfo.MinecraftUuids = result.ToHashSet();
            return result;
        }

        protected virtual void SendMessage(string message, string click = null, string hover = null)
        {
            socket.SendMessage(message, click, hover);
        }
        protected virtual void SendMessage(ChatPart[] parts)
        {
            socket.SendMessage(parts);
        }
        public virtual string GetAuthLink(string stringId)
        {
            var decoded = Convert.FromBase64String(stringId);
            var sum = 0;
            for (int i = 0; i < 16; i++)
            {
                sum += decoded[i];
            }
            var newid = Convert.ToBase64String(decoded.Append((byte)(sum % 256)).ToArray());
            var authBaseUrl = socket.ConnectionHost?.ToLowerInvariant() is "sky-mod.coflnet.com" or "sky-commands.coflnet.com"
                ? "https://sky-commands.coflnet.com"
                : "https://sky.coflnet.com";

            return $"{authBaseUrl}/authmod?mcid={SessionInfo.McName}&conId={HttpUtility.UrlEncode(newid)}&loginId={loginId:N}";
        }

        public void UpdateConnectionTier(AccountTier tier, Activity span = null)
        {
            ConSpan.SetTag("tier", tier.ToString());
            var flipperService = socket.GetService<FlipperService>();
            if (socket.HasFlippingDisabled() || FlipSettings.Value == null)
                return;
            if (FlipSettings.Value.DisableFlips)
            {
                SendMessage(COFLNET + "you currently don't receive flips because you disabled them", "/cofl set disableflips false", "click to enable");
                return;
            }
            if (tier == AccountTier.NONE)
            {
                // remove other tiers
                flipperService.RemoveConnection(socket);
                flipperService.AddNonConnection(socket, false);
            }
            if (tier == AccountTier.PREMIUM)
                flipperService.AddConnection(socket, false);
            else if (tier == AccountTier.PREMIUM_PLUS)
            {
                flipperService.AddConnectionPlus(socket, false);
            }
            else if (tier == AccountTier.STARTER_PREMIUM)
                flipperService.AddStarterConnection(socket, false);
            else if (tier == AccountTier.SUPER_PREMIUM)
            {
                DiHandler.GetService<PreApiService>().AddUser(socket, TierManager.ExpiresAt);
                flipperService.AddConnectionPlus(socket, false);
                SessionInfo.captchaInfo.LastSolve = DateTime.UtcNow;
                socket.SendMessage(McColorCodes.GRAY + "speedup enabled, remaining " + (TierManager.ExpiresAt - DateTime.UtcNow).ToString("g"));
            }
        }

        protected virtual async Task SendAuthorizedHello(AccountInfo accountInfo)
        {
            var user = UserService.Instance.GetUserById(int.Parse(accountInfo.UserId));
            var email = user.Email;
            string anonymisedEmail = UserService.Instance.AnonymiseEmail(email);
            if (SessionInfo.McName == null)
                await Task.Delay(800).ConfigureAwait(false); // allow another half second for the playername to be loaded
            var messageStart = $"Hello {SessionInfo.McName} ({anonymisedEmail}) \n";
            (var tier, var expire) = await TierManager.GetCurrentTierWithExpire();
            if (tier == AccountTier.NONE)
            {
                await Task.Delay(800).ConfigureAwait(false);
                if (expire < DateTime.UtcNow.AddMinutes(1)) // only refresh if it expires shortly (marked for non fully loaded)
                    await TierManager.RefreshTier();
                (tier, expire) = await TierManager.GetCurrentTierWithExpire();
            }
            socket.SessionInfo.SessionTier = tier;
            if (tier != AccountTier.NONE)
            {
                var timeZoneDifference = accountInfo.TimeZoneOffset;
                if (timeZoneDifference != 0)
                {
                    var timeDifference = TimeSpan.FromHours(timeZoneDifference);
                    expire = expire.Add(timeDifference);
                }
                SendMessage(
                    COFLNET + messageStart + $"You have {FormatTier(tier)} until {expire:yyyy-MMM-dd HH:mm} " + (timeZoneDifference == 0 ? "UTC" : ""), null,
                    $"That is in {McColorCodes.GREEN + (expire - DateTime.UtcNow).ToString("d'd 'h'h 'm'm 's's'")}"
                );
                if (tier == AccountTier.PREMIUM && expire <= DateTime.UtcNow + TimeSpan.FromDays(33) && expire >= DateTime.UtcNow + TimeSpan.FromDays(29.97)
                    && !TierManager.IsLicense) // licenses can't be upgraded
                {
                    socket.Dialog(db => db.CoflCommand<UpgradePlanCommand>(
                        "Seems like you recently bought premium, if you intended to buy prem+ click [here]", "", "Click to switch to prem+"));
                }
            }
            else
            {
                SendMessage(COFLNET + messageStart + $"You use the {McColorCodes.BOLD}FREE{McColorCodes.RESET} version of the flip finder", "/cofl buy", "Click to upgrade tier");
                if (TierManager.IsConnectedFromOtherAccount(out var otherUUid, out var userTier) && userTier != AccountTier.NONE)
                {
                    var name = await socket.GetPlayerName(otherUUid);
                    socket.Dialog(di => di
                        .Msg($"You are using your {userTier} on a the account with the name {McColorCodes.AQUA}{name}",
                            "/cofl licenses default " + SessionInfo.McName, "Click to change use it on this account"));
                }
            }
            if (socket.IsClosed)
                return;
            socket.ModAdapter.OnAuthorize(accountInfo);
        }

        private string FormatTier(AccountTier tier)
        {
            return tier switch
            {
                AccountTier.PREMIUM => McColorCodes.GREEN + "Premium",
                AccountTier.PREMIUM_PLUS => McColorCodes.GOLD + "PREMIUM PLUS",
                AccountTier.STARTER_PREMIUM => $"{McColorCodes.BOLD}starter {McColorCodes.RESET}premium",
                AccountTier.SUPER_PREMIUM => $"{McColorCodes.RED}{McColorCodes.OBFUSCATED}!!{McColorCodes.RESET + McColorCodes.RED} PreApi",
                _ => McColorCodes.GRAY + tier
            };
        }

        /// <summary>
        /// Execute every minute to clear collections
        /// </summary>
        public void HouseKeeping()
        {
            FlipProcessor.MinuteCleanup();
            var max = SessionInfo.SessionTier >= AccountTier.PREMIUM_PLUS ? 1000 : 200;
            while (socket.TopBlocked.Count > max)
                socket.TopBlocked.TryDequeue(out _);
            spamController.Reset();
            if (DateTime.UtcNow - socket.ConSpan.StartTimeUtc > TimeSpan.FromHours(1)) // Duration stays 0 until the span ends
            {
                socket.StartNewConnectionSpan();
            }
        }

        private void SendPing()
        {
            var blockedFlipFilterCount = FlipProcessor.BlockedFlipCount;
            FlipProcessor.PingUpdate();
            using var span = socket.CreateActivity("ping", ConSpan)?.AddTag("count", blockedFlipFilterCount);
            try
            {
                UpdateExtraDelay();
                spamController.Reset();
                if (blockedFlipFilterCount > 0 && SessionInfo.LastBlockedMsg.AddMinutes(FlipSettings.Value?.ModSettings?.MinutesBetweenBlocked ?? 0) < DateTime.UtcNow)
                {
                    SendBlockedMessage(blockedFlipFilterCount);
                }
                else
                {
                    socket.Send(Response.Create("ping", 0));
                }
                SendReminders();
                TickGuide();
                socket.TryAsyncTimes(async () =>
                {
                    await RemoveTempFilters();
                    await AddBlacklistOfSpam();
                }, "adjust temp filters", 1);

                UpdateConnectionIfNoFlipSent(span);
            }
            catch (InvalidOperationException)
            {
                socket.RemoveMySelf();
            }
            catch (Exception e)
            {
                span.Log("could not send ping\n" + e);
                socket.Error(e, "on ping"); // CloseBecauseError(e);
            }
        }

        private async Task AddBlacklistOfSpam()
        {
            var preApiService = socket.GetService<PreApiService>();
            var badSellers =
                socket.LastSent.Where(s => s.TargetPrice > s.Auction.StartingBid * 1.5
                            && !preApiService.IsSold(s.Auction.Uuid))
                .GroupBy(s => s.Auction.AuctioneerId + s.Auction.Tag).Where(g => g.Count() >= 3 && g.Max(a => a.Auction.Start) > DateTime.UtcNow - TimeSpan.FromMinutes(2))
                .ToList();
            if (badSellers.Any())
            {
                foreach (var item in badSellers)
                {
                    var matchType = FlipSettings.Value.MatchesSettings(FlipperService.LowPriceToFlip(item.First()));
                    if (FlipSettings.Value?.BlackList?.Any(b => b.ItemTag == item.First().Auction.Tag) ?? true)
                        continue;
                    if (matchType.Item2.StartsWith("white") && !FlipSettings.Value.ModSettings.TempBlacklistSpam)
                    {
                        socket.Dialog(db => db.CoflCommand<SetCommand>(
                            $"Would have blacklisted {item.First().Auction.ItemName} from {item.First().Auction.AuctioneerId} for baiting if TempBlacklistSpam was enabled, or it wasn't whitelisted",
                            $"modtempBlacklistSpam true",
                            "click to enable"));
                        continue;
                    }
                    Dictionary<string, string> filter = new()
                            { { "Seller", item.First().Auction.AuctioneerId }
                            };
                    if (matchType.Item2.StartsWith("white"))
                        filter.Add("ForceBlacklist", "true");
                    var added = AddBlacklist(new()
                    {
                        DisplayName = "Automatic blacklist of " + item.First().Auction.ItemName,
                        ItemTag = item.First().Auction.Tag,
                        filter = filter,
                        Tags = new List<string>() { "removeAfter=" + DateTime.UtcNow.AddHours(48).ToString("s") }
                    });
                    if (added)
                        socket.Dialog(db => db.CoflCommand<BlacklistCommand>(
                            $"Temporarily blacklisted {item.First().Auction.ItemName} from {item.First().Auction.AuctioneerId} for baiting",
                            $"rm {item.First().Auction.Tag} Seller={item.First().Auction.AuctioneerId}",
                            "click to remove again"));
                }
                await SaveFlipSettings();
                FlipSettings.Value.RecompileMatchers();
            }


            var threshold = FlipSettings.Value?.ModSettings?.TempBlacklistThreshold ?? 20;
            var boughtLast30Min = socket.LastPurchased.Where(l => l.Auction.Start > DateTime.UtcNow.AddMinutes(-30)).ToList();
            var boughtToMany = boughtLast30Min.GroupBy(l => l.Auction.Tag).Where(g => g.Count() > 2 && g.Count() * 100 / boughtLast30Min.Count() >= threshold).ToList();
            var blacklistChanged = false;
            foreach (var item in boughtToMany)
            {
                if (!AddTempFilter(item.Key))
                    continue;
                blacklistChanged = true;
                socket.Dialog(db => db.Msg($"Temporarily blacklisted {item.First().Auction.ItemName} as you bought {item.Count()} recently which is more than {threshold}% of your flips in the last 30 minutes"
                    , null, "More than usual items of one type usually indicate \n"
                    + $"that the value is {McColorCodes.ITALIC}dropping due to a hypixel update{McColorCodes.RESET}.\n"
                    + $"To adjust the threshold run {McColorCodes.GRAY}({McColorCodes.YELLOW}101 to disable{McColorCodes.GRAY})\n"
                    + $"{McColorCodes.AQUA}/cofl set modtempBlacklistThreshold <percentage>"));
            }

            var toBlock = socket.LastSent.Where(s =>
                    s.Auction.Start > DateTime.UtcNow - TimeSpan.FromMinutes(3) &&
                    s.TargetPrice > s.Auction.StartingBid * 2 &&
                    !preApiService.IsSold(s.Auction.Uuid)
                    && FlipSettings.Value?.ModSettings?.TempBlacklistSpam == true
                )
                .GroupBy(s => s.Auction.Tag).Where(g => g.Count() >= 10).ToList();
            var playersToBlock = BlockPlayerBaiting(preApiService);
            foreach (var item in toBlock)
            {
                if (!AddTempFilter(item.Key))
                    continue;
                blacklistChanged = true;
                socket.SendMessage(COFLNET + $"Temporarily blacklisted {item.First().Auction.ItemName} for spamming");
            }
            if (playersToBlock.Count > 0 || blacklistChanged)
            {
                await SaveFlipSettings();
                FlipSettings.Value.RecompileMatchers();
            }
        }

        private List<IGrouping<string, LowPricedAuction>> BlockPlayerBaiting(PreApiService preApiService)
        {
            var playersToBlock = socket.LastSent.Where(s =>
                    s.Auction.Start > DateTime.UtcNow - TimeSpan.FromMinutes(3) &&
                    s.TargetPrice > s.Auction.StartingBid * 2 &&
                    !preApiService.IsSold(s.Auction.Uuid)
                )
                .GroupBy(s => s.Auction.AuctioneerId).Where(g => g.Count() >= 5).ToList();
            var newlyBlocked = new List<IGrouping<string, LowPricedAuction>>();
            foreach (var item in playersToBlock)
            {
                var player = item.Key;
                if (!AddBlacklist(new()
                {
                    DisplayName = "Automatic blacklist",
                    filter = new()
                        { { "ForceBlacklist", "true" }, { "Seller", player }
                        },
                    Tags = new List<string>() { "removeAfter=" + DateTime.UtcNow.AddHours(8).ToString("s") }
                }))
                    continue;
                newlyBlocked.Add(item);
                socket.SendMessage(COFLNET + $"Temporarily blacklisted {player} for baiting");
            }

            return newlyBlocked;
        }

        private bool AddTempFilter(string key)
        {
            return AddBlacklist(new()
            {
                DisplayName = "auto blacklist " + key,
                ItemTag = key,
                filter = new()
                    {  { "ForceBlacklist", "true" }
                    },
                Tags = ["removeAfter=" + DateTime.UtcNow.AddHours(8).ToString("s")]
            });
        }

        public bool AddBlacklist(ListEntry toAdd)
        {
            if (FlipSettings.Value.BlackList.Contains(toAdd))
                return false;

            FlipSettings.Value.BlackList.Add(toAdd);
            return true;
        }

        private void SendBlockedMessage(int blockedFlipFilterCount)
        {
            socket.SendMessage(new ChatPart(COFLNET + $"Your settings blocked {blockedFlipFilterCount} in the last minute",
                    "/cofl blocked",
                    $"{McColorCodes.GRAY} execute {McColorCodes.AQUA}/cofl blocked{McColorCodes.GRAY} to list blocked flips\n" +
                    $"{McColorCodes.GRAY}This message is meant to show you that there were flips\n" +
                    $"{McColorCodes.GRAY}You can make it show less within /cofl set 3"),
                new ChatPart(" ", "/cofl void"));
            if (SessionInfo.LastBlockedMsg == default)
                socket.TryAsyncTimes(() => socket.TriggerTutorial<Blocked>(), "blocked tutorial");
            SessionInfo.LastBlockedMsg = DateTime.UtcNow;

            // remove blocked (if clear failed to do so)
            socket.TryAsyncTimes(async () =>
            {
                if (SessionInfo.SessionTier >= AccountTier.PREMIUM_PLUS)
                {
                    using var span = socket.CreateActivity("blockedcleanup", ConSpan);
                    var service = socket.GetService<IBlockedService>();
                    span.Log($"Queued count: {socket.TopBlocked.Count}");
                    await service.ArchiveBlockedFlipsUntil(socket.TopBlocked, socket.UserId, 100);
                    return;
                }
                while (socket.TopBlocked.Count > 300)
                    socket.TopBlocked.TryDequeue(out _);
            }, "blocked cleanup");
        }

        private void UpdateConnectionIfNoFlipSent(Activity span)
        {
            socket.TryAsyncTimes(async () =>
            {
                // Revocation must also reach connections that are actively receiving flips.
                var tier = await TierManager.GetCurrentCached();
                if (tier != SessionInfo.SessionTier
                    || !socket.LastSent.Any(s => s.Auction.Start > DateTime.UtcNow.AddMinutes(-3)))
                    UpdateConnectionTier(tier, span);
            }, "refresh access and resub to flips");
        }

        /// <summary>Re-sends the advisor display before its lifetime lapses and starts due refreshes, both without waiting</summary>
        internal void TickGuide()
        {
            var guide = SessionInfo.Guide;
            if (guide == null)
                return;
            try
            {
                guide.Slot.Tick();
                guide.Refresher.Tick();
            }
            catch (Exception e)
            {
                // the advisor must never break the ping: the rest of it (temp filters, connection checks) still has to run
                dev.Logger.Instance.Error(e, "advisor tick");
            }
        }

        private void SendReminders()
        {
            var reminders = AccountSettings?.Value?.Reminders?.Where(r => r.TriggerTime < DateTime.UtcNow).ToList();
            if (reminders == null)
                return;
            foreach (var item in reminders)
            {
                socket.SendSound("note.pling");
                SendMessage($"[§1R§6eminder§f]§7: " + McColorCodes.WHITE + item.Text);
                AccountSettings?.Value?.Reminders?.Remove(item);
            }
            if (reminders.Count > 0)
                AccountSettings?.Update().Wait();
        }

        private async Task RemoveTempFilters()
        {
            if (FlipSettings.Value == null)
                return;
            var update = false;
            RemoveFilterFromList(FlipSettings.Value.WhiteList);
            RemoveFilterFromList(FlipSettings.Value.BlackList);
            if (update)
            {
                await SaveFlipSettings();
                FlipSettings.Value.RecompileMatchers();
            }
            void RemoveFilterFromList(List<ListEntry> list)
            {
                if (list == null)
                    return;
                foreach (var filter in list
                        .Where(f => f.Tags != null &&
                            f.Tags.Any(s => s != null && s.StartsWith("removeAfter=") &&
                                DateTime.TryParse(s.Split('=').Last(), out var dt) &&
                                dt < DateTime.UtcNow)
                                || (f.filter?.ContainsKey("removeAfter") ?? false)
                                ).ToList())
                {
                    socket.SendMessage(COFLNET + $"Removed filter {filter.ItemTag} because it was set to expire");
                    list.Remove(filter);
                    update = true;
                }
            }
        }

        public virtual void StartTimer(double seconds = 10, string prefix = "§c")
        {
            var mod = FlipSettings.Value?.ModSettings;
            if (socket.Version == "1.3-Alpha")
                socket.SendMessage(COFLNET + "You have to update your mod to support the timer");
            else
                socket.Send(Response.Create("countdown", new
                {
                    seconds,
                    widthPercent = (mod?.TimerX ?? 0) == 0 ? 10 : mod.TimerX,
                    heightPercent = (mod?.TimerY ?? 0) == 0 ? 10 : mod.TimerY,
                    scale = (mod?.TimerScale ?? 0) == 0 ? 2 : mod.TimerScale,
                    prefix = ((mod?.TimerPrefix.IsNullOrEmpty() ?? true) || prefix != "§c") ? prefix : mod.TimerPrefix,
                    maxPrecision = (mod?.TimerPrecision ?? 0) == 0 ? 3 : mod.TimerPrecision
                }));
        }

        private void UpdateExtraDelay()
        {
            socket.TryAsyncTimes(async () =>
            {
                if (socket.HasFlippingDisabled())
                    return;
                await Task.Delay(new Random().Next(1, 3000)).ConfigureAwait(false);
                var ids = await GetMinecraftAccountUuids();
                var isBot = socket.ModAdapter is AfVersionAdapter;
                string accountForLicense = null;
                if (TierManager.DefaultAccount == SessionInfo.McUuid || TierManager.IsLicense)
                    accountForLicense = SessionInfo.McUuid;
                var summary = await DelayHandler.Update(ids, LastCaptchaSolveTime, accountForLicense);
                if (summary == null)
                    throw new Exception("DelayHandler.Update returned null");
                SessionInfo.NotPurchaseRate = summary.nonpurchaseRate;
                SessionInfo.NoSharedDelay = summary.SingleAccountDelay;

                if (summary.Penalty > TimeSpan.Zero)
                {
                    using var span = socket.CreateActivity("nerv", ConSpan);
                    span.Log(JsonConvert.SerializeObject(ids, Formatting.Indented));
                    span.Log(JsonConvert.SerializeObject(summary, Formatting.Indented));
                    span.Log($"license: {accountForLicense}");
                    if (SessionInfo.McUuid != null)
                        span.AddTag("uuid", SessionInfo.McUuid);
                }
                if (summary.HasBadPlayer && Random.Shared.NextDouble() < 0.1)
                {
                    await SendShitFlip();
                }
                if (summary.ReduceBadActions && Random.Shared.Next(0, 100) < AccountInfo.Value.BadActionCount)
                {
                    AccountInfo.Value.BadActionCount--;
                    await AccountInfo.Update(AccountInfo.Value);
                }
                if (SessionInfo.NotPurchaseRate > 2 && socket.Settings?.MinProfit > 1_500_000 && DateTime.UtcNow.Minute % 15 == 0
                    && summary.LastPurchase < DateTime.UtcNow.AddMinutes(-30))
                {
                    socket.Dialog(db => db.MsgLine("It seems like you were unable to purchase flips recently. \n"
                      + "If you tried a lot we recommend you to lower your minprofit setting and maybe block flips with high profit.\n"
                      + "That should help you to get flips with less competition"));
                }
                if (isBot)
                    return;
                await SendAfkWarningMessages(summary).ConfigureAwait(false);

            }, "retrieving penalty");
        }

        private async Task SendShitFlip()
        {
            var itemIds = new List<int>() { 10521, 1306, 1249, 2338, 1525, 1410, 3000, 1271, 6439 }; // good luck figuring those out
            using var context = new HypixelContext();
            var start = DateTime.UtcNow - TimeSpan.FromMinutes(1);
            var maxId = context.Auctions.Max(a => a.Id);
            var auctions = context.Auctions.Where(a =>
                a.Id > maxId - 1000 && a.End > DateTime.UtcNow
                && a.Start > start
                && a.HighestBidAmount == 0 && a.StartingBid > 15_000_000)
                .Include(a => a.NbtData).Include(a => a.Enchantments).Take(50).ToList();


            var sniperService = socket.GetService<ISniperClient>();
            var values = await sniperService.GetPrices(auctions);
            var combined = auctions.Zip(values, (a, v) => new { Auction = a, Value = v }).ToList();
            foreach (var item in combined.OrderByDescending(c => c.Auction.StartingBid - c.Value.Median).Take(5).OrderByDescending(a => Random.Shared.Next()).Take(2))
            {
                var auction = item.Auction;
                if (Random.Shared.NextDouble() < 0.3)
                    AddNameSuffix(auction, "!");
                else if (Random.Shared.NextDouble() < 0.3)
                    AddNameSuffix(auction, "-us");
                var loss = auction.StartingBid - item.Value.Median;
                using var sendSpan = socket.CreateActivity("shitItem", ConSpan)
                        ?.AddTag("auctionId", auction.Uuid)?.AddTag("ip", socket.ClientIp)
                        .AddTag("estLoss", loss).AddTag("options", auctions.Count);
                if (loss < 10_000_000)
                    continue;
                var tracker = DiHandler.GetService<CircumventTracker>();
                var sent = await tracker.SendChallangeFlip(socket, FlipperService.LowPriceToFlip(new LowPricedAuction()
                {
                    Auction = auction,
                    Finder = LowPricedAuction.FinderType.SNIPER,
                    DailyVolume = (float)(1 + Random.Shared.NextDouble() * 10),
                    AdditionalProps = new() { { "match", "whitelist shitflip" } },
                    TargetPrice = (long)(auction.StartingBid * (1.1 + Random.Shared.NextDouble()))
                }));
                if (!sent)
                    continue;
                await Task.Delay(Random.Shared.Next(500, 10000));
            }

        }

        /// <summary>Auctions loaded from the database have no context</summary>
        internal static void AddNameSuffix(SaveAuction auction, string suffix)
            => (auction.Context ??= new())["cname"] = auction.ItemName + McColorCodes.DARK_GRAY + suffix;

        private async Task SendAfkWarningMessages(DelayHandler.Summary sumary)
        {
            if (socket.HasFlippingDisabled() || socket.CurrentRegion != "eu")
                return;
            var recentlySwitchedFromMarco = AccountInfo?.Value?.LastMacroConnect > DateTime.UtcNow.AddDays(-2);
            if (recentlySwitchedFromMarco && !sumary.AntiAfk && SessionInfo.captchaInfo.LastSolve < DateTime.UtcNow - Coflnet.Sky.Commands.MC.DelayHandler.MacroSwitchSessionCaptchaAge
                && SessionInfo.captchaInfo.LastGenerated < DateTime.UtcNow.AddMinutes(-20)
                && AccountInfo?.Value?.LastCaptchaSolve < DateTime.UtcNow - Coflnet.Sky.Commands.MC.DelayHandler.MacroSwitchAccountCaptchaAge
                )
            {
                SessionInfo.IsMacroBot = true;
                if (AccountInfo?.Value?.LastMacroConnect > DateTime.UtcNow.AddHours(-1))
                {
                    SendMessage("You were recently found to be afk macroing. \nTo proof that you are a human please solve this captcha.\nAlternatively click this to disable flips", "/cofl flip off", "disable flips until reconnect");
                    SendMessage(new CaptchaGenerator().SetupChallenge(socket, SessionInfo.captchaInfo));
                }
                return;
            }
            if (sumary.AntiAfk)
            {
                if (SessionInfo.captchaInfo.LastGenerated < DateTime.UtcNow.AddMinutes(-20))
                {
                    socket.Send(Response.Create("getMods", 0));
                    await Task.Delay(1000).ConfigureAwait(false);
                    SendMessage("Hello there, you acted suspiciously like a macro bot (flipped consistently for multiple hours and/or fast). \nPlease select the correct answer to prove that you are not.", null, "You are delayed until you do");
                    SendMessage(new CaptchaGenerator().SetupChallenge(socket, SessionInfo.captchaInfo));
                    await socket.TriggerTutorial<CaptchaTutorial>();
                    await Task.Delay(2000);
                    if (SessionInfo.ModsFound == null)
                    {
                        AccountInfo.Value.Tricks.TickFound("noMods");
                        await AccountInfo.Update();
                    }
                }
                else if (SessionInfo.captchaInfo.LastGenerated.Minute % 4 == 1)
                {
                    socket.Dialog(db => db.CoflCommand<CaptchaCommand>($"You are currently delayed for likely being afk. Click to get a letter captcha to prove you are not.", "", "Generates a new captcha"));
                }
            }
            if (sumary.MacroWarning)
            {
                using var span = socket.CreateActivity("macroWarning", ConSpan)?.AddTag("name", SessionInfo.McName);
                //          SendMessage("\nWe detected macro usage on your account. \nPlease stop using any sort of unfair advantage immediately. You may be additionally and permanently delayed if you don't.");
            }
        }

        private DateTime LastCaptchaSolveTime => socket.ModAdapter is AfVersionAdapter ? DateTime.Now :
            (AccountInfo?.Value?.LastCaptchaSolve > SessionInfo.LastCaptchaSolve ? AccountInfo.Value.LastCaptchaSolve : SessionInfo.LastCaptchaSolve);

        internal Task SendFlipBatch(IEnumerable<LowPricedAuction> flips) => FlipProcessor.ProcessBatch(flips);

        internal async Task SendFlipBatch(LowPricedAuction flip)
        {
            await FlipProcessor.ProcessFlip(flip);
        }

        private void UnregisterAutotip(string userId)
        {
            try
            {
                socket.GetService<AutotipService>()?.UnregisterConnection(userId);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to unregister from autotip service: {ex.Message}");
            }
        }

        public void Dispose()
        {
            QueueRealizedProfit();
            disposed = true;
            sessionCts.Cancel();
            UnregisterAutotip(UserId?.Value);

            // Unregister from proxy service, sockets that never logged in were never registered
            try
            {
                if (HasUser())
                {
                    var proxyService = socket.GetService<ModCommands.Services.ProxyService>();
                    proxyService?.UnregisterSocket(socket);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to unregister socket from proxy service: {ex.Message}");
            }

            // Remove from pre-api local users on disconnect
            try
            {
                var preApiService = socket.GetService<PreApiService>();
                preApiService?.RemoveUser(socket);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to remove from pre-api: {ex.Message}");
            }

            try
            {
                socket.GetService<ITutorialService>()?.Release(socket);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to release tutorial state: {ex.Message}");
            }
            ReleaseResources();
        }

        /// <summary>
        /// Hands the cached user, tier and accounts to the realized profit stats before the session values are
        /// released. Reads only cached values, never blocks and never throws.
        /// </summary>
        private void QueueRealizedProfit()
        {
            try
            {
                // optional: not every host (e.g. the proxy backend) runs the realized profit stats
                var queue = DiHandler.ServiceProvider.GetService<RealizedProfitQueue>();
                if (queue == null)
                    return;
                // InvalidateCache zeroes ExpiresAt when another connection takes over, the last calculated expiry survives that
                var snapshot = RealizedProfitSnapshot.Create(UserId?.Value, SessionInfo.SessionTier,
                    TierManager?.LastCalculatedExpiresAt ?? default, AccountInfo?.Value, SessionInfo);
                if (snapshot == null)
                    return;
                queue.TryEnqueue(snapshot);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to queue realized profit: {ex.Message}");
            }
        }

        /// <summary>
        /// Disposes everything the session created, safe to call multiple times.
        /// Called again when setup finishes after the session was already disposed
        /// </summary>
        private void ReleaseResources()
        {
            foreach (var cleanup in new Action[]
            {
                () => Interlocked.Exchange(ref commandSub, null)?.Unsubscribe(),
                () => FlipSettings?.Dispose(),
                () => UserId?.Dispose(),
                () => AccountInfo?.Dispose(),
                () => SessionInfo?.Dispose(),
                () => AccountSettings?.Dispose(),
                () => PrivacySettings?.Dispose(),
                () => PingTimer?.Dispose(),
                () => FilterState?.Dispose(),
                () => { if (TierManager != null) TierManager.OnTierChange -= TierChangedHandler; },
                () => TierManager?.Dispose(),
            })
            {
                try
                {
                    cleanup();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to dispose session part: {ex.Message}");
                }
            }
        }

        private bool HasUser()
        {
            try
            {
                _ = socket.UserId;
                return true;
            }
            catch (NoLoginException)
            {
                return false;
            }
        }
    }

    public interface IAuthUpdate
    {
        event EventHandler<string> OnLogin;
    }
}

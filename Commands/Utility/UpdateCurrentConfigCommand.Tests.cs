using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.Settings.Client.Api;
using Coflnet.Sky.Settings.Client.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using FinderType = Coflnet.Sky.Core.LowPricedAuction.FinderType;

namespace Coflnet.Sky.Commands.MC;

[NonParallelizable]
public class UpdateCurrentConfigCommandTests
{
    private static readonly string UserId = MinecraftSocket.IsDevMode ? "1" : "42";
    private const string OwnerId = "17";
    private const FinderType FlipperAndAi = FinderType.FLIPPER | FinderType.AI;
    private Dictionary<(string, string), string> store;
    private SettingsService settingsService;
    private TestSocket socket;

    [SetUp]
    public void Setup()
    {
        store = new();
        var api = new Mock<ISettingsApi>();
        api.Setup(a => a.GetSettingWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string user, string key, int _, CancellationToken _) => store.TryGetValue((user, key), out var value)
                ? new ApiResponse<string>(HttpStatusCode.OK, value)
                : new ApiResponse<string>(HttpStatusCode.NoContent, null));
        api.Setup(a => a.UpdateSettingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string user, string key, string value, int _, CancellationToken _) => store[(user, key)] = value)
            .Returns(Task.CompletedTask);
        settingsService = new SettingsService(Mock.Of<IConfiguration>(), NullLogger<SettingsService>.Instance, api.Object);
        DiHandler.OverrideService<SettingsService, SettingsService>(settingsService);
        DiHandler.OverrideService<ILogger<SelfUpdatingValue<OwnedConfigs>>, NullLogger<SelfUpdatingValue<OwnedConfigs>>>(
            NullLogger<SelfUpdatingValue<OwnedConfigs>>.Instance);
        var accounts = new Mock<McAccountService>();
        accounts.Setup(a => a.GetUserId("uuid")).ReturnsAsync(new McConnect.Models.User { ExternalId = OwnerId });
        socket = new TestSocket(settingsService, accounts);
    }

    [Test]
    public async Task ConfigUpdateKeepsRemovedFinderAndAppliesOtherChanges()
    {
        await Publish("main", Config(FlipperAndAi, 1, "A"), Config(FlipperAndAi | FinderType.SNIPER, 5, "A", "B"));
        await StartWith("main", 1);
        Current.AllowedFinders = FinderType.FLIPPER;

        await new UpdateCurrentConfigCommand().Execute(socket, "");

        Current.AllowedFinders.Should().Be(FinderType.FLIPPER | FinderType.SNIPER);
        Current.MinProfit.Should().Be(5);
        Current.BlackList.Select(e => e.ItemTag).Should().Equal("A", "B");
        Current.BlockExport.Should().BeTrue();
        Account.LoadedConfig.Version.Should().Be(2);
        (await SellConfigCommand.GetArchived(settingsService, OwnerId, "main", 2)).Should().NotBeNull("the next update compares with it");
    }

    [Test]
    public async Task SkipSettingsOnlyUpdatesFilters()
    {
        await Publish("main", Config(FlipperAndAi, 1, "A"), Config(FinderType.SNIPER, 5, "B"));
        await StartWith("main", 1);

        await new UpdateCurrentConfigCommand().Execute(socket, "skipSettings=true");

        Current.AllowedFinders.Should().Be(FlipperAndAi);
        Current.MinProfit.Should().Be(1);
        Current.BlackList.Select(e => e.ItemTag).Should().Equal("B");
        Account.LoadedConfig.Version.Should().Be(2);
    }

    [Test]
    public async Task BaseConfigUpdateKeepsRemovedFinderAndDisabledEntry()
    {
        await SetupBaseUpdate();

        // what the auto update and the button in the update message execute
        await new UpdateCurrentConfigCommand().Execute(socket, "");

        Current.AllowedFinders.Should().Be(FinderType.FLIPPER, "the user turned the AI finder off");
        Current.BlackList.Single(e => e.ItemTag == "BASE").Disabled.Should().BeTrue();
        Current.BlackList.Select(e => e.ItemTag).Should().BeEquivalentTo("A", "BASE", "NEW_BASE");
        Current.BlockExport.Should().BeTrue();
        Account.BaseConfigVersion.Should().Be(2);
        socket.Messages.Should().NotContain(m => m.Contains("updated to v"), "the update must not trigger itself again");
    }

    [Test]
    public async Task AvailableBaseConfigUpdateIsLoadedAutomatically()
    {
        await SetupBaseUpdate();

        await socket.sessionLifesycle.FilterState.SubToConfigChanges();
        for (var i = 0; i < 100 && !socket.Messages.Any(m => m.Contains("(BaseConfig)")); i++)
            await Task.Delay(100);

        Account.BaseConfigVersion.Should().Be(2);
        Current.AllowedFinders.Should().Be(FinderType.FLIPPER);
        socket.Messages.Count(m => m.Contains("updated to v")).Should().Be(1);
    }

    [Test]
    public async Task BaseConfigUpdateOfAConfigThatIsNotLoadedLoadsItOnce()
    {
        await SetupBaseUpdate();
        var other = Config(FlipperAndAi, 1, "OTHER");
        await Publish("other", other);
        Account.LoadedConfig = new() { Name = "other", OwnerId = OwnerId, Version = 1 };
        var child = await settingsService.GetCurrentValue<ConfigContainer>(OwnerId, SellConfigCommand.GetKeyFromname("main"), () => null);
        var newBase = await settingsService.GetCurrentValue<ConfigContainer>(OwnerId, SellConfigCommand.GetKeyFromname("base"), () => null);
        Account.AutoUpdateConfig = false;

        socket.sessionLifesycle.FilterState.BaseConfigUpdate(child, newBase);

        socket.Clicks.Should().Equal($"/cofl loadconfig {OwnerId} main");
    }

    [Test]
    public void ManagedSettingsHaveNoKeepOnImportMarkerFromTheBase()
    {
        var baseSettings = Config(FinderType.FLIPPER, 1, "BASE");
        baseSettings.BlackList[0].filter = new() { { "KeepOnImport", "true" } };

        var managed = LoadConfigCommand.BuildManagedSettings(
            new() { OwnerId = OwnerId, Settings = Config(FinderType.FLIPPER, 1) }, new() { OwnerId = OwnerId, Settings = baseSettings }, UserId);

        managed.BlackList.Single().filter.Should().BeEmpty("loading removes it too, so the entry would look changed by the user");
    }

    [Test]
    public void KeepOnImportEntryStillOverridesTheOneOfTheBase()
    {
        var settings = Config(FinderType.FLIPPER, 1, "A");
        settings.BlackList[0].filter = new() { { "KeepOnImport", "true" }, { "MinProfit", "10m" } };
        var baseSettings = Config(FinderType.FLIPPER, 1, "A");
        baseSettings.BlackList[0].filter = new() { { "MinProfit", "1m" } };

        var managed = LoadConfigCommand.BuildManagedSettings(
            new() { OwnerId = OwnerId, Settings = settings }, new() { OwnerId = OwnerId, Settings = baseSettings }, UserId);

        managed.BlackList.Should().ContainSingle().Which.filter["MinProfit"].Should().Be("10m");
    }

    [Test]
    public async Task BackupOfOwnConfigLeavesOutTheBaseOfSomebodyElse()
    {
        (await BackupItems(baseOwner: OwnerId)).Should().Equal("A");
        (await BackupItems(baseOwner: UserId)).Should().Equal("A", "BASE");
    }

    private async Task<IEnumerable<string>> BackupItems(string baseOwner)
    {
        var main = Config(FinderType.FLIPPER, 1, "A");
        main.BasedConfig = $"{baseOwner}:base";
        var settings = LoadConfigCommand.BuildManagedSettings(
            new() { OwnerId = UserId, Settings = main }, new() { OwnerId = baseOwner, Settings = Config(FinderType.FLIPPER, 1, "BASE") }, UserId);
        settings.BlockExport.Should().BeFalse("creators could not publish their own config otherwise");
        await settingsService.UpdateSetting(UserId, "owned_configs", new OwnedConfigs { Configs = [new() { Name = "base", OwnerId = baseOwner }] });

        var backup = await BackupCommand.WithoutPurchasedBase(settingsService, UserId, settings);

        settings.BlackList.Should().HaveCount(2, "the loaded settings stay as they are");
        return backup.BlackList.Select(e => e.ItemTag);
    }

    [Test]
    public async Task UpdatingAnUpToDateConfigDoesNotLoadItAgain()
    {
        await SetupBaseUpdate();
        await new UpdateCurrentConfigCommand().Execute(socket, "");
        socket.Messages.Clear();

        await new UpdateCurrentConfigCommand().Execute(socket, "");

        socket.Messages.Should().Equal("Config is up to date.");
    }

    [Test]
    public async Task LoadingByHandStillResetsToTheConfig()
    {
        await SetupBaseUpdate();

        await new LoadConfigCommand().Execute(socket, $"{OwnerId} main");

        Current.AllowedFinders.Should().Be(FlipperAndAi);
        Current.BlackList.Should().NotContain(e => e.Disabled);
    }

    [Test]
    public async Task BaseConfigUpdateOfUnarchivedVersionKeepsTheSettingsAndOffersAReset()
    {
        await SetupBaseUpdate();
        store.Remove((OwnerId + "_archive", "seller_config_base_version_1"));

        await new UpdateCurrentConfigCommand().Execute(socket, "");

        Current.AllowedFinders.Should().Be(FinderType.FLIPPER);
        Current.BlackList.Single(e => e.ItemTag == "BASE").Disabled.Should().BeTrue();
        Account.BaseConfigVersion.Should().Be(1, "the update is offered again on the next connect");
        socket.Clicks.Should().Equal($"/cofl loadconfig {OwnerId} main");
    }

    [Test]
    public async Task BaseConfigIsFoundWhenTheStoredOwnerNameIsAnId()
    {
        await SetupBaseUpdate(baseOwner: "Seller");

        await new UpdateCurrentConfigCommand().Execute(socket, "");

        Current.AllowedFinders.Should().Be(FinderType.FLIPPER);
        Current.BlackList.Single(e => e.ItemTag == "BASE").Disabled.Should().BeTrue();
        Current.BlackList.Should().Contain(e => e.ItemTag == "NEW_BASE");
        Account.BaseConfigVersion.Should().Be(2);
        (await settingsService.GetCurrentValue<OwnedConfigs>(UserId, "owned_configs", () => null)).Configs[1].OwnerName.Should().Be("Seller");
        // backup and refund use this to tell what belongs to the config
        (await ExpertConfigRefundService.GetLoadedManagedSettings(settingsService, UserId, Account)).BaseAccess.Should().NotBeNull();
    }

    private FlipSettings Current => socket.sessionLifesycle.FlipSettings.Value;
    private AccountSettings Account => socket.sessionLifesycle.AccountSettings.Value;

    private async Task SetupBaseUpdate(string baseOwner = OwnerId)
    {
        var main = Config(FlipperAndAi, 1, "A");
        main.BasedConfig = $"{baseOwner}:base";
        await Publish("main", main);
        await Publish("base", Config(FinderType.FLIPPER, 1, "BASE"), Config(FinderType.FLIPPER, 1, "BASE", "NEW_BASE"));
        await StartWith("main", 1, baseVersion: 1, baseOwner);
        Current.AllowedFinders = FinderType.FLIPPER;
        Current.BlackList.Single(e => e.ItemTag == "BASE").Disabled = true;
    }

    private static FlipSettings Config(FinderType finders, long minProfit, params string[] blacklist) => new()
    {
        AllowedFinders = finders,
        MinProfit = minProfit,
        BlackList = blacklist.Select(tag => new ListEntry { ItemTag = tag }).ToList(),
        WhiteList = [],
        ModSettings = new(),
        Visibility = new()
    };

    private async Task Publish(string name, params FlipSettings[] versions)
    {
        var config = new ConfigContainer { Name = name, OwnerId = OwnerId };
        foreach (var settings in versions)
        {
            config.Version++;
            if (config.Settings != null)
                config.Diffs[config.Version] = SettingsDiffer.GetDifferences(config.Settings, settings);
            config.Settings = settings;
            await SellConfigCommand.EnsureArchived(settingsService, config);
        }
        await settingsService.UpdateSetting(OwnerId, SellConfigCommand.GetKeyFromname(name), config);
    }

    private async Task StartWith(string name, int version, int baseVersion = 0, string baseOwner = OwnerId)
    {
        var owned = new OwnedConfigs
        {
            Configs = [new() { Name = name, OwnerId = OwnerId, Version = version }, new() { Name = "base", OwnerId = OwnerId, OwnerName = baseOwner, Version = 1 }]
        };
        await settingsService.UpdateSetting(UserId, "owned_configs", owned);
        var account = new AccountSettings { LoadedConfig = owned.Configs[0], BaseConfigVersion = baseVersion };
        var loaded = await ExpertConfigRefundService.GetLoadedManagedSettings(
            settingsService, UserId, account);
        // purchases through the button in the "buy the base" message stored the id as name
        owned.Configs[1].OwnerName = OwnerId;
        await settingsService.UpdateSetting(UserId, "owned_configs", owned);
        socket.SetLifecycle(new ModSessionLifesycle(socket)
        {
            UserId = SelfUpdatingValue<string>.CreateNoUpdate(UserId),
            AccountSettings = SelfUpdatingValue<AccountSettings>.CreateNoUpdate(account),
            FlipSettings = SelfUpdatingValue<FlipSettings>.CreateNoUpdate(loaded.Settings),
            TierManager = Mock.Of<IAccountTierManager>()
        });
    }

    private sealed class TestSocket(SettingsService settings, Mock<McAccountService> accounts) : MinecraftSocket
    {
        public List<string> Messages { get; } = new();
        public List<string> Clicks { get; } = new();
        public override bool IsClosed => false;
        public override Activity CreateActivity(string name, Activity parent = null) => null;
        public void SetLifecycle(ModSessionLifesycle lifecycle) => sessionLifesycle = lifecycle;
        public override void SendMessage(string text, string clickAction = null, string hoverText = null) => Messages.Add(text);
        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation)
        {
            var parts = creation(new SocketDialogBuilder(this)).Build();
            Messages.Add(string.Concat(parts.Select(p => p.text)));
            Clicks.AddRange(parts.Select(p => p.onClick).Where(c => c?.StartsWith("/cofl") == true));
        }
        public override Task<string> GetPlayerUuid(string name, bool blockError = false) => Task.FromResult("uuid");

        public override T GetService<T>()
        {
            if (typeof(T) == typeof(SettingsService))
                return (T)(object)settings;
            if (typeof(T) == typeof(ConfigStatsService))
                return (T)RuntimeHelpers.GetUninitializedObject(typeof(ConfigStatsService));
            if (typeof(T) == typeof(McAccountService))
                return (T)(object)accounts.Object;
            return Mock.Of<T>();
        }
    }
}

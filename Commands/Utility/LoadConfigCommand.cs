using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Services;
using Newtonsoft.Json;

namespace Coflnet.Sky.Commands.MC;

public class LoadConfigCommand : ArgumentsCommand
{
    protected override string Usage => "<ownerId> <configName>";

    protected override Task Execute(IMinecraftSocket socket, Arguments args) => Load(socket, args["ownerId"], args["configName"]);

    /// <param name="isUpdate">Keep what the user changed in the loaded config instead of resetting to the config</param>
    /// <param name="skipSettings">Only update the black- and whitelist</param>
    internal static async Task Load(IMinecraftSocket socket, string owner, string name, bool isUpdate = false, bool skipSettings = false)
    {
        var ownerName = owner;
        using var ownedConfigs = await SelfUpdatingValue<OwnedConfigs>.Create(socket.UserId, "owned_configs", () => new());
        if (!int.TryParse(owner, out _))
            owner = await GetUserIdFromMcName(socket, owner);
        var inOwnerShip = GetOwnership(owner, name, ownedConfigs);
        if (inOwnerShip?.PurchaseTransactionId > 0
            && (ownedConfigs.Value.RevertedPurchaseIds.Contains(
                    inOwnerShip.PurchaseTransactionId)
                || BuyConfigCommand.IsReverted(
                    await BuyConfigCommand.GetTransactions(socket),
                    inOwnerShip.PurchaseTransactionId)))
        {
            var storage = socket.GetService<SettingsService>();
            await using var ownedLock = await OwnedConfigLock.Acquire(
                storage, socket.UserId);
            using var latest = await SelfUpdatingValue<OwnedConfigs>.Create(
                socket.UserId, "owned_configs", () => new());
            var revoked = latest.Value.Configs.Where(config =>
                config.PurchaseTransactionId
                    == inOwnerShip.PurchaseTransactionId).ToList();
            foreach (var config in revoked)
                config.RevokedAtUtc ??= System.DateTime.UtcNow;
            latest.Value.RevertedPurchaseIds.Add(
                inOwnerShip.PurchaseTransactionId);
            await latest.Update();
            if (!revoked.Any(revokedConfig => latest.Value.Configs.Any(active =>
                    active.RevokedAtUtc == null
                    && active.OwnerId == revokedConfig.OwnerId
                    && active.Name.Equals(revokedConfig.Name,
                        System.StringComparison.OrdinalIgnoreCase))))
                await ConfigsCommand.Unloadconfig(socket);
            socket.SendMessage(
                "This purchase was reverted, so the Expert Config is no longer available.");
            return;
        }
        var published = await GetConfig(owner, name);
        if (inOwnerShip == default)
        {
            socket.Dialog(db => db.CoflCommand<BuyConfigCommand>(
                published.Price == 0
                    ? $"Add this free config first. {McColorCodes.GOLD}[review and add]"
                    : $"You don't own this config. {McColorCodes.GOLD}[buy it]",
                $"{ownerName} {name}",
                "Review the Config licence and managed-update terms before using this config"));
            return;
        }
        var settingsService = socket.GetService<SettingsService>();
        var settings = BuyConfigCommand.HasManagedUpdates(inOwnerShip)
            ? published
            : await SellConfigCommand.GetArchived(
                settingsService, inOwnerShip.OwnerId,
                inOwnerShip.Name, inOwnerShip.Version)
                ?? throw new CoflnetException(
                    "config_archive_missing",
                    "Your supplied Config version is temporarily unavailable. Contact support.");
        if (settings?.Settings == null)
        {
            socket.Dialog(db => db.MsgLine("The config is invalid (completely empty), please contact the creator.")
                .MsgLine($"{McColorCodes.DARK_GRAY}Debug info: {owner} {name}"));
            return;
        }
        if (socket.sessionLifesycle.AccountSettings.Value == null)
        {
            throw new CoflnetException("missing_account_settings", "Account settings not loaded, please try reconnecting");
        }
        var configId = settings.Settings.BasedConfig;
        var hasBaseConfig = !string.IsNullOrWhiteSpace(configId)
            && configId.Contains(':');
        using var baseConfig = hasBaseConfig
            ? await GetContainer(socket, configId)
            : null;
        OwnedConfigs.OwnedConfig baseOwnership = null;
        if (hasBaseConfig && baseConfig?.Value == null)
        {
            socket.Dialog(db => db.MsgLine($"The configured base config doesn't exist, ask the creator to correct it."));
            return;
        }
        if (hasBaseConfig)
        {
            baseOwnership = GetOwnership(
                baseConfig.Value.OwnerId, baseConfig.Value.Name, ownedConfigs);
            if (baseOwnership == default)
            {
                socket.Dialog(db => db.MsgLine($"You aren't in procession of the base config ({baseConfig.Value.Name}) your config `{name}` is based on .")
                    .CoflCommand<BuyConfigCommand>($"[click to buy]", $"{baseConfig.Value.OwnerId} {baseConfig.Value.Name}", "Buy the base config to use this config\nLoad it afterwards"));
                return;
            }
        }

        if (BuyConfigCommand.HasManagedUpdates(inOwnerShip))
            await SellConfigCommand.EnsureArchived(settingsService, settings);
        var loadedBase = baseConfig?.Value;
        if (hasBaseConfig && !BuyConfigCommand.HasManagedUpdates(baseOwnership))
            loadedBase = await SellConfigCommand.GetArchived(
                settingsService, baseOwnership.OwnerId,
                baseOwnership.Name, baseOwnership.Version)
                ?? throw new CoflnetException(
                    "config_archive_missing",
                    "Your supplied base Config version is temporarily unavailable. Contact support.");
        else if (loadedBase != null)
            await SellConfigCommand.EnsureArchived(settingsService, loadedBase);
        var account = socket.sessionLifesycle.AccountSettings.Value;
        if (isUpdate && settings.Version <= account.LoadedConfig.Version && (loadedBase?.Version ?? 0) <= account.BaseConfigVersion)
        {
            socket.SendMessage("Config is up to date.");
            return;
        }
        var combinedSettings = BuildManagedSettings(
            settings, loadedBase, socket.UserId);
        var previousSettings = isUpdate ? await GetLoadedSettings(socket) : null;
        if (isUpdate && previousSettings == null)
        {
            // the stored versions stay as they are, so the update is offered again on the next connect
            socket.Dialog(db => db.MsgLine($"Can't tell your own changes apart from the config §6{settings.Name}§7, so it was not updated and your settings were kept.")
                .CoflCommand<LoadConfigCommand>($"{McColorCodes.GOLD}[click to load the new version]", $"{owner} {name}",
                    "Replaces your current settings with the config\nLater updates will keep your changes"));
            return;
        }
        if (!isUpdate)
            FlipFilter.CopyRelevantToNew(
                combinedSettings, socket.sessionLifesycle.FlipSettings);
        else
        {
            // changes the current instance, a new one would be treated as an import and unload the config
            combinedSettings = SettingsDiffer.MergeKeepingUserChanges(
                socket.sessionLifesycle.FlipSettings, previousSettings,
                combinedSettings, skipSettings);
            combinedSettings.LastChanged = "config from seller";
        }

        inOwnerShip.ChangeNotes = settings.ChangeNotes;
        inOwnerShip.Version = settings.Version;
        if (baseOwnership != null)
        {
            baseOwnership.Version = loadedBase.Version;
            // backup, refund and the next update find the base by this name
            if (!int.TryParse(configId.Split(':')[0], out _))
                baseOwnership.OwnerName = configId.Split(':')[0];
        }
        await ownedConfigs.Update();
        await socket.sessionLifesycle.SaveFlipSettings(combinedSettings);
        var baseVersion = loadedBase?.Version ?? 0;
        await UpdateConfig(socket, inOwnerShip, baseVersion);
        socket.Dialog(db => db.MsgLine($"§6{settings.Name} §7v{settings.Version} §6loaded{(isUpdate ? ", your own changes were kept" : "")}"));
        await socket.sessionLifesycle.FilterState.SubToConfigChanges();
        if (hasBaseConfig)
            socket.Dialog(db => db.MsgLine($"also §6{loadedBase.Name} §7v{loadedBase.Version} §6loaded (BaseConfig)"));

    }

    /// <summary>What the loaded config version supplied, null when that version is not archived</summary>
    private static async Task<FlipSettings> GetLoadedSettings(IMinecraftSocket socket)
    {
        var account = socket.sessionLifesycle.AccountSettings.Value;
        try
        {
            var loaded = await ExpertConfigRefundService.GetLoadedManagedSettings(
                socket.GetService<SettingsService>(), socket.UserId, account);
            // without its base all base entries would look like they were added by the user
            var baseMissing = account.BaseConfigVersion > 0 && loaded.BaseAccess == null;
            return baseMissing ? null : loaded.Settings;
        }
        catch (System.InvalidOperationException)
        {
            return null;
        }
    }

    internal static FlipSettings BuildManagedSettings(
        ConfigContainer config,
        ConfigContainer baseConfig,
        string userId)
    {
        var managed = Clone(config.Settings);
        managed.BlockExport = config.OwnerId != userId;
        if (baseConfig != null)
        {
            CopyIfFlagged(baseConfig.Settings.BlackList, managed.BlackList);
            CopyIfFlagged(baseConfig.Settings.WhiteList, managed.WhiteList);
        }
        // removes the KeepOnImport marker, also from entries of the base
        FlipFilter.CopyRelevantToNew(managed, new FlipSettings());
        return managed;

        static void CopyIfFlagged(
            List<ListEntry> oldList,
            List<ListEntry> newList)
        {
            var loadConfigLookup = newList.ToLookup(GetFilterKey);
            newList.RemoveAll(item => item.Tags?.Contains("from BaseConfig") == true);
            foreach (var filter in oldList.Where(filter =>
                !loadConfigLookup.Contains(GetFilterKey(filter))))
            {
                var copy = Clone(filter);
                copy.Tags ??= new List<string>();
                copy.Tags.Add("from BaseConfig");
                newList.Add(copy);
            }

            static string GetFilterKey(ListEntry e)
            {
                string[] ignore = [
                    StringName<KeepOnImportDetailedFlipFilter>(),
                    StringName<MinProfitDetailedFlipFilter>(),
                    StringName<ProfitPercentageDetailedFlipFilter>(),
                    StringName<EstProfitPerHourDetailedFlipFilter>(),
                    StringName<ProfitDetailedFlipFilter>(),
                    StringName<MinProfitPercentageDetailedFlipFilter>()];
                var relevantFilters = e.filter?.Where(f => ignore.All(v => !f.Key.Equals(v, System.StringComparison.OrdinalIgnoreCase)));
                return e.ItemTag + string.Join(',', e.Tags ?? []) + string.Join(',', relevantFilters?.Select(f => $"{f.Key}={f.Value}") ?? []);
            }
            static string StringName<T>() where T : DetailedFlipFilter
            {
                return CamelCaseNameDictionary<DetailedFlipFilter>.GetCleardName<T>();
            }
        }
    }

    private static T Clone<T>(T value) =>
        JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(value));

    private static async Task UpdateConfig(
        IMinecraftSocket socket,
        OwnedConfigs.OwnedConfig inOwnerShip,
        int baseVersion)
    {
        socket.sessionLifesycle.AccountSettings.Value.LoadedConfig = inOwnerShip;
        socket.sessionLifesycle.AccountSettings.Value.BaseConfigVersion =
            baseVersion;
        await socket.sessionLifesycle.AccountSettings.Update();
    }

    private static async Task<ConfigContainer> GetConfig(string owner, string name)
    {
        var key = SellConfigCommand.GetKeyFromname(name);
        using var toLoad = await SelfUpdatingValue<ConfigContainer>.Create(owner, key, () => null);
        if (toLoad.Value == null)
        {
            throw new CoflnetException("not_found", "The config doesn't exist.");
        }
        var settings = toLoad.Value;
        return settings;
    }

    private static OwnedConfigs.OwnedConfig GetOwnership(string owner, string name, SelfUpdatingValue<OwnedConfigs> ownedConfigs)
    {
        return ownedConfigs.Value.Configs.FirstOrDefault(c =>
                c.Name.Equals(name, System.StringComparison.InvariantCultureIgnoreCase)
                && c.OwnerId == owner
                && c.RevokedAtUtc == null);
    }

    public static async Task<SelfUpdatingValue<ConfigContainer>> GetContainer(IMinecraftSocket socket, string configId)
    {
        var parts = configId.Split(':');
        if (parts.Length != 2)
        {
            socket.Dialog(db => db.MsgLine("The config base config is invalid, ask the creator to correct it."));
            return await SelfUpdatingValue<ConfigContainer>.CreateNoUpdate(() => null);
        }
        var userId = await GetUserIdFromMcName(socket, parts[0]);
        var baseKey = SellConfigCommand.GetKeyFromname(parts[1]);
        if (socket.SessionInfo.IsDebug)
        {
            socket.Dialog(db => db.MsgLine($"Debug: {userId} {baseKey} from {parts[1]}"));
        }
        return await SelfUpdatingValue<ConfigContainer>.Create(userId.ToString(), baseKey, () => null);
    }
}

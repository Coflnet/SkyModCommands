using System;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Services;

namespace Coflnet.Sky.Commands.MC;

[CommandDescription(
    "Updates the current config to the latest version",
    "This command applies all changes from the config seller",
    "This is done by checking what the seller changed and applying",
    " those changes. This keeps any changes you made in tact.",
    "You can skip settings by using /cl updateconfig skipSettings=true")]
public class UpdateCurrentConfigCommand : ArgumentsCommand
{
    protected override string Usage => "[skipSettings=false]";
    public override bool IsPublic => true;

    protected override async Task Execute(IMinecraftSocket socket, Arguments args)
    {
        var skipSettings = args["skipSettings"] is "true" or "skipSettings=true";
        var loadedConfigMetadata = socket.sessionLifesycle.AccountSettings.Value.LoadedConfig;
        if (loadedConfigMetadata == null)
        {
            socket.SendMessage("No config loaded, aborting.");
            return;
        }
        var currentAccess = (await OwnConfigsCommand.GetOwnConfigs(socket)).FirstOrDefault(
            config => config.OwnerId == loadedConfigMetadata.OwnerId
                && config.Name.Equals(loadedConfigMetadata.Name,
                    StringComparison.OrdinalIgnoreCase));
        if (currentAccess == null)
        {
            await ConfigsCommand.Unloadconfig(socket);
            socket.SendMessage(
                "Your Config entitlement was removed, so it was unloaded.");
            return;
        }
        loadedConfigMetadata.AccessUntilUtc = currentAccess.AccessUntilUtc;
        if (!BuyConfigCommand.HasManagedUpdates(currentAccess))
        {
            socket.SendMessage(
                "Your managed update period ended; your licence to the supplied Config version remains.");
            return;
        }
        await LoadConfigCommand.Load(socket, loadedConfigMetadata.OwnerId, loadedConfigMetadata.Name, isUpdate: true, skipSettings);
    }
}

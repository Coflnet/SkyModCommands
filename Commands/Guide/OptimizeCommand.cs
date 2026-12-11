using System.Threading.Tasks;
using Coflnet.Sky.ModCommands.Services;

namespace Coflnet.Sky.Commands.MC;

[CommandDescription("Shows what to do next for profit (prem+)",
    "/cofl op - the whole plan: checklist, active task, investments, scans and hidden entries, also turns the HUD display on (off with /cofl op off)",
    "/cofl op focus <kind> <id> - do this first, unpin to go back",
    "/cofl op steps [<kind> <id>] - show the current or selected recommendation's steps and tools in chat",
    "/cofl op skip|snooze|more <kind> <id> [duration] - hide something for a while or open more choices",
    "/cofl op buy <ITEM_TAG> <RARITY> - open the cheapest auction of that item, the next cheapest when it is gone",
    "/cofl op disable|enable <kind> - never suggest a kind / suggest it again",
    "/cofl op derpy minion_collect - hide minion collecting until Derpy takes office, except minions that would overflow before",
    "/cofl op settings|on|off|goals|advisor - hidden entries and the HUD display")]
public class OptimizeCommand : McCommand
{
    public override bool IsPublic => true;

    public override async Task Execute(MinecraftSocket socket, string arguments)
    {
        if (!await socket.ReguirePremPlus())
            return;
        if (!GuideGate.IsVerified(socket))
        {
            socket.SendMessage(new ChatPart(COFLNET + "§cThe advisor needs a verified Minecraft account, it reads your game state. Click to verify.",
                "/cofl verify", "Verify your Minecraft account"));
            return;
        }
        var parsed = OptimizeArguments.Parse(Convert<string>(arguments));
        await new OptimizeActions(socket).Run(parsed);
    }
}

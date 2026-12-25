using System;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.ModCommands.Dialogs;

namespace Coflnet.Sky.ModCommands.Tutorials;

/// <summary>
/// Shows one random tip 5 minutes after connecting, tips the user marked as understood stay hidden
/// </summary>
public class SessionTip(IMinecraftSocket socket)
{
    private readonly Func<Task>[] tips =
    [
        socket.TriggerTutorial<SettingsTip>,
        socket.TriggerTutorial<TaskTip>,
        socket.TriggerTutorial<FeedbackTip>,
        socket.TriggerTutorial<CommandsTip>
    ];

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    /// <summary>Returns a number in [0, given count)</summary>
    internal Func<int, int> Roll { get; init; } = Random.Shared.Next;

    public async Task Run(CancellationToken sessionToken)
    {
        try
        {
            await Delay(TimeSpan.FromMinutes(5), sessionToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // disconnected before the tip was due
        }
        await tips[Roll(tips.Length)]().ConfigureAwait(false);
    }
}

public class SettingsTip : TutorialBase
{
    public override void Trigger(DialogBuilder builder, IMinecraftSocket socket)
    {
        builder.MsgLine($"{McColorCodes.YELLOW}You can change your settings ingame with {McColorCodes.AQUA}/cofl set", "/cofl set",
            "Click to list all settings\nClick on the options next to a setting to change it");
    }
}

public class TaskTip : TutorialBase
{
    public override void Trigger(DialogBuilder builder, IMinecraftSocket socket)
    {
        builder.MsgLine($"{McColorCodes.YELLOW}Not sure what to do next? {McColorCodes.AQUA}/cofl task{McColorCodes.YELLOW} lists profitable tasks based on your progress", "/cofl task",
            $"Click to list them\nYou can also search, e.g. {McColorCodes.AQUA}/cofl task mining");
    }
}

public class FeedbackTip : TutorialBase
{
    public override void Trigger(DialogBuilder builder, IMinecraftSocket socket)
    {
        builder.MsgLine($"{McColorCodes.YELLOW}Found a bug or have an idea for the mod? Please tell us on discord", "https://discord.gg/wvKXfTgCfb",
            $"Click to open discord\nFor bugs please add the id you get from {McColorCodes.AQUA}/cofl report <what happened>");
    }
}

public class CommandsTip : TutorialBase
{
    public override void Trigger(DialogBuilder builder, IMinecraftSocket socket)
    {
        builder.MsgLine($"{McColorCodes.YELLOW}You can list all commands with {McColorCodes.AQUA}/cofl help commands", "/cofl help commands",
            "Click to list them\nHover over a command to see how to use it");
    }
}

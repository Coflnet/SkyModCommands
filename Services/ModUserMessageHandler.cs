using System;
using System.Linq;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Newtonsoft.Json.Linq;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>Applies messages SkyApi pushes over <see cref="ModUserChannel"/> to a live mod session.</summary>
public static class ModUserMessageHandler
{
    public const int MaxCommandLength = 120;

    /// <summary>Returns false when the subscription should be dropped (socket closed).</summary>
    internal static bool HandleUserMessage(IMinecraftSocket socket, ModUserChannel.UserMessage msg)
    {
        if (socket.IsClosed)
            return false;
        try
        {
            if (!IsForThisAccount(msg.MinecraftUuid, socket.SessionInfo?.McUuid))
                return true;
            switch (msg.Kind)
            {
                case ModUserChannel.ExecuteKind:
                    if (!string.IsNullOrWhiteSpace(msg.Command) && msg.Command.Length <= MaxCommandLength)
                        socket.ExecuteCommand(msg.Command);
                    break;
                case ModUserChannel.DisplayKind:
                    if (!BazaarOrderDisplay.Supports(socket) || msg.Display == null)
                        break;
                    ForwardDisplay(socket, msg.Display);
                    break;
                case "lowballFeedback":
                    LowballFeedback.TryPrompt(socket, msg.MinecraftUuid, msg.Display, DateTime.UtcNow);
                    break;
                case ModUserChannel.FocusChangedKind:
                    if (msg.Revision != null)
                        GuideSession.OnFocusChanged(socket, msg.Revision.Value);
                    break;
                case ModUserChannel.ExpectKind:
                    if (!string.IsNullOrWhiteSpace(msg.Command))
                        socket.Send(Response.Create("expectCommand", new { command = msg.Command, ttl = msg.Ttl ?? 60 }));
                    break;
            }
        }
        catch (Exception e)
        {
            Console.WriteLine($"failed to handle user message {msg?.Kind}: {e}");
        }
        return true;
    }

    /// <summary>
    /// No target, or the session's Minecraft account. Compared as uuids when both parse (SkyUserState sends 32 hex
    /// digits, sessions may hold the dashed form), else as text.
    /// </summary>
    internal static bool IsForThisAccount(string target, string sessionUuid)
    {
        if (string.IsNullOrEmpty(target))
            return true;
        if (Guid.TryParse(target, out var targetId) && Guid.TryParse(sessionUuid, out var sessionId))
            return targetId == sessionId;
        return string.Equals(target, sessionUuid, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Slot 3 belongs to the <see cref="GuideSlot"/>, which decides between goals and advisor; other slots go straight to the mod.</summary>
    private static void ForwardDisplay(IMinecraftSocket socket, JObject display)
    {
        if (display.Value<int?>("id") == GuideDisplayRenderer.DisplayId)
        {
            GuideSession.OnGoalDisplay(socket, display);
            return;
        }
        socket.Send(Response.Create("infoDisplay", display.ToObject<InfoDisplay>()));
    }
}

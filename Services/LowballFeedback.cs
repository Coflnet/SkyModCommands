using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Coflnet.Sky.Commands.MC;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace Coflnet.Sky.ModCommands.Services;

internal sealed class LowballFeedback
{
    private static readonly (string Reason, string Label)[] Options =
    [
        ("negotiation", "Negotiated"),
        ("modifiers", "Modifiers / rarity"),
        ("market", "Market"),
        ("margin", "Resale margin"),
        ("other", "Other"),
        ("skip", "Skip")
    ];

    private readonly HashSet<string> shown = new(StringComparer.Ordinal);
    private (string Snapshot, Guid Buyer)? active;
    private DateTime expiresAt;

    private static bool CanUse(IMinecraftSocket socket) => !socket.IsClosed && socket.SessionInfo?.VerifiedMc == true
        && socket.sessionLifesycle?.PrivacySettings?.Value is
            { DisableTradeStoring: false, CollectInventory: true, CollectChat: true };

    internal static void TryPrompt(IMinecraftSocket socket, string target, JObject display, DateTime now)
    {
        if (!CanUse(socket) || !Guid.TryParse(target, out var buyer)
            || !Guid.TryParse(socket.SessionInfo.McUuid, out var player) || player != buyer
            || display?["snapshot"] is not JValue { Value: string snapshot }
            || snapshot.Length != 24 || !snapshot.All(char.IsAsciiHexDigitUpper)
            || display["item"] is not JValue { Value: string item } || string.IsNullOrWhiteSpace(item)
            || display["recommendedCoins"]?.Type != JTokenType.Integer || display["paidCoins"]?.Type != JTokenType.Integer)
            return;

        var recommended = display.Value<long>("recommendedCoins");
        var paid = display.Value<long>("paidCoins");
        if (recommended <= 0 || paid <= 0)
            return;

        var state = LazyInitializer.EnsureInitialized(ref socket.SessionInfo.LowballFeedback, () => new LowballFeedback());
        lock (state.shown)
        {
            if (now < state.expiresAt || !state.shown.Add(snapshot))
                return;
            state.active = (snapshot, buyer);
            state.expiresAt = now.AddMinutes(10);
        }

        socket.Dialog(db => db
            .MsgLine($"§7Optional feedback for §f{item}")
            .MsgLine($"§7You paid §f{socket.FormatPrice(paid)}§7. We suggested §f{socket.FormatPrice(recommended)}§7. Why did you pay {(paid > recommended ? "more" : "less")}?")
            .ForEach(Options, (row, option, index) =>
            {
                if (index == 3)
                    row.LineBreak();
                row.CoflCommandButton<LowballCommand>(option.Label, $"feedback {snapshot} {option.Reason}").Msg(" ");
            }));
    }

    internal static bool TryAnswer(IMinecraftSocket socket, string snapshot, string reason, DateTime now)
    {
        if (!CanUse(socket) || socket.SessionInfo.LowballFeedback is not { } state
            || !Guid.TryParse(socket.SessionInfo.McUuid, out var buyer)
            || !Options.Any(option => option.Reason == reason))
            return false;

        lock (state.shown)
        {
            if (state.active != (snapshot, buyer) || now >= state.expiresAt)
                return false;
            state.active = null;
        }

        if (reason != "skip")
        {
            socket.GetService<ILogger<LowballCommand>>().LogInformation("LowballFeedback {Snapshot} {Reason}", snapshot, reason);
            socket.Dialog(db => db.MsgLine("§aThanks for the lowball feedback."));
        }
        return true;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.ModCommands.Dialogs;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Services;

public class LowballFeedbackTests
{
    private const string Player = "0123456789abcdef0123456789abcdef";
    private const string Snapshot = "3105D7A8E2C2ABC7EA5B8923";
    private const string OtherSnapshot = "1123456789ABCDEF01234567";
    private static readonly DateTime Now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task The_prompt_offers_fixed_choices_and_the_lowball_command_records_one()
    {
        var socket = new CaptureSocket { SessionInfo = { McUuid = "01234567-89AB-CDEF-0123-456789ABCDEF" } };
        var message = ModUserChannel.Deserialize(
            """{"kind":"lowballFeedback","minecraftUuid":"0123456789abcdef0123456789abcdef","display":{"snapshot":"3105D7A8E2C2ABC7EA5B8923","recommendedCoins":1000,"paidCoins":950,"item":"Shadow Fury"}}""");
        ModUserMessageHandler.HandleUserMessage(socket, message);

        var options = socket.Dialogs.Single().Where(part => part.onClick != null).Select(part => part.onClick);
        var commandPrefix = $"/cofl lowball feedback {Snapshot} ";
        Assert.That(options, Is.EqualTo(new[] { "negotiation", "modifiers", "market", "margin", "other", "skip" }
            .Select(reason => commandPrefix + reason)));
        Assert.That(string.Concat(socket.Dialogs.Single().Select(part => part.text)), Does.Contain("Shadow Fury"));

        var command = MinecraftSocket.Commands["lowball"];
        await command.Execute(socket, $"\"feedback {OtherSnapshot} market\"");
        await command.Execute(socket, $"\"feedback {Snapshot} forged\"");
        Assert.That(socket.Logger.Invocations, Is.Empty);

        await command.Execute(socket, $"\"feedback {Snapshot} market\"");
        await command.Execute(socket, $"\"feedback {Snapshot} other\"");

        var log = socket.Logger.Invocations.Single();
        Assert.That(log.Arguments[0], Is.EqualTo(LogLevel.Information));
        var fields = ((IEnumerable<KeyValuePair<string, object>>)log.Arguments[2]).ToDictionary();
        Assert.That(fields, Is.EqualTo(new Dictionary<string, object>
        {
            ["Snapshot"] = Snapshot,
            ["Reason"] = "market",
            ["{OriginalFormat}"] = "LowballFeedback {Snapshot} {Reason}"
        }));
    }

    [TestCase(null, true)]
    [TestCase("1123456789abcdef0123456789abcdef", true)]
    [TestCase(Player, false)]
    public void The_handler_requires_a_target_matching_a_verified_player(string target, bool verified)
    {
        var socket = new CaptureSocket();
        socket.SessionInfo.VerifiedMc = verified;
        var message = Message();
        message.MinecraftUuid = target;

        ModUserMessageHandler.HandleUserMessage(socket, message);

        Assert.That(socket.Dialogs, Is.Empty);
    }

    [Test]
    public void Disabled_trade_tracking_blocks_prompts_and_responses()
    {
        var socket = new CaptureSocket();
        var privacy = socket.sessionLifesycle.PrivacySettings.Value;
        Show(socket, Now);
        privacy.DisableTradeStoring = true;

        Assert.That(LowballFeedback.TryAnswer(socket, Snapshot, "market", Now), Is.False);
        Show(socket, Now.AddMinutes(11), OtherSnapshot);
        Assert.That(socket.Dialogs, Has.Count.EqualTo(1));
        Assert.That(socket.Logger.Invocations, Is.Empty);
    }

    [Test]
    public void A_prompt_can_be_answered_only_by_its_live_session_and_player_and_expires()
    {
        var socket = new CaptureSocket();
        Show(socket, Now);
        var otherSession = new CaptureSocket();
        Assert.That(LowballFeedback.TryAnswer(otherSession, Snapshot, "market", Now), Is.False);

        socket.SessionInfo.McUuid = Guid.NewGuid().ToString();
        Assert.That(LowballFeedback.TryAnswer(socket, Snapshot, "market", Now), Is.False);
        socket.SessionInfo.McUuid = Player;
        Assert.That(LowballFeedback.TryAnswer(socket, Snapshot, "market", Now.AddMinutes(10)), Is.False);
        Assert.That(socket.Logger.Invocations, Is.Empty);
    }

    [Test]
    public void Skip_dismisses_the_prompt_and_the_cooldown_and_replay_protection_still_apply()
    {
        var socket = new CaptureSocket();
        Show(socket, Now);
        Assert.That(LowballFeedback.TryAnswer(socket, Snapshot, "skip", Now), Is.True);
        Assert.That(LowballFeedback.TryAnswer(socket, Snapshot, "market", Now), Is.False);
        Show(socket, Now.AddMinutes(9), OtherSnapshot);
        Show(socket, Now.AddMinutes(10));
        Assert.That(socket.Dialogs, Has.Count.EqualTo(1));

        Show(socket, Now.AddMinutes(10), OtherSnapshot);
        Show(socket, Now.AddMinutes(20));
        Assert.That(socket.Dialogs, Has.Count.EqualTo(2));
        Assert.That(socket.Logger.Invocations, Is.Empty);
    }

    private static ModUserChannel.UserMessage Message(string snapshot = Snapshot) => new()
    {
        Kind = "lowballFeedback",
        MinecraftUuid = Player,
        Display = new JObject
        {
            ["snapshot"] = snapshot,
            ["item"] = "Shadow Fury",
            ["recommendedCoins"] = 100_000_000L,
            ["paidCoins"] = 95_000_000L
        }
    };

    private static void Show(CaptureSocket socket, DateTime time, string snapshot = Snapshot)
    {
        var message = Message(snapshot);
        LowballFeedback.TryPrompt(socket, message.MinecraftUuid, message.Display, time);
    }

    private class CaptureSocket : MinecraftSocket
    {
        internal readonly Mock<ILogger<LowballCommand>> Logger = new();
        internal readonly List<ChatPart[]> Dialogs = new();

        public CaptureSocket()
        {
            SessionInfo.McUuid = Player;
            SessionInfo.VerifiedMc = true;
            SetPrivacy(PrivacySettings.Default);
        }

        internal void SetPrivacy(PrivacySettings privacy)
        {
            sessionLifesycle = new ModSessionLifesycle(this)
            {
                PrivacySettings = SelfUpdatingValue<PrivacySettings>.CreateNoUpdate(privacy)
            };
        }

        public override bool IsClosed => false;

        public override T GetService<T>() => Logger.Object as T ?? Mock.Of<T>();

        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation)
            => Dialogs.Add(creation(new SocketDialogBuilder(this)).Build());
    }
}

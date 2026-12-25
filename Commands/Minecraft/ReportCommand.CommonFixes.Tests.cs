using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using WebSocketSharp.Net.WebSockets;
using WebSocketSharp.Server;

namespace Coflnet.Sky.Commands.MC;

public class ReportCommandCommonFixesTests
{
    [TestCase("\"I get NO flips\"", "/cofl blocked")]
    [TestCase("\"I don\\u0027t see flips\"", "/cofl blocked")] // older mods escape the apostrophe
    [TestCase("\"flips are not showing up\"", "/cofl blocked")]
    [TestCase("\"Flips come in too late\"", "/cofl delay")]
    [TestCase("\"premium not active\"", "/cofl licenses list")]
    [TestCase("\"cant log in\"", "/cofl verify")]
    [TestCase("\"Verification does nothing\"", "/cofl verify")]
    [TestCase("\"price paid is missing\"", "/cofl lore")]
    [TestCase("\"all my settings are gone\"", "/cofl backup list")]
    [TestCase("\"the median of this item is wrong\"", null)]
    [TestCase("\"being manipulated\"", null)] // sent by OverpricedDialog and contains late
    [TestCase("\"Chat report for player: no flips\"", null)]
    [TestCase(null, null)]
    public void FindsCommonFix(string report, string expectedCommand)
    {
        Assert.That(ReportCommand.FindCommonFix(report).Command, Is.EqualTo(expectedCommand));
    }

    [Test]
    public void IgnoresItemDescriptionAddedByTheMod()
    {
        var report = "\"wrong price\\nUnreadable sell price" + new string('.', 150) + "after a short delay\"";
        Assert.That(ReportCommand.FindCommonFix(report).Command, Is.Null);
    }

    [Test]
    public async Task SuggestsCommonFixInAdditionToTheReport()
    {
        var socket = new ReportSocket();

        await new ReportCommand().Execute(socket, "\"I get no flips\"");

        Assert.That(socket.Chat, Has.One.Contains("Thanks for your report"));
        Assert.That(socket.Chat, Has.One.EndsWith("click:/cofl blocked"));
        Assert.That(socket.Chat, Has.One.Contains("bug-report channel on discord"));
    }

    private sealed class ReportSocket : MinecraftSocket
    {
        public List<string> Chat { get; } = new();

        public ReportSocket()
        {
            sessionLifesycle = new ModSessionLifesycle(this) { TierManager = Mock.Of<IAccountTierManager>() };
            // the report contains the ip of the user
            var headers = new NameValueCollection { { "CF-Connecting-IP", "192.0.2.1" } };
            typeof(WebSocketBehavior).GetField("_context", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(this, Mock.Of<WebSocketContext>(c => c.Headers == headers));
        }

        public override Activity CreateActivity(string name, Activity parent = null) => new(name);
        public override void Send(Response response) { }
        public override void SendMessage(string text, string clickAction = null, string hoverText = null)
            => Chat.Add($"{text} click:{clickAction}");
        public override bool SendMessage(params ChatPart[] parts)
        {
            Chat.AddRange(parts.Select(p => $"{p.text} click:{p.onClick}"));
            return true;
        }
        public override T GetService<T>() => Mock.Of<T>();
    }
}

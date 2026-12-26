using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using WebSocketSharp.Net.WebSockets;
using WebSocketSharp.Server;

namespace Coflnet.Sky.Commands.MC.Tasks;

/// <summary>
/// Regression coverage for the player id TaskCommand/TaskDetailsCommand send to SkyPlayerState's
/// task endpoints. SkyPlayerState's player state (skills, HOTM, purse, claimed task) is keyed by
/// Minecraft NAME, not uuid (see SkyPlayerState.Services.Tasks.TaskExecutionService); these two
/// commands used to send socket.SessionInfo.McUuid, which silently returned results built from an
/// empty state instead of throwing, so the bug only showed up as "wrong/missing numbers" in game.
/// </summary>
public class TaskCommandSessionIdTests
{
    private const string PlayerName = "Ekwav";
    private const string PlayerUuid = "11112222333344445555666677778888";

    private sealed class TestSocket : MinecraftSocket
    {
        private readonly Dictionary<Type, object> services = new();
        public override bool IsClosed => false;
        public void AddService<T>(T service) where T : class => services[typeof(T)] = service;
        public override T GetService<T>() => services.TryGetValue(typeof(T), out var service) ? (T)service : Mock.Of<T>();
        // Rendering the actual dialog needs no infra for this test - only which id was requested does.
        public override void Dialog(Func<ModCommands.Dialogs.SocketDialogBuilder, ModCommands.Dialogs.DialogBuilder> creation) { }
        public override void SendMessage(string text, string clickAction = null, string hoverText = null) { }
        public override void Send(Response response) { }

        public List<Activity> Spans { get; } = new();
        public override Activity CreateActivity(string name, Activity parent = null)
        {
            var span = new Activity(name);
            Spans.Add(span);
            return span;
        }

        // a report also contains the client ip and the tier sessions, both need a started session
        public void StartSession()
        {
            var headers = new NameValueCollection { { "CF-Connecting-IP", "192.0.2.1" } };
            typeof(WebSocketBehavior).GetField("_context", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(this, Mock.Of<WebSocketContext>(c => c.Headers == headers));
            sessionLifesycle = new ModSessionLifesycle(this) { TierManager = Mock.Of<IAccountTierManager>() };
        }
    }

    private static (TestSocket socket, Mock<ITaskApi> taskApi) MakeSocket()
    {
        var socket = new TestSocket();
        socket.SessionInfo.McName = PlayerName;
        socket.SessionInfo.McUuid = PlayerUuid;
        socket.SessionInfo.VerifiedMc = true;
        socket.AddService(new PlayerDataAccess(Mock.Of<McConnect.Api.IConnectApi>()));
        var claims = new Mock<IMethodClaims>();
        claims.Setup(c => c.Owners()).ReturnsAsync(new Dictionary<string, string> { ["Reserved"] = "other" });
        socket.AddService(claims.Object);
        var taskApi = new Mock<ITaskApi>();
        socket.AddService(new TaskService(taskApi.Object, NullLogger<TaskService>.Instance));
        return (socket, taskApi);
    }

    [Test]
    public async Task TaskCommand_GetElements_RequestsResultsByName_NotUuid()
    {
        var (socket, taskApi) = MakeSocket();
        taskApi.Setup(a => a.TaskPlayerIdResultsGetAsync(PlayerName, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<TaskResult> { new() { Name = "Forge", ProfitPerHour = 1000 }, new() { Name = "Reserved", ProfitPerHour = 5000 } });

        var getElements = typeof(TaskCommand).GetMethod("GetElements", BindingFlags.NonPublic | BindingFlags.Instance);
        var results = await (Task<IEnumerable<TaskResult>>)getElements.Invoke(new TaskCommand(), new object[] { socket, "" });

        results.Should().ContainSingle().Which.Name.Should().Be("Forge");
        taskApi.Verify(a => a.TaskPlayerIdResultsGetAsync(PlayerName, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        taskApi.Verify(a => a.TaskPlayerIdResultsGetAsync(PlayerUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never,
            "player state is keyed by name, not uuid - sending the uuid used to silently return an empty state");
    }

    [Test]
    public async Task TaskDetailsCommand_Execute_RequestsResultByName_NotUuid()
    {
        var (socket, taskApi) = MakeSocket();
        taskApi.Setup(a => a.TaskPlayerIdResultsTaskNameGetAsync(PlayerName, "Forge", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TaskResult { Name = "Forge", ProfitPerHour = 1000 });

        await new TaskDetailsCommand().Execute(socket, "\"Forge\"");

        taskApi.Verify(a => a.TaskPlayerIdResultsTaskNameGetAsync(PlayerName, "Forge", It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        taskApi.Verify(a => a.TaskPlayerIdResultsTaskNameGetAsync(PlayerUuid, "Forge", It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never,
            "player state is keyed by name, not uuid - sending the uuid used to silently return an empty state");
    }

    [Test]
    public async Task TaskDetailsCommand_Execute_ShownResultIsAttachedToReports()
    {
        var (socket, taskApi) = MakeSocket();
        socket.StartSession();
        // like most real results longer than the 6000 characters a log entry has by default
        var breakdown = new MethodBreakdown { HowTo = new string('a', 7000), Source = "formula" };
        taskApi.Setup(a => a.TaskPlayerIdResultsTaskNameGetAsync(PlayerName, "Forge", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TaskResult { Name = "Forge", ProfitPerHour = 1000, Breakdown = breakdown });

        await new TaskDetailsCommand().Execute(socket, "\"Forge\"");
        await new ReportCommand().Execute(socket, "\"method Forge shows 1,000/h, expected 5,000\"");

        var span = socket.Spans.FirstOrDefault(s => s.OperationName == "lastTask");
        span.Should().NotBeNull();
        var logged = JObject.Parse((string)span.Events.Single().Tags.Single(t => t.Key == "message").Value);
        ((string)logged["name"]).Should().Be("Forge");
        ((int)logged["profitPerHour"]).Should().Be(1000);
        ((string)logged["breakdown"]["source"]).Should().Be("formula");
        JsonConvert.SerializeObject(socket.SessionInfo).Should().NotContain("Forge", "the session is logged with every error and sent to proxies");
    }
}

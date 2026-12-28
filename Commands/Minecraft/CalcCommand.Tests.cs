using System.Threading.Tasks;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class CalcCommandTests
{
    [TestCase("2 + 3 * (4 - 1)", "11")]
    [TestCase("1m - bazaartax(1m)", "987500")]
    [TestCase("listingtax(100m)", "2500000")]
    [TestCase("ahtax(20m)-salestax(20m)", "400000")]
    [TestCase("ahtax(10m)-salestax(10m)", "200000")]
    [TestCase("ahtax(1m)", "10000")]
    [TestCase("salestax(1m)", "0")]
    [TestCase("64000 * bazaartax(3)", "2400")]
    [TestCase("1 / 3", "0.3333")]
    [TestCase("1000 * salestax(1000001)", "1000")]
    [TestCase("salestax(1.005m)", "5000")]
    public async Task CalculatesExpressions(string expression, string expected)
    {
        Assert.That(MinecraftSocket.Commands.TryGetValue("calc", out var command), Is.True, "calc must be available");
        var socket = new Mock<MinecraftSocket>();
        await command.Execute(socket.Object, JsonConvert.SerializeObject(expression));
        socket.Verify(s => s.SendMessage("= " + expected, null, null), Times.Once);
    }

    [Test]
    public async Task BoundsExpressionSizeAndNesting()
    {
        Assert.That(MinecraftSocket.Commands.TryGetValue("calc", out var command), Is.True);
        var socket = new Mock<MinecraftSocket>();
        await command.Execute(socket.Object, JsonConvert.SerializeObject("1" + new string(' ', 255)));
        socket.Verify(s => s.SendMessage("= 1", null, null), Times.Once);
        foreach (var expression in new[] { "1" + new string(' ', 256), new string('(', 33) + "1" + new string(')', 33) })
            await command.Execute(socket.Object, JsonConvert.SerializeObject(expression));
        socket.Verify(s => s.SendMessage(It.Is<string>(v => v.StartsWith("Invalid calculation:")), null, null), Times.Exactly(2));
    }

    [TestCase("1/0")]
    [TestCase("unknown(2)")]
    [TestCase("2 +")]
    [TestCase("listingtax(-1)")]
    public async Task RejectsInvalidExpressions(string expression)
    {
        Assert.That(MinecraftSocket.Commands.TryGetValue("calc", out var command), Is.True, "calc must be available");
        var socket = new Mock<MinecraftSocket>();
        await command.Execute(socket.Object, JsonConvert.SerializeObject(expression));
        socket.Verify(s => s.SendMessage(It.Is<string>(v => v.StartsWith("Invalid calculation:")), null, null), Times.Once);
    }
}

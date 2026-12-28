using System.Threading.Tasks;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class CalcCommandTests
{
    [TestCase("2 + 3 * (4 - 1)", "11")]
    [TestCase("1m - bazaartax(1m)", "988750")]
    [TestCase("listingtax(100m)", "2500000")]
    [TestCase("ahtax(20m)-salestax(20m)", "400000")]
    public async Task CalculatesExpressions(string expression, string expected)
    {
        Assert.That(MinecraftSocket.Commands.TryGetValue("calc", out var command), Is.True, "calc must be available");
        var socket = new Mock<MinecraftSocket>();
        await command.Execute(socket.Object, JsonConvert.SerializeObject(expression));
        socket.Verify(s => s.SendMessage("= " + expected, null, null), Times.Once);
    }

    [TestCase("listingtax(10000000.5)", "100000.005")]
    [TestCase("salestax(10000000.5)/10000000.5 - salestax(10000000)/10000000", "0")]
    public async Task UsesConsistentFractionalTaxTiers(string expression, string expected)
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

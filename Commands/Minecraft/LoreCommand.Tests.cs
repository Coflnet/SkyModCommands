using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.ModCommands.Services;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using TestSocket = Coflnet.Sky.ModCommands.Tests.ModSessionLifesycleTests.TestSocket;

namespace Coflnet.Sky.Commands.MC;

public class LoreCommandTests
{
    private static DescriptionSetting WithFields(int count, int lines = 1)
    {
        var settings = new DescriptionSetting { Fields = [Enumerable.Repeat(DescriptionField.TAG, count).ToList()] };
        while (settings.Fields.Count < lines)
            settings.Fields.Add([]);
        return settings;
    }

    [TestCase(63, 64, true)]
    [TestCase(64, 65, false)]
    [TestCase(70, 69, true)]
    [TestCase(70, 71, false)]
    public void LayoutCanNotGrowPastTheLimit(int before, int after, bool saved)
    {
        var result = LoreCommand.KeepWithinLimit(null, WithFields(before), _ => WithFields(after));

        Assert.That(result != null, Is.EqualTo(saved));
    }

    [TestCase(64, true)]
    [TestCase(65, false)]
    public void LineLimitAppliesEvenWithOneField(int lines, bool saved)
    {
        var result = LoreCommand.KeepWithinLimit(null, WithFields(1), _ => WithFields(1, lines));

        Assert.That(result != null, Is.EqualTo(saved));
    }

    [TestCase(64, 64, "", 0)]
    [TestCase(66, 1, "66 lines and 1 fields", 1)]
    [TestCase(1, 67, "1 lines and 67 fields", 1)]
    public async Task WarnsOnlyWhenSavedLoreIsCutOff(int lines, int fields, string excess, int warnings)
    {
        var socket = await ExecuteWithoutSaving(WithFields(fields, lines), "");

        socket.Verify(s => s.SendMessage(It.Is<string>(m => m.StartsWith(McColorCodes.RED + "Only the first 64 lines and 64 fields") && m.Contains(excess)), null, null), Times.Exactly(warnings));
    }

    [Test]
    public async Task HugeAddIsRejectedBeforeFillingLines()
    {
        var settings = WithFields(1);
        var socket = await ExecuteWithoutSaving(settings, "add 1000000 TAG");

        Assert.That(settings.Fields, Has.Count.EqualTo(1));
        socket.Verify(s => s.SendMessage(It.Is<string>(m => m.Contains("64 lines")), null, null), Times.Once);
    }

    [Test]
    public async Task RejectedImportReportsSubmittedSizeAndIsNotSaved()
    {
        var socket = await ExecuteWithoutSaving(WithFields(1), JsonConvert.SerializeObject(WithFields(70, 3)));

        socket.Verify(s => s.SendMessage(It.Is<string>(m => m.Contains("Lore not saved")
            && m.Contains("3 of 64 lines") && m.Contains("70 of 64 total fields")), null, null), Times.Once);
        socket.Verify(s => s.Send(It.Is<Response>(r => r.type == "loreSettings")), Times.Never);
    }

    private static async Task<Mock<TestSocket>> ExecuteWithoutSaving(DescriptionSetting saved, string command)
    {
        var store = new Mock<IInstanceSettingsService>();
        store.Setup(s => s.GetDescriptionStrict(It.IsAny<string>())).ReturnsAsync(saved);
        var socket = new Mock<TestSocket>();
        socket.Setup(s => s.GetService<IInstanceSettingsService>()).Returns(store.Object);
        socket.Object.SetLifecycle(new ModSessionLifesycle(socket.Object)
        {
            FlipSettings = SelfUpdatingValue<FlipSettings>.CreateNoUpdate(ModSessionLifesycle.DefaultSettings)
        });
        await socket.Object.sessionLifesycle.EnableInstanceSettings();
        await new LoreCommand().Execute(socket.Object, JsonConvert.SerializeObject(command));
        store.Verify(s => s.SaveDescription(It.IsAny<string>(), It.IsAny<DescriptionSetting>()), Times.Never);
        return socket;
    }
}

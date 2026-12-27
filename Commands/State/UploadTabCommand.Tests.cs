using System.Collections.Generic;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.ModCommands.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class UploadTabCommandTests
{
    [Test]
    public async Task YoutuberIsLookedUpWithoutTheEmblem()
    {
        var socket = new TabSocket();
        socket.SetLifecycle(new ModSessionLifesycle(socket) { UserId = SelfUpdatingValue<string>.CreateNoUpdate("42") });

        await new UploadTabCommand().Execute(socket, JsonConvert.SerializeObject(new[] { "[523] [YOUTUBE] Jules ꕪ", "[482] [YOUTUBE] Alaawii" }));

        Assert.That(socket.LookedUp, Is.EqualTo(new[] { "Jules", "Alaawii" }));
    }

    private sealed class TabSocket : MinecraftSocket
    {
        public List<string> LookedUp { get; } = new();

        public void SetLifecycle(ModSessionLifesycle lifecycle) => sessionLifesycle = lifecycle;

        public override Task<string> GetPlayerUuid(string name, bool blockError = false)
        {
            LookedUp.Add(name);
            return Task.FromResult("uuid");
        }

        public override T GetService<T>()
            => typeof(T) == typeof(YoutuberService)
                ? (T)(object)new YoutuberService(null, NullLogger<YoutuberService>.Instance)
                : Mock.Of<T>();
    }
}

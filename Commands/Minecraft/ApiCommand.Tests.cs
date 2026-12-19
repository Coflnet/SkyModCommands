using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Coflnet.Sky.Core;
using Coflnet.Sky.McConnect.Api;
using User = Coflnet.Sky.McConnect.Model.User;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class ApiCommandTests
{
    [TestCase("2.0.0-pre1")]
    [TestCase("1.7.3")]
    public void GenerateAcceptsCurrentVersionWithSuffix(string version)
    {
        var socket = CreateSocket(version);

        Assert.DoesNotThrowAsync(() => new ApiCommand().Execute(socket, "\"generate\""));

        // only reached after the version check passed, no profile id is known in this session
        Assert.That(socket.DialogMessages, Has.Some.Contains("requires chat collection"));
    }

    [Test]
    public void KeyCreationRequiresAConfirmedLink()
    {
        var socket = CreateSocket("2.0.0", verified: false);
        socket.SessionInfo.VerifiedMc = true;

        var error = Assert.ThrowsAsync<CoflnetException>(() => new ApiCommand().Execute(socket, "\"generate\""));

        Assert.That(error.Slug, Is.EqualTo("not_verified"));
    }

    private static CaptureDialogSocket CreateSocket(string version, bool verified = true)
    {
        const string uuid = "11112222333344445555666677778888";
        var connect = new Mock<IConnectApi>();
        connect.Setup(api => api.ConnectUserUserIdGetAsync("5", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new User { ExternalId = "5", Accounts = [new() { AccountUuid = uuid, Verified = verified }] });
        var socket = new CaptureDialogSocket(connect.Object);
        typeof(MinecraftSocket).GetProperty(nameof(MinecraftSocket.Version)).SetValue(socket, version);
        socket.SessionInfo.McUuid = uuid;
        socket.SetLifecycle(new ModSessionLifesycle(socket)
        {
            UserId = SelfUpdatingValue<string>.CreateNoUpdate("5"),
            PrivacySettings = SelfUpdatingValue<PrivacySettings>.CreateNoUpdate(new PrivacySettings())
        });
        return socket;
    }

    private class CaptureDialogSocket(IConnectApi connectApi) : MinecraftSocket
    {
        // the constructor needs a live cassandra session, the service is not reached without a profile id
        private readonly ApiKeyService apiKeyService = (ApiKeyService)RuntimeHelpers.GetUninitializedObject(typeof(ApiKeyService));
        public List<string> DialogMessages { get; } = new();

        public void SetLifecycle(ModSessionLifesycle lifecycle)
        {
            sessionLifesycle = lifecycle;
        }

        public override T GetService<T>()
        {
            return apiKeyService as T ?? connectApi as T ?? Mock.Of<T>();
        }

        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation)
        {
            var dialog = creation(new SocketDialogBuilder(this)).Build();
            DialogMessages.AddRange(dialog.Select(part => part.text));
        }
    }
}

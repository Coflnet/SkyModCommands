using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Cassandra;
using Coflnet.Sky.ModCommands.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Services;

public class ApiKeyServiceTests
{
    [TestCase(null)]
    [TestCase("")]
    [TestCase("0")]
    public async Task KeysWithoutOwnerAreUnknown(string userId)
    {
        var controller = CreateController(userId);

        var validated = await controller.ValidateApiKey("sk_test");
        var info = await controller.GetApiKeyInfo("sk_test");

        Assert.That(validated.Result, Is.InstanceOf<NotFoundObjectResult>());
        Assert.That(info.Result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task KeyWithOwnerIsAccepted()
    {
        var controller = CreateController("5");

        var validated = await controller.ValidateApiKey("sk_test");
        var info = await controller.GetApiKeyInfo("sk_test");

        Assert.That(ResponseOf(validated).UserId, Is.EqualTo("5"));
        Assert.That(ResponseOf(info).UserId, Is.EqualTo("5"));
    }

    [Test]
    public async Task ListingStillIncludesKeysWithoutOwner()
    {
        var listed = await CreateController("0").GetUserApiKeys("0");

        Assert.That(((ApiKeyInfoResponse[])((OkObjectResult)listed.Result).Value).Single().UserId, Is.EqualTo("0"));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("0")]
    public void GenerationWithoutOwnerIsRefused(string userId)
    {
        var service = CreateService(userId);

        Assert.ThrowsAsync<ArgumentException>(() => service.GenerateApiKey(userId, "uuid", "profile", "name"));
    }

    [Test]
    public async Task GenerationWithOwnerReturnsKey()
    {
        Assert.That(await CreateService("5").GenerateApiKey("5", "uuid", "profile", "name"), Does.StartWith("sk_"));
    }

    private static ApiKeyInfoResponse ResponseOf(ActionResult<ApiKeyInfoResponse> result) =>
        (ApiKeyInfoResponse)((OkObjectResult)result.Result).Value;

    private static ApiKeyController CreateController(string storedUserId) =>
        new(CreateService(storedUserId), NullLogger<ApiKeyController>.Instance);

    /// <summary>
    /// Service on a session whose queries all return one active key of the given user
    /// </summary>
    private static ApiKeyService CreateService(string storedUserId)
    {
        var cluster = new Mock<ICluster>();
        cluster.Setup(c => c.Configuration).Returns(Cluster.Builder().AddContactPoint("127.0.0.1").GetConfiguration());
        var prepared = new Mock<PreparedStatement>();
        prepared.Setup(p => p.Bind(It.IsAny<object[]>())).Returns(() => new BoundStatement());
        var session = new Mock<ISession>();
        session.Setup(s => s.Cluster).Returns(cluster.Object);
        session.Setup(s => s.PrepareAsync(It.IsAny<string>())).ReturnsAsync(prepared.Object);
        session.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>())).ReturnsAsync(() => new StoredKey(storedUserId));
        session.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>(), It.IsAny<string>())).ReturnsAsync(() => new StoredKey(storedUserId));
        return new ApiKeyService(session.Object, NullLogger<ApiKeyService>.Instance);
    }

    private class StoredKey : RowSet
    {
        public StoredKey(string userId)
        {
            Columns =
            [
                new() { Name = "key", Index = 0, Type = typeof(string) },
                new() { Name = "user_id", Index = 1, Type = typeof(string) },
                new() { Name = "is_active", Index = 2, Type = typeof(bool) },
            ];
            RowQueue = new ConcurrentQueue<Row>([new FakeRow(["sk_test", userId, true])]);
        }
    }

    private class FakeRow(object[] values) : Row
    {
        public override bool IsNull(int index) => values[index] == null;
        public override T GetValue<T>(int index) => (T)values[index];
    }
}

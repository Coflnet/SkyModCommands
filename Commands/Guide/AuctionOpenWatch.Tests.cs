using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class AuctionOpenWatchTests
{
    private DateTime now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
    private AuctionOpenWatch watch = null!;
    private Mock<IMinecraftSocket> socket = null!;

    [SetUp]
    public void Setup()
    {
        watch = new AuctionOpenWatch(() => now);
        socket = new Mock<IMinecraftSocket>();
    }

    private static List<AuctionCandidate> Candidates(int count)
        => Enumerable.Range(1, count).Select(i => new AuctionCandidate($"uuid{i}", $"seller{i}", i)).ToList();

    private void GoneAfterTwoSeconds()
    {
        now += TimeSpan.FromSeconds(2);
        watch.OnChat(socket.Object, new List<string> { AuctionOpenWatch.ErrorPrefix });
    }

    [Test]
    public void RememberedGoneAuctions_AreBounded()
    {
        watch.StartBuy(socket.Object, Candidates(AuctionOpenWatch.MaxGoneRemembered + 10), "/cofl op buy X COMMON");

        for (var i = 0; i < AuctionOpenWatch.MaxGoneRemembered + 5; i++)
            GoneAfterTwoSeconds();

        var gone = watch.GoneUuids();
        gone.Should().HaveCount(AuctionOpenWatch.MaxGoneRemembered);
        gone.Should().NotContain("uuid1", "the oldest are dropped first");
    }

    [Test]
    public void RememberedGoneAuctions_ExpireAfterTheMemory()
    {
        watch.StartBuy(socket.Object, Candidates(3), "/cofl op buy X COMMON");
        GoneAfterTwoSeconds();
        watch.GoneUuids().Should().Equal("uuid1");

        now += AuctionOpenWatch.GoneMemory + TimeSpan.FromSeconds(1);

        watch.GoneUuids().Should().BeEmpty();
    }

    [Test]
    public void ErrorLineWithAColorCodeOrNull_IsHandled()
    {
        AuctionOpenWatch.IsError("§cThere was an error with the auction house! (x)").Should().BeTrue();
        AuctionOpenWatch.IsError(null!).Should().BeFalse();
        AuctionOpenWatch.IsError("Steve: There was an error with the auction house!").Should().BeFalse();
    }

    [Test]
    public void NullBatchOrNullLines_AreIgnored()
    {
        watch.StartBuy(socket.Object, Candidates(2), "/cofl op buy X COMMON");
        now += TimeSpan.FromSeconds(2);

        watch.OnChat(socket.Object, null!);
        watch.OnChat(socket.Object, new List<string> { null!, AuctionOpenWatch.ErrorPrefix });

        socket.Verify(s => s.ExecuteCommand("/viewauction uuid2"), Times.Once);
    }
}

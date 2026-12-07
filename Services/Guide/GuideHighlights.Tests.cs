using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerState.Client.Model;
using BlockPos = Coflnet.Sky.Core.BlockPos;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Services;

public class GuideHighlightsTests
{
    private List<Response> sent;
    private GuideHighlights highlights;
    private DateTime now;

    [SetUp]
    public void Setup()
    {
        sent = new();
        var socket = new Mock<IMinecraftSocket>();
        socket.Setup(s => s.Send(It.IsAny<Response>())).Callback<Response>(sent.Add);
        now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        highlights = new GuideHighlights(socket.Object, () => now);
    }

    private static Recommendation Focus(string type, params int[] xs) => new()
    {
        Kind = "minion_scan", Type = type, Positions = xs.Select(x => new GuidePosition { X = x, Y = 70, Z = 3 }).ToList()
    };

    private static IReadOnlyList<BlockPos> Wanted(params int[] xs) => GuideHighlights.Wanted(Focus("scan", xs), true);

    [Test]
    public void WantedReadsThePositionsOfTheFocus()
    {
        var read = GuideHighlights.Wanted(Focus("scan", 1, 2), true);

        read.Select(p => (p.X, p.Y, p.Z)).Should().Equal((1, 70, 3), (2, 70, 3));
    }

    [Test]
    public void FocusWithoutPositions_WantsNothing()
        => GuideHighlights.Wanted(new Recommendation { Kind = "minion_scan", Type = "scan" }, true).Should().BeEmpty();

    [Test]
    public void OnlyAScanShownByTheAdvisor_WantsPositions()
    {
        GuideHighlights.Wanted(Focus("scan", 1), true).Should().HaveCount(1);
        GuideHighlights.Wanted(Focus("scan", 1), false).Should().BeEmpty("the goal guide is shown");
        GuideHighlights.Wanted(Focus("active_task", 1), true).Should().BeEmpty();
        GuideHighlights.Wanted(null, true).Should().BeEmpty();
    }

    [Test]
    public void Positions_AreSentAsHighlightBlocks()
    {
        highlights.Sync(Wanted(1, 2), 5);

        sent.Should().ContainSingle().Which.type.Should().Be("highlightBlocks");
        sent[0].data.Should().Be("[{\"x\":1.0,\"y\":70.0,\"z\":3.0},{\"x\":2.0,\"y\":70.0,\"z\":3.0}]");
    }

    [Test]
    public void SamePositionsAndRevision_AreNotSentAgain_ButANewRevisionIs()
    {
        highlights.Sync(Wanted(1), 5);
        highlights.Sync(Wanted(1), 5);
        sent.Should().HaveCount(1);

        highlights.Sync(Wanted(1), 6);
        highlights.Sync(Wanted(1, 2), 6);

        sent.Should().HaveCount(3);
    }

    [Test]
    public void UnchangedPositions_AreSentAgainAfterThirtySeconds_BecauseTheModForgetsThemOnAWorldChange()
    {
        highlights.Sync(Wanted(1), 5);

        now += GuideHighlights.ResendAfter - TimeSpan.FromSeconds(1);
        highlights.Sync(Wanted(1), 5);
        sent.Should().HaveCount(1);

        now += TimeSpan.FromSeconds(1);
        highlights.Sync(Wanted(1), 5);
        sent.Should().HaveCount(2);
    }

    [Test]
    public void Clear_IsSentOnlyAfterPositionsWereSent_AndOnlyOnce()
    {
        highlights.Sync(Wanted(), 1);
        sent.Should().BeEmpty("an item-search highlight of HighlightItemCommand must not be cleared by us");

        highlights.Sync(Wanted(1), 2);
        highlights.Sync(Wanted(), 3);
        highlights.Sync(Wanted(), 4);

        sent.Should().HaveCount(2);
        sent[1].data.Should().Be("[]");
    }

    [Test]
    public void Update_SendsThePositionsOfAShownScan_AndClearsWhenTheAdvisorIsNotShown()
    {
        var snapshot = new FocusSnapshot { Revision = 1, Focus = Focus("scan", 4) };

        highlights.Update(snapshot, true);
        highlights.Update(snapshot, false);

        sent.Should().HaveCount(2);
        sent[0].data.Should().Contain("\"x\":4.0");
        sent[1].data.Should().Be("[]");
    }

    [Test]
    public void Update_WithoutPositionsOrSnapshot_NeverSendsOrClears()
    {
        highlights.Update(new FocusSnapshot { Revision = 1, Focus = new Recommendation { Type = "scan" } }, true);
        highlights.Update(null, false);

        sent.Should().BeEmpty();
    }
}

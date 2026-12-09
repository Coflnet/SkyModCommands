using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Commands.Shared.Goals;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Crafts.Client.Model;
using Coflnet.Sky.ModCommands.Dialogs;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.MC;

public class GoalCommandTests
{
    private GoalList stored;
    private TestSocket socket;
    private GoalCommand command;
    private Mock<ICraftsApi> crafts;

    [SetUp]
    public void Setup()
    {
        stored = new GoalList
        {
            Goals = new()
            {
                new Goal { Id = "a1", Title = "Alpha", Root = new GoalStep { Kind = StepKind.Craft, ItemTag = "A", Quantity = 1 } },
                new Goal { Id = "b2", Title = "Beta", Root = new GoalStep { Kind = StepKind.Craft, ItemTag = "B", Quantity = 1 } }
            },
            FocusId = "b2"
        };
        crafts = new Mock<ICraftsApi>();
        socket = new TestSocket(crafts.Object);
        socket.SetLifecycle(new ModSessionLifesycle(socket)
        {
            UserId = SelfUpdatingValue<string>.CreateNoUpdate("5")
        });
        command = new TestCommand(this);
    }

    [Test]
    public async Task ListMarksFocusedAndIsClickable()
    {
        await command.Execute(socket, "\"list\"");

        var lines = socket.Parts;
        var alpha = lines.Single(p => p.text.Contains("Alpha"));
        var beta = lines.Single(p => p.text.Contains("Beta"));
        Assert.That(alpha.text, Does.StartWith("§7▸ Alpha "));
        Assert.That(alpha.text, Does.Match(@"\d+/\d+"));
        Assert.That(beta.text, Does.StartWith("§6★ Beta"));
        Assert.That(alpha.onClick, Is.EqualTo("/cofl goal focus a1"));
        Assert.That(alpha.hover, Does.Contain("remove a1").And.Contain("reset a1"));
    }

    [Test]
    public async Task ListOffersOneClickRemovePerGoal()
    {
        await command.Execute(socket, "\"list\"");

        var removeClicks = socket.Parts.Where(p => p.text.Contains('✖')).Select(p => p.onClick);
        Assert.That(removeClicks, Is.EqualTo(new[] { "/cofl goal remove a1", "/cofl goal remove b2" }));
    }

    [Test]
    public async Task FocusRemoveAndClearMutateList()
    {
        await command.Execute(socket, "\"focus a1\"");
        Assert.That(stored.FocusId, Is.EqualTo("a1"));

        await command.Execute(socket, "\"remove a1\"");
        Assert.That(stored.Goals.Select(g => g.Id), Is.EqualTo(new[] { "b2" }));
        Assert.That(stored.FocusId, Is.EqualTo("b2"));

        await command.Execute(socket, "\"clear\"");
        Assert.That(stored.Goals, Is.Empty);
        Assert.That(stored.FocusId, Is.Null);
    }

    /// <summary>The goal hud header runs cancel; it only asks, the goal stays until the confirm click runs remove.</summary>
    [Test]
    public async Task CancelAsksForConfirmationAndKeepsTheGoal()
    {
        await command.Execute(socket, "\"cancel a1\"");

        Assert.That(stored.Goals.Select(g => g.Id), Is.EqualTo(new[] { "a1", "b2" }));
        Assert.That(socket.Parts.Select(p => p.text), Has.Some.Contains("Cancel the goal Alpha?"));
        var confirm = socket.Parts.Single(p => p.text.Contains("Confirm cancel"));
        Assert.That(confirm.onClick, Is.EqualTo("/cofl goal remove a1"));
    }

    [Test]
    public async Task CancelOfUnknownGoalSaysNotFound()
    {
        await command.Execute(socket, "\"cancel zz\"");

        Assert.That(socket.Parts.Select(p => p.text), Has.Some.Contains("Goal not found"));
        Assert.That(socket.Parts.Select(p => p.onClick ?? ""), Has.None.Contains("goal remove"));
    }

    [Test]
    public async Task AddBuildsThroughCraftsApi()
    {
        stored = new GoalList();
        crafts.Setup(c => c.GetAcquisitionAsync("ENCHANTED_DIAMOND", 2, true, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CraftAcquisitionPlan());

        await command.Execute(socket, "\"add enchanted_diamond 2\"");

        crafts.Verify(c => c.GetAcquisitionAsync("ENCHANTED_DIAMOND", 2, true, 0, It.IsAny<CancellationToken>()), Times.Once);
        Assert.That(stored.Goals, Has.Count.EqualTo(1));
        Assert.That(stored.Goals[0].RootItemTag, Is.EqualTo("ENCHANTED_DIAMOND"));
        Assert.That(stored.Goals[0].Quantity, Is.EqualTo(2));
        Assert.That(stored.FocusId, Is.EqualTo(stored.Goals[0].Id));
        Assert.That(socket.Parts.Select(p => p.text), Has.Some.Contains("Tracking"));
    }

    [Test]
    public async Task BazaarCreatesFocusedFlipWithoutCallingCraftPlanner()
    {
        await command.Execute(socket, "\"bazaar coal 64\"");
        var flip = stored.Goals.Single(g => g.BazaarFlip != null);
        Assert.That(flip.RootItemTag, Is.EqualTo("COAL"));
        Assert.That(flip.Quantity, Is.EqualTo(64));
        Assert.That(stored.FocusId, Is.EqualTo(flip.Id));
        Assert.That(flip.Root.Children, Is.Empty);
        crafts.Verify(c => c.GetAcquisitionAsync(It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        await command.Execute(socket, "\"bazaar coal 64\"");
        Assert.That(stored.Goals.Count(g => g.BazaarFlip != null), Is.EqualTo(1));
    }

    [Test]
    public async Task ResetCannotReactivateASecondBazaarFlipForTheSameItem()
    {
        await command.Execute(socket, "\"bazaar coal 64\"");
        var completed = stored.Goals.Single(g => g.BazaarFlip != null);
        completed.BazaarFlip.Orders.Add(new() { Amount = 64, Filled = 64, Claimed = 64 });
        completed.BazaarFlip.Orders.Add(new() { IsSell = true, Amount = 64, Filled = 64, Claimed = 64 });
        await command.Execute(socket, "\"bazaar coal 64\"");
        await command.Execute(socket, "\"reset " + completed.Id + "\"");
        Assert.That(BazaarFlipProgress.Next(completed), Is.EqualTo(BazaarFlipAction.Done));
        Assert.That(stored.Goals.Count(g => g.BazaarFlip != null && BazaarFlipProgress.Next(g) != BazaarFlipAction.Done), Is.EqualTo(1));
        Assert.That(socket.Parts.Select(p => p.text), Has.Some.Contains("already have an active Bazaar flip"));
    }

    [TestCase("bazaar COAL 0")]
    [TestCase("bazaar COAL -1")]
    [TestCase("bazaar COAL 2147483648")]
    [TestCase("bazaar INVALID 64")]
    public async Task InvalidBazaarGoalDoesNotMutateSettings(string input)
    {
        await command.Execute(socket, "\"" + input + "\"");
        Assert.That(stored.Goals, Has.Count.EqualTo(2));
    }

    private Goal SoulflowGoal(bool sell = false)
    {
        var craft = new GoalStep { Kind = StepKind.Craft, ItemTag = "SOULFLOW_ENGINE", Quantity = 2,
            Children = { new GoalStep { Kind = StepKind.BuyOrder, ItemTag = "NULL_SPHERE", Quantity = 16384, UnitPrice = 3.12, OrderedAt = DateTime.UtcNow } } };
        var goal = new Goal { Id = "s3", Title = "Soulflow Engine ×2", RootItemTag = "SOULFLOW_ENGINE", Quantity = 2, Source = "mod",
            Root = sell ? new GoalStep { Kind = StepKind.Sell, ItemTag = "SOULFLOW_ENGINE", Quantity = 2, Children = { craft } } : craft };
        stored.Goals.Insert(1, goal);
        return goal;
    }

    private void FreshPlan()
        => crafts.Setup(c => c.GetAcquisitionAsync("SOULFLOW_ENGINE", 2, true, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CraftAcquisitionPlan(itemId: "SOULFLOW_ENGINE", quantity: 2, method: "craft", purchases: new(), ingredients: new()
            {
                new CraftAcquisitionPlan(itemId: "NULL_OVOID", quantity: 128, method: "buy", ingredients: new(),
                    purchases: new() { new AcquisitionFill(source: "order", quantity: 128, unitPrice: 126_558.96, cost: 16_199_546.88) })
            }));

    /// <summary>The hud warning runs replan; it only asks, the goal stays until the confirm click.</summary>
    [Test]
    public async Task ReplanAsksForConfirmationFirst()
    {
        var goal = SoulflowGoal();

        await command.Execute(socket, "\"replan s3\"");

        Assert.That(stored.Goals[1], Is.SameAs(goal));
        Assert.That(socket.Parts.Single(p => p.text.Contains("Confirm replan")).onClick, Is.EqualTo("/cofl goal replan s3 confirm"));
        crafts.Verify(c => c.GetAcquisitionAsync(It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>The fresh plan replaces the goal in place with the same id, so focus and hud stay on it.</summary>
    [Test]
    public async Task ReplanReplacesTheStepsInPlace()
    {
        SoulflowGoal();
        stored.FocusId = "s3";
        FreshPlan();

        await command.Execute(socket, "\"replan s3 confirm\"");

        var replanned = stored.Goals[1];
        Assert.That(stored.Goals.Select(g => g.Id), Is.EqualTo(new[] { "a1", "s3", "b2" }));
        Assert.That(stored.FocusId, Is.EqualTo("s3"));
        Assert.That(replanned.Root.Kind, Is.EqualTo(StepKind.Craft));
        Assert.That(replanned.Root.Children.Select(c => (c.Kind, c.ItemTag, c.Quantity)),
            Is.EqualTo(new[] { (StepKind.BuyOrder, "NULL_OVOID", 128L) }));
        Assert.That(replanned.Root.Children[0].OrderedAt, Is.Null);
        Assert.That(socket.Parts.Select(p => p.text), Has.Some.Contains("Planned"));
    }

    [Test]
    public async Task ReplanKeepsTheSellStep()
    {
        SoulflowGoal(sell: true);
        FreshPlan();

        await command.Execute(socket, "\"replan s3 confirm\"");

        Assert.That(stored.Goals[1].Root.Kind, Is.EqualTo(StepKind.Sell));
        Assert.That(stored.Goals[1].Root.Children.Single().Kind, Is.EqualTo(StepKind.Craft));
    }

    [Test]
    public async Task ReplanFailureKeepsTheGoal()
    {
        var goal = SoulflowGoal();
        crafts.Setup(c => c.GetAcquisitionAsync(It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("crafts down"));

        await command.Execute(socket, "\"replan s3 confirm\"");

        Assert.That(stored.Goals[1], Is.SameAs(goal));
        Assert.That(socket.Parts.Select(p => p.text), Has.Some.Contains("unchanged"));
    }

    [Test]
    public async Task ReplanOfABazaarFlipHasNothingToDo()
    {
        await command.Execute(socket, "\"bazaar coal 64\"");
        var flip = stored.Goals.Single(g => g.BazaarFlip != null);

        await command.Execute(socket, "\"replan " + flip.Id + " confirm\"");

        Assert.That(stored.Goals, Does.Contain(flip));
        Assert.That(socket.Parts.Select(p => p.text), Has.Some.Contains("nothing to plan again"));
    }

    private class TestCommand(GoalCommandTests t) : GoalCommand
    {
        protected override Task<GoalList> LoadGoals(MinecraftSocket socket, string userId) => Task.FromResult(t.stored);
        protected override Task SaveGoals(MinecraftSocket socket, string userId, GoalList list)
        {
            t.stored = list;
            return Task.CompletedTask;
        }
        protected override Task<ISet<string>> GetBazaarTags(MinecraftSocket socket) => Task.FromResult<ISet<string>>(new HashSet<string> { "COAL" });
        protected override Task<Dictionary<string, string>> GetNames(MinecraftSocket socket) => Task.FromResult(new Dictionary<string, string>());
    }

    private class TestSocket(ICraftsApi crafts) : MinecraftSocket
    {
        public List<ChatPart> Parts { get; } = new();
        public void SetLifecycle(ModSessionLifesycle l) => sessionLifesycle = l;
        public override T GetService<T>() => crafts as T ?? Mock.Of<T>();
        public override void Dialog(Func<SocketDialogBuilder, DialogBuilder> creation)
        {
            Parts.AddRange(creation(new SocketDialogBuilder(this)).Build());
        }
    }
}

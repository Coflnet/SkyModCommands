using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Dialogs;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.PlayerState.Client.Model;
using Coflnet.Sky.Sniper.Client.Api;
using IMinionApiAsync = Coflnet.Sky.Api.Client.Api.IMinionApiAsync;
using MinionEffect = Coflnet.Sky.Commands.Shared.MinionService.MinionEffect;
using MinionProfitSetup = Coflnet.Sky.Api.Client.Model.MinionProfitSetup;
using MinionSetupRanking = Coflnet.Sky.Api.Client.Model.MinionSetupRanking;

namespace Coflnet.Sky.Commands.MC;

[CommandDescription("Compare minion profits and see the best money setup", "/cofl minion upgrades - see upgrades for your placed minions (Premium)")]
public class MinionCommand : ReadOnlyListCommand<MinionCommand.Row>
{
    public record Row(MinionEffect Base, MinionSetupRanking Ranking)
    {
        public MinionProfitSetup Setup { get; } = Ranking?.Setups?.FirstOrDefault(s => s.Name == Base.name);
    }

    private const string Upgrades = "/cofl minion upgrades";
    private const string SetupKind = "minion_setup";
    protected override string Title => "Base minion profit (instant sell)";
    public MinionCommand()
    {
        sorters.Add("cost", list => list.OrderByDescending(e => e.Base.craftCostEst));
        sorters.Add("nbc", list => list.OrderByDescending(e => e.Base.nbcSellPerDay));
        sorters.Add("cheapest", list => list.OrderBy(e => e.Base.craftCostEst));
    }

    protected override void PrintSumary(MinecraftSocket socket, DialogBuilder db, IEnumerable<Row> elements, IEnumerable<Row> toDisplay)
    {
        var best = elements.Where(r => r.Setup != null).OrderByDescending(r => r.Setup.CoinsPerDay)
            .ThenBy(r => r.Setup.SetupCost).FirstOrDefault();
        if (best != null)
            db.MsgLine("§6Best market setup §7• hover a minion to compare", null,
                "Highest daily income at a market-reachable tier. Excludes Slayer minions, profile-limited gear and external storage.")
                .MsgLine(SetupDetails(socket, best));
        else if (elements.FirstOrDefault() is { Ranking: null })
            db.MsgLine("§eSetup estimates unavailable. §b[Retry]", "/cofl minion");
        else if (elements.Any())
            db.MsgLine("§7No market setup estimate for these minions.");
        db.MsgLine("§b[Upgrades for my minions] §7(Premium)", Upgrades, "Compare gains and payback for minions you've opened on your island");
    }

    private static string SetupDetails(MinecraftSocket socket, Row row)
    {
        var setup = row.Setup;
        var gear = new[] { setup.Fuel }.Concat(setup.Upgrades ?? []).Append(setup.Hopper).Where(s => !string.IsNullOrEmpty(s));
        var running = setup.FuelCostPerDay > 0 ? $" (after {socket.FormatPrice(setup.FuelCostPerDay)}/day fuel)" : "";
        var floor = setup.CostIsFloor ? "at least " : "";
        var payback = GuideDisplayRenderer.CompactDuration(1440 * setup.SetupCost / setup.CoinsPerDay);
        return $"§f{setup.Name} T{setup.Tier} §a{socket.FormatPrice(setup.CoinsPerDay)}/day§7{running}\n" +
            $"§b{string.Join(" + ", gear.DefaultIfEmpty("No equipment"))}\n" +
            $"§7Craft + permanent gear §e{floor}{socket.FormatPrice(setup.SetupCost)}§7 • payback {floor}{payback}\n" +
            $"§7Collect every {row.Ranking.AwayHours:g}h • instant sell • before tax";
    }

    protected override void PrintHelp(MinecraftSocket socket)
    {
        base.PrintHelp(socket);
        socket.SendMessage(new ChatPart($"§b{Upgrades} §7- upgrades for your placed minions (Premium)", Upgrades));
    }

    public override async Task Execute(MinecraftSocket socket, string arguments)
    {
        var args = Convert<string>(arguments).Trim().Split(' ', 2, StringSplitOptions.TrimEntries);
        if (args[0].ToLowerInvariant() is not ("upgrade" or "upgrades"))
        {
            await base.Execute(socket, arguments);
            return;
        }
        if (!await socket.RequirePremium())
            return;
        if (!GuideGate.IsVerified(socket))
        {
            socket.SendMessage(new ChatPart(COFLNET + "§eVerify your Minecraft account to see your minion upgrades. §b[Verify]", "/cofl verify"));
            return;
        }

        RecommendationPlan plan;
        try
        {
            // UUID lookups report when the minion estimates are still being calculated.
            plan = await socket.GetService<RecommendationService>().GetPlan(socket.SessionInfo.McUuid);
        }
        catch (PlayerState.Client.Client.ApiException e) when (e.ErrorCode == 404)
        {
            socket.Dialog(db => db.MsgLine("§eNo player data yet. Open your minions on your island. §b[Check again]", Upgrades));
            return;
        }
        catch (CoflnetException e) when (e.Slug == RecommendationService.UnavailableSlug)
        {
            plan = null;
        }
        socket.Dialog(db => ShowUpgrades(db, plan, args.ElementAtOrDefault(1), socket.FormatPrice));
    }

    private static DialogBuilder ShowUpgrades(DialogBuilder db, RecommendationPlan plan, string id, Func<double, string> formatPrice)
    {
        var items = plan?.Investments?.Where(i => i.Kind == SetupKind).ToList() ?? [];
        if (id != null && items.FirstOrDefault(i => i.Id == id) is { } selected)
            return OptimizePlanView.BuildSteps(db, selected).MsgLine("§b[All minion upgrades]", Upgrades);

        db.MsgLine("§6Your minion upgrades §7• sell-offer estimates", null, "Actual earnings depend on your offers filling.");
        foreach (var item in items)
        {
            var click = GuideDisplayRenderer.IsSafeTarget(item) ? GuideDisplayRenderer.SafeClick($"{Upgrades} {item.Id}") : null;
            var steps = click == null ? "" : " §b[Steps]";
            db.MsgLine($"§f{item.Title}{GuideDisplayRenderer.ValueSegment(item, formatPrice)}{steps}", click, item.Summary);
        }

        var state = plan?.ProviderStatus?.FirstOrDefault(s => s.Kinds?.Contains(SetupKind) == true)?.State;
        if (state == "pending")
            return db.MsgLine("§7Calculating upgrades… §b[Check again]", Upgrades);
        var hidden = plan?.Suppressed?.Any(s => s.Kind == SetupKind) == true;
        if (plan == null || state is "failed" or "timeout" || state == "skipped" && !hidden)
            return db.MsgLine("§eCouldn't load minion upgrades. §b[Retry]", Upgrades);
        if (hidden)
            return db.MsgLine("§7Some upgrades are hidden. §b[Advisor settings]", "/cofl op settings", "Opens the advisor and turns on its display");
        var scan = plan.Scans?.FirstOrDefault(s => s.Kind is "minion_scan" or "minion_collect");
        if (scan != null)
            db.Msg("§eOpen each minion on your island. ", GuideDisplayRenderer.SafeClick(scan.OnClick), scan.Summary)
                .MsgLine("§b[Check again]", Upgrades);
        else if (items.Count == 0)
            db.MsgLine("§7No upgrades to suggest for recently opened minions. §b[Check again]", Upgrades);
        return db;
    }

    protected override void Format(MinecraftSocket socket, DialogBuilder db, Row row)
    {
        var elem = row.Base;
        db.MsgLine($" {elem.name} {McColorCodes.RED}{socket.FormatPrice(elem.craftCostEst)}/minion {McColorCodes.GRAY}is {McColorCodes.AQUA}{socket.FormatPrice(elem.profitPerDay)} per day",
            "https://hypixel-skyblock.fandom.com/wiki/" + elem.name.Replace(" ", "_"),
            (row.Setup == null ? "" : SetupDetails(socket, row) + "\n\n") +
            $"§7Base profit per day: {McColorCodes.AQUA}{socket.FormatPrice(elem.profitPerDay)}\n" +
            $"Estimated cost to craft: {McColorCodes.RED}{socket.FormatPrice(elem.craftCostEst)}\n" +
            $"Estimated NPC sell per day: {McColorCodes.GOLD}{socket.FormatPrice(elem.nbcSellPerDay)}\n" +
            $"Delay per action: {McColorCodes.YELLOW}{elem.minionData.TierDelay.Last()} seconds\n" +
            $"Products: {McColorCodes.GREEN}{string.Join(", ", elem.minionData.Products.Where(p => p.Tag != null).Select(p => p.Tag))}\n" +
            $"{McColorCodes.YELLOW}Click to view on the Skyblock Wiki");
    }

    protected override async Task<IEnumerable<Row>> GetElements(MinecraftSocket socket, string val)
    {
        var setups = GetSetups(socket);
        var sniperTask = socket.GetService<ISniperApi>().ApiSniperPricesCleanGetAsync();
        var bazaar = await socket.GetService<IBazaarApi>().GetAllPricesAsync();
        var minionService = socket.GetService<MinionService>();
        var profits = Evaluate(minionService, bazaar, await sniperTask);
        var ranking = await setups;
        return profits.Select(m => new Row(m, ranking));
    }

    private static async Task<MinionSetupRanking> GetSetups(MinecraftSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            return await socket.GetService<IMinionApiAsync>().GetMinionSetupsAsync(cancellationToken: timeout.Token);
        }
        catch (Exception e)
        {
            socket.Log($"Minion setup ranking unavailable: {e.GetType().Name} {e.Message}", Microsoft.Extensions.Logging.LogLevel.Warning);
            return null;
        }
    }

    /// <summary>
    /// Products are valued at what instant selling them pays, upgrade materials at what instant buying them costs.
    /// </summary>
    internal static List<MinionEffect> Evaluate(MinionService minionService, IEnumerable<ItemPrice> bazaar, Dictionary<string, long> sniper)
    {
        var sellPrices = bazaar.ToDictionary(i => i.ProductId, i => i.SellPrice);
        var buyPrices = bazaar.Where(i => i.BuyPrice > 0).ToDictionary(i => i.ProductId, i => i.BuyPrice);
        AddMissing(sellPrices, sniper);
        AddMissing(buyPrices, sniper);
        var craftCosts = minionService.GetCurrentEffects(buyPrices).ToDictionary(e => e.name, e => e.craftCostEst);
        return minionService.GetCurrentEffects(sellPrices)
            .Select(e => e with { craftCostEst = craftCosts[e.name] })
            .OrderByDescending(e => e.profitPerDay).ToList();
    }

    // sniper also carries averaged bazaar values, those must not replace the live bazaar prices
    private static void AddMissing(Dictionary<string, double> prices, Dictionary<string, long> sniper)
    {
        foreach (var item in sniper)
        {
            prices.TryAdd(item.Key, item.Value);
        }
    }

    protected override string GetId(Row row) => row.Base.name;
}

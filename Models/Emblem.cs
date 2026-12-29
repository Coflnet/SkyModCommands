using System.Collections.Generic;
using System.Linq;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.PlayerState.Client.Model;

namespace Coflnet.Sky.ModCommands.Models;

/// <summary>
/// A displayable emblem (achievement badge). "Emblem" (the symbol/name shown in chat) is purely a mod
/// presentation concern; eligibility is backed by an achievement or derived from other eligibility rules.
/// </summary>
public class Emblem
{
    /// <summary>
    /// For achievement-backed emblems, the achievement this emblem represents. Its value MUST match the
    /// name of a member of the authoritative <c>Achievement</c> enum in SkyUserState (generated into this project as
    /// <c>Coflnet.Sky.PlayerState.Client.Model.Achievement</c>).
    /// </summary>
    public string Id { get; }
    /// <summary>
    /// The color coded unicode symbol shown in front of chat messages. Kept to glyphs the
    /// Minecraft default (unifont) fallback renders - no emoji, which show as missing boxes.
    /// </summary>
    public string Symbol { get; }
    /// <summary>
    /// Short human readable name.
    /// </summary>
    public string Name { get; }
    /// <summary>
    /// How the emblem is unlocked / what it stands for.
    /// </summary>
    public string Description { get; }
    /// <summary>
    /// The acquisition topic used to group emblems in the selection menu.
    /// </summary>
    public string Category { get; }
    /// <summary>
    /// When true and the emblem is still locked it is shown as "???" - the unlock condition is a surprise.
    /// </summary>
    public bool Mysterious { get; }

    public Emblem(string id, string symbol, string name, string description, string category, bool mysterious = false)
    {
        Id = id;
        Symbol = symbol;
        Name = name;
        Description = description;
        Category = category;
        Mysterious = mysterious;
    }
}

/// <summary>
/// The catalog uses the generated SkyUserState <c>Achievement</c> names as ids.
/// The account-age, purchase-based, tier slot, and moderator emblems are exceptions: they are not achievements at all.
/// Whether a player has one is derived on read from the account creation date, purchase history, tier slot purchases, or
/// moderator role in <see cref="Services.EmblemService.GetUnlockedForSocket"/>, so their ids don't appear in that enum.
/// </summary>
public static class Emblems
{
    public const string AchievementCategory = "Achievements";
    public const string ModeratorCategory = "Moderator";
    public const string PremiumCategory = "Premium Time";
    public const string PremiumPlusCategory = "Premium+ Time";
    public const string PreApiCategory = "Pre API Purchases";
    public const string TierSlotCategory = "Tier Slots";
    public const string AccountAgeCategory = "Account Age";
    public const string MysteryCategory = "Mysteries";

    // role emblem - derived from moderator status, not backed by an Achievement
    public const string Moderator = "Moderator";
    public static readonly string ModeratorSymbol = McColorCodes.GOLD + "ⓂⓄⒹ";
    // account-age emblems - derived from the account creation date, not backed by an Achievement
    public const string OneYearVeteran = "OneYearVeteran";
    public const string ThreeYearVeteran = "ThreeYearVeteran";
    public const string FiveYearVeteran = "FiveYearVeteran";
    // premium-time emblems - derived from accumulated purchased Premium/Premium+ time
    public const string PremiumSixMonths = "PremiumSixMonths";
    public const string PremiumOneYear = "PremiumOneYear";
    public const string PremiumTwoYears = "PremiumTwoYears";
    public const string PremiumThreeYears = "PremiumThreeYears";
    public const string PremiumPlusSixMonths = "PremiumPlusSixMonths";
    public const string PremiumPlusOneYear = "PremiumPlusOneYear";
    public const string PremiumPlusTwoYears = "PremiumPlusTwoYears";
    public const string PremiumPlusThreeYears = "PremiumPlusThreeYears";
    // Pre API supporter emblems - derived from the number of Pre API purchases
    public const string PreApiOnePurchase = "PreApiOnePurchase";
    public const string PreApiFivePurchases = "PreApiFivePurchases";
    public const string PreApiTenPurchases = "PreApiTenPurchases";
    public const string PreApiTwentyPurchases = "PreApiTwentyPurchases";
    // tier slot emblems - derived from slot purchases in the payments service
    public const string SlotBundle = "SlotBundle";
    public const string SlotsFive = "SlotsFive";
    public const string SlotsTen = "SlotsTen";
    public const string SlotsTwenty = "SlotsTwenty";
    public const string SlotsFifty = "SlotsFifty";

    /// <summary>
    /// All emblems in display order. Colors are baked into the symbol so it keeps its color when
    /// prepended in front of the rank color in chat.
    /// </summary>
    public static readonly List<Emblem> All = new()
    {
        new Emblem(nameof(Achievement.FirstLowball), McColorCodes.GOLD + "⚖",
            "Lowballer", "Created your first lowball offer.", AchievementCategory),
        new Emblem(nameof(Achievement.BazaarFlipProfit), McColorCodes.GREEN + "⇗",
            "Bazaar Baron", "Closed your first profitable bazaar flip.", AchievementCategory),
        new Emblem(nameof(Achievement.BazaarFlipLoss), McColorCodes.RED + "⇘",
            "Battle Scar", "Closed a bazaar flip at a loss - it happens to the best of us.", AchievementCategory),
        new Emblem(nameof(Achievement.Whale), McColorCodes.AQUA + "❖",
            "Whale", "Land a single bazaar flip worth 100M+ coins of profit.", AchievementCategory),
        new Emblem(nameof(Achievement.FullCircle), McColorCodes.GREEN + "✔",
            "Full Circle", "Finish a guided Bazaar flip by claiming the items and the coins.", AchievementCategory),
        new Emblem(nameof(Achievement.Champion), McColorCodes.GOLD + "✮",
            "Champion", "Finish in the top 10 on the weekly flip profit leaderboard.", AchievementCategory),
        new Emblem(nameof(Achievement.Farmer), McColorCodes.GREEN + "✿",
            "Farmer", "Collect over 20,000 of one item in a single tracking period.", AchievementCategory),
        new Emblem(nameof(Achievement.Collector), McColorCodes.AQUA + "✥",
            "Collector", "Collect 50 different item types in a single tracking period.", AchievementCategory),
        new Emblem(nameof(Achievement.Explorer), McColorCodes.YELLOW + "✈",
            "Explorer", "Contribute tracked sessions for 10 different money-making methods.", AchievementCategory),
        new Emblem(nameof(Achievement.Researcher), McColorCodes.DARK_AQUA + "⚗",
            "Researcher", "Contribute 10 hours of valid money-making sessions.", AchievementCategory),
        new Emblem(nameof(Achievement.DungeonMaster), McColorCodes.RED + "⚔",
            "Dungeon Master", "Complete Master Mode Floor VII of the Catacombs.", AchievementCategory),
        new Emblem(nameof(Achievement.DeepPockets), McColorCodes.GREEN + "♔",
            "Deep Pockets I", "Hold 1B coins in your purse.", "Deep Pockets"),
        new Emblem(nameof(Achievement.DeepPocketsTenBillion), McColorCodes.AQUA + "♔",
            "Deep Pockets II", "Hold 10B coins in your purse.", "Deep Pockets"),
        new Emblem(nameof(Achievement.DeepPocketsFiftyBillion), McColorCodes.GOLD + "♔",
            "Deep Pockets III", "Hold 50B coins in your purse.", "Deep Pockets"),
        new Emblem(nameof(Achievement.LowballsTen), McColorCodes.GREEN + "⚖",
            "Deal Maker I", "Complete 10 lowball purchases.", "Completed Lowballs"),
        new Emblem(nameof(Achievement.LowballsFifty), McColorCodes.AQUA + "⚖",
            "Deal Maker II", "Complete 50 lowball purchases.", "Completed Lowballs"),
        new Emblem(nameof(Achievement.LowballsTwoHundred), McColorCodes.LIGHT_PURPLE + "⚖",
            "Deal Maker III", "Complete 200 lowball purchases.", "Completed Lowballs"),
        // --- role based ---
        new Emblem(Moderator, ModeratorSymbol,
            "Moderator", "Available to verified Coflnet moderators.", ModeratorCategory),
        // --- accumulated Premium time (Premium+ time counts towards these too) ---
        new Emblem(PremiumSixMonths, McColorCodes.GREEN + "Ⓟ",
            "6-Month Premium", "Accumulated at least 6 months of Premium or Premium+ time.", PremiumCategory),
        new Emblem(PremiumOneYear, McColorCodes.DARK_GREEN + "Ⓟ",
            "1-Year Premium", "Accumulated at least 1 year of Premium or Premium+ time.", PremiumCategory),
        new Emblem(PremiumTwoYears, McColorCodes.AQUA + "Ⓟ",
            "2-Year Premium", "Accumulated at least 2 years of Premium or Premium+ time.", PremiumCategory),
        new Emblem(PremiumThreeYears, McColorCodes.GOLD + "Ⓟ",
            "3-Year Premium", "Accumulated at least 3 years of Premium or Premium+ time.", PremiumCategory),
        // --- accumulated Premium+ time ---
        new Emblem(PremiumPlusSixMonths, McColorCodes.LIGHT_PURPLE + "✚",
            "6-Month Premium+", "Accumulated at least 6 months of Premium+ time.", PremiumPlusCategory),
        new Emblem(PremiumPlusOneYear, McColorCodes.DARK_PURPLE + "✚",
            "1-Year Premium+", "Accumulated at least 1 year of Premium+ time.", PremiumPlusCategory),
        new Emblem(PremiumPlusTwoYears, McColorCodes.BLUE + "✚",
            "2-Year Premium+", "Accumulated at least 2 years of Premium+ time.", PremiumPlusCategory),
        new Emblem(PremiumPlusThreeYears, McColorCodes.GOLD + "✚",
            "3-Year Premium+", "Accumulated at least 3 years of Premium+ time.", PremiumPlusCategory),
        // --- Pre API purchases ---
        new Emblem(PreApiOnePurchase, McColorCodes.GREEN + "♛",
            "Pre API x1", "Purchased Pre API access at least once.", PreApiCategory),
        new Emblem(PreApiFivePurchases, McColorCodes.AQUA + "♛",
            "Pre API x5", "Purchased Pre API access at least 5 times.", PreApiCategory),
        new Emblem(PreApiTenPurchases, McColorCodes.LIGHT_PURPLE + "♛",
            "Pre API x10", "Purchased Pre API access at least 10 times.", PreApiCategory),
        new Emblem(PreApiTwentyPurchases, McColorCodes.GOLD + "♛",
            "Pre API x20", "Purchased Pre API access at least 20 times.", PreApiCategory),
        // --- tier slots (slot time and Pre API slots also count towards the emblems above) ---
        new Emblem(SlotBundle, McColorCodes.GOLD + "▣",
            "Bundle Buyer", "Purchased a tier slot bundle.", TierSlotCategory),
        new Emblem(SlotsFive, McColorCodes.GREEN + "▤",
            "Slots x5", "Purchased at least 5 tier slots.", TierSlotCategory),
        new Emblem(SlotsTen, McColorCodes.AQUA + "▤",
            "Slots x10", "Purchased at least 10 tier slots.", TierSlotCategory),
        new Emblem(SlotsTwenty, McColorCodes.LIGHT_PURPLE + "▤",
            "Slots x20", "Purchased at least 20 tier slots.", TierSlotCategory),
        new Emblem(SlotsFifty, McColorCodes.GOLD + "▤",
            "Slots x50", "Purchased at least 50 tier slots.", TierSlotCategory),
        // --- account age (granted automatically once the account is old enough) ---
        new Emblem(OneYearVeteran, McColorCodes.GREEN + "✦",
            "One Year Veteran", "Your Coflnet account is at least 1 year old. Thanks for flipping with us!", AccountAgeCategory),
        new Emblem(ThreeYearVeteran, McColorCodes.AQUA + "✶",
            "Three Year Veteran", "Your Coflnet account is at least 3 years old.", AccountAgeCategory),
        new Emblem(FiveYearVeteran, McColorCodes.GOLD + "❂",
            "Five Year Veteran", "Your Coflnet account is at least 5 years old.", AccountAgeCategory),
        new Emblem(nameof(Achievement.NightOwl), McColorCodes.DARK_PURPLE + "☾",
            "Night Owl", "Closed a Bazaar flip between midnight and 4 AM UTC.", MysteryCategory, mysterious: true),
        new Emblem(nameof(Achievement.DiamondHands), McColorCodes.BLUE + "♦",
            "Diamond Hands", "Resold an auction item at a profit after holding it for at least 7 days.", MysteryCategory, mysterious: true),
    };

    public static Emblem GetById(string id)
    {
        return All.FirstOrDefault(e => e.Id == id);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using Coflnet.Sky.ModCommands.Services;

namespace Coflnet.Sky.Commands.MC;

/// <summary>
/// The auction the server last opened for a player and, for the advisor's buy flow, the cheaper ones to try next.
/// Created on first use only, sessions that never open an auction carry none. State changes are decided under
/// a lock, the effects (open, message, hint) run after it is released.
/// <para>
/// Timing assumptions: the mod batches chat 500 ms after the first matching line and the server handles each chat
/// batch on its own task, so Hypixel's reply to an opened auction normally arrives 0.7 to 1 s after the open
/// and the 1 to 3 error lines of one auction land in the same batch (<c>Any(IsError)</c> counts them once).
/// Hence no guard after the first open, a late reply must still advance. After an automatic advance error
/// lines are ignored for <see cref="AdvanceGuard"/>, which only covers batches processed concurrently. A repeat of
/// the same buy command within <see cref="StartDedupe"/> sends no second /viewauction (so there is no
/// duplicate reply to guard against) and a manual Next within <see cref="NextDebounce"/> of an open is a double click.
/// </para>
/// </summary>
public class AuctionOpenWatch
{
    public const string ErrorPrefix = "There was an error with the auction house!";
    public const string NextCommand = "/cofl op buy next";
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);
    /// <summary>After an automatic advance, error lines are ignored this long (batches processed concurrently).</summary>
    public static readonly TimeSpan AdvanceGuard = TimeSpan.FromMilliseconds(400);
    /// <summary>The same buy command within this long of the last start opens nothing again.</summary>
    public static readonly TimeSpan StartDedupe = TimeSpan.FromMilliseconds(1500);
    /// <summary>A manual Next this soon after an open is a double click.</summary>
    public static readonly TimeSpan NextDebounce = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan GoneMemory = TimeSpan.FromMinutes(10);
    public const int MaxGoneRemembered = 50;

    private enum Notice { None, First, Gone, Skipped }

    private sealed record Effects(string HintSeller, AuctionCandidate Open, bool HasMore, Notice Notice, int ExhaustedCount, string BuyCommand);

    private static readonly Effects Nothing = new(null, null, false, Notice.None, 0, "");

    private readonly object sync = new();
    private readonly Func<DateTime> clock;
    private readonly Dictionary<string, DateTime> gone = new();
    private List<AuctionCandidate> candidates = new();
    private int index;
    private AuctionCandidate current;
    private DateTime openedAt;
    private DateTime guardUntil;
    private DateTime startedAt;
    private string buyCommand = "";

    public AuctionOpenWatch(Func<DateTime> clock = null)
    {
        this.clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>True while a chat line could still be the answer to the opened auction.</summary>
    public bool IsWatching { get { lock (sync) return IsOpenInWindow(); } }

    /// <summary>An auction opened outside of the buy flow (a flip click); only the seller can be hinted then.</summary>
    public void Opened(string sellerUuid)
    {
        lock (sync)
        {
            candidates = new List<AuctionCandidate>();
            index = 0;
            buyCommand = "";
            guardUntil = default;
            startedAt = default;
            current = string.IsNullOrEmpty(sellerUuid) ? null : new AuctionCandidate("", sellerUuid, 0);
            openedAt = clock();
        }
    }

    /// <summary>Uuids of auctions that turned out to be gone recently, the lookup skips them.</summary>
    public List<string> GoneUuids()
    {
        lock (sync)
        {
            ForgetExpired();
            return gone.Keys.ToList();
        }
    }

    /// <summary>Opens the first candidate and remembers the others for when it is gone. A repeat of the same command right after is ignored.</summary>
    public void StartBuy(IMinecraftSocket socket, List<AuctionCandidate> found, string command)
    {
        Effects effects;
        lock (sync)
            effects = Begin(found, command);
        Apply(socket, effects);
    }

    /// <summary>Opens the next candidate on request, false when there is none (a double click counts as handled).</summary>
    public bool Next(IMinecraftSocket socket)
    {
        Effects effects;
        bool handled;
        lock (sync)
        {
            var doubleClick = current != null && clock() - openedAt < NextDebounce;
            effects = !doubleClick && index + 1 < candidates.Count ? OpenAt(index + 1, Notice.Skipped, null) : Nothing;
            handled = doubleClick || effects.Open != null;
        }
        Apply(socket, effects);
        return handled;
    }

    /// <summary>Reacts to a chat batch: a purchase ends the flow, the error line moves on to the next candidate.</summary>
    public void OnChat(IMinecraftSocket socket, List<string> batch)
    {
        if (batch == null || !IsWatching)
            return;
        if (batch.Any(IsPurchase))
        {
            Finish();
            return;
        }
        if (!batch.Any(IsError))
            return;
        Effects effects;
        lock (sync)
            effects = OnAuctionGone();
        Apply(socket, effects);
    }

    private Effects Begin(List<AuctionCandidate> found, string command)
    {
        var repeated = command == buyCommand && clock() - startedAt < StartDedupe;
        if (repeated || found.Count == 0)
            return Nothing;
        candidates = found;
        buyCommand = command;
        startedAt = clock();
        return OpenAt(0, Notice.First, null);
    }

    private Effects OnAuctionGone()
    {
        if (!IsOpenInWindow() || clock() < guardUntil)
            return Nothing;
        var seller = current.SellerUuid;
        Remember(current.Uuid);
        current = null;
        if (index + 1 < candidates.Count)
            return OpenAt(index + 1, Notice.Gone, seller);
        return new Effects(seller, null, false, Notice.None, candidates.Count, buyCommand);
    }

    private Effects OpenAt(int position, Notice notice, string hintSeller)
    {
        index = position;
        current = candidates[position];
        openedAt = clock();
        guardUntil = notice == Notice.Gone ? openedAt + AdvanceGuard : default;
        return new Effects(hintSeller, current, position + 1 < candidates.Count, notice, 0, buyCommand);
    }

    private bool IsOpenInWindow() => current != null && clock() - openedAt <= Window;

    private void Remember(string uuid)
    {
        if (string.IsNullOrEmpty(uuid))
            return;
        ForgetExpired();
        gone[uuid] = clock();
        while (gone.Count > MaxGoneRemembered)
            gone.Remove(gone.OrderBy(e => e.Value).First().Key);
    }

    private void ForgetExpired()
    {
        var now = clock();
        foreach (var uuid in gone.Where(e => now - e.Value > GoneMemory).Select(e => e.Key).ToList())
            gone.Remove(uuid);
    }

    private void Finish()
    {
        lock (sync)
        {
            current = null;
            candidates = new List<AuctionCandidate>();
            buyCommand = "";
        }
    }

    private void Apply(IMinecraftSocket socket, Effects effects)
    {
        if (effects.HintSeller != null)
            socket.GetService<ISellerHints>()?.Hint(effects.HintSeller);
        if (effects.Open != null)
            Open(socket, effects);
        if (effects.ExhaustedCount > 0)
            Say(socket, $"§7All {effects.ExhaustedCount} cheapest auctions are gone, run §f{effects.BuyCommand}§7 again for fresh ones");
    }

    private static void Open(IMinecraftSocket socket, Effects effects)
    {
        socket.ExecuteCommand("/viewauction " + effects.Open.Uuid);
        var text = DescribeOpening(socket, effects);
        var parts = new List<ChatPart> { new(MinecraftSocket.COFLNET + text) };
        if (effects.HasMore)
            parts.Add(new ChatPart(" §a[Next]", NextCommand, "Open the next cheapest auction"));
        socket.SendMessage(parts.ToArray());
    }

    private static string DescribeOpening(IMinecraftSocket socket, Effects effects)
    {
        var price = socket.FormatPrice(effects.Open.Price);
        return effects.Notice switch
        {
            Notice.Gone => $"§7That auction is gone, opening the next cheapest: §e{price}",
            Notice.Skipped => $"§7Opening the next cheapest: §e{price}",
            _ => $"§7Opening the cheapest auction: §e{price}"
        };
    }

    private static void Say(IMinecraftSocket socket, string text) => socket.SendMessage(new ChatPart(MinecraftSocket.COFLNET + text));

    private static bool IsPurchase(string line) => StartsWithAfterColors(line, "You purchased");

    /// <summary>The error line, with or without the color code the mod may leave in front.</summary>
    internal static bool IsError(string line) => StartsWithAfterColors(line, ErrorPrefix);

    private static bool StartsWithAfterColors(string line, string prefix)
    {
        if (line == null)
            return false;
        var start = 0;
        while (start + 1 < line.Length && line[start] == '§')
            start += 2;
        return string.CompareOrdinal(line, start, prefix, 0, prefix.Length) == 0;
    }
}

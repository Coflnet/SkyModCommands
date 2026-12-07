using System;
using System.Collections.Generic;
using System.Linq;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerState.Client.Model;
using BlockPos = Coflnet.Sky.Core.BlockPos;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>
/// Highlights the minions an open scan still wants opened, through the mod's <c>highlightBlocks</c>. SkyUserState decides what
/// to highlight (<c>Recommendation.Positions</c>: only on the player's island, only while a scan pass is open), this class only
/// forwards it while the advisor shows that scan. The mod replaces its whole list with every message, so an empty list is sent
/// only after this session sent minion positions, so item-search highlights (<see cref="HighlightItemCommand"/>) are not cleared by
/// a scan that never highlighted. Accepted: a later item-search highlight can be overwritten by a revision bump or the 30 s resend,
/// and the clear after our positions can wipe an item-search highlight sent after ours.
/// </summary>
public class GuideHighlights(IMinecraftSocket socket, Func<DateTime> clock = null)
{
    /// <summary>The mod forgets its list when the world changes (a join), so unchanged positions are sent again after this long.</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(30);
    public const string ScanType = GuideDisplayRenderer.ScanType;
    private string sentKey;
    private long? sentRevision;
    private DateTime sentAt;
    private readonly Func<DateTime> clock = clock ?? (() => DateTime.UtcNow);

    /// <summary>Sends or clears the highlight for the shown focus; resends only when the positions or the revision changed.</summary>
    public void Update(FocusSnapshot snapshot, bool advisorShown)
    {
        Sync(Wanted(snapshot?.Focus, advisorShown), snapshot?.Revision);
    }

    internal void Sync(IReadOnlyList<BlockPos> wanted, long? revision)
    {
        if (wanted.Count == 0)
        {
            ClearIfSent();
            return;
        }
        var key = string.Join(";", wanted.Select(p => $"{p.X},{p.Y},{p.Z}"));
        if (key == sentKey && revision == sentRevision && clock() - sentAt < ResendAfter)
            return;
        socket.Send(Response.Create("highlightBlocks", wanted.ToArray()));
        sentKey = key;
        sentRevision = revision;
        sentAt = clock();
    }

    /// <summary>The positions to highlight: those of a scan focus, and only while the advisor is the shown source.</summary>
    internal static IReadOnlyList<BlockPos> Wanted(Recommendation focus, bool advisorShown)
    {
        if (!advisorShown || focus?.Type != ScanType || focus.Positions == null)
            return [];
        return focus.Positions.Select(p => new BlockPos { X = p.X, Y = p.Y, Z = p.Z }).ToList();
    }

    private void ClearIfSent()
    {
        if (sentKey == null)
            return;
        socket.Send(Response.Create("highlightBlocks", Array.Empty<BlockPos>()));
        sentKey = null;
        sentRevision = null;
    }
}

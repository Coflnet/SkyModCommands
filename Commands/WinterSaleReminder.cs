using System;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;

namespace Coflnet.Sky.Commands.MC;

#nullable enable
/// <summary>
/// Tells free users about the winter sale, at most once per connection.
/// The sale is only for mod users, the website does not announce it and applies the code from the link.
/// Paid tiers are left out: switching a renewing subscription to a higher tier does not take a discount code
/// </summary>
public class WinterSaleReminder
{
    /// <summary>The campaign makes visits from this message recognisable in Matomo</summary>
    internal const string SaleUrl = "https://sky.coflnet.com/premium?code=winter&mtm_campaign=winter-sale-mod";
    /// <summary>The message is shown up to and including January 5th (UTC)</summary>
    internal static readonly DateTime EndsAt = new(2027, 1, 6, 0, 0, 0, DateTimeKind.Utc);
    internal static readonly TimeSpan MinDelay = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(30);

    private readonly IMinecraftSocket socket;
    private readonly Func<Task<AccountTier>> getTier;

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
    /// <summary>Returns a number in [0, 1)</summary>
    internal Func<double> Roll { get; init; } = Random.Shared.NextDouble;

    public WinterSaleReminder(IMinecraftSocket socket, Func<Task<AccountTier>> getTier)
    {
        this.socket = socket;
        this.getTier = getTier;
    }

    /// <summary>
    /// Waits a random time and sends the message if the user has no paid tier by then
    /// </summary>
    public async Task Run(CancellationToken sessionToken)
    {
        if (IsOver())
            return;
        try
        {
            await Delay(MinDelay + (MaxDelay - MinDelay) * Roll(), sessionToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // disconnected before the message was due
        }
        if (socket.IsClosed || IsOver())
            return;
        if (await getTier().ConfigureAwait(false) != AccountTier.NONE)
            return;
        socket.SendMessage(
            $"{MinecraftSocket.COFLNET}{McColorCodes.AQUA}Winter sale for mod users! {McColorCodes.GRAY}Get up to {McColorCodes.GREEN}50% off{McColorCodes.GRAY} premium tiers {McColorCodes.YELLOW}[click]",
            SaleUrl,
            $"Opens the premium page with the code {McColorCodes.AQUA}winter");
    }

    private bool IsOver() => UtcNow() >= EndsAt;
}

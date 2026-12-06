using System;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;

namespace Coflnet.Sky.ModCommands.Services;

public enum GuideSource
{
    Advisor,
    Goals
}

/// <summary>Remembers which source a user wants in HUD slot 3.</summary>
public interface IGuideSourceStore
{
    Task<GuideSource?> Load();
    Task Save(GuideSource source);
}

/// <summary>Remembers whether the user opted in or out of the advisor.</summary>
public interface IGuideChoiceStore
{
    Task<GuideChoice> LoadChoice();
    Task SaveChoice(GuideChoice choice);
}

/// <summary>
/// Per user setting (<see cref="SettingsKey"/>) next to the goals, holding the source and the opt-in choice.
/// Read once per session, both parts share the read and writes keep the part they do not change.
/// </summary>
public class SettingsGuideSourceStore : IGuideSourceStore, IGuideChoiceStore
{
    public const string SettingsKey = "guideSlot";
    private readonly IMinecraftSocket socket;
    private readonly object sync = new();
    private Task<Stored> read;
    private string readFor;

    private readonly Func<string, Task<Stored>> reader;
    private readonly Func<string, Stored, Task> writer;

    public SettingsGuideSourceStore(IMinecraftSocket socket)
    {
        this.socket = socket;
        reader = userId => socket.GetService<SettingsService>().GetCurrentValue(userId, SettingsKey, () => new Stored());
        writer = (userId, stored) => socket.GetService<SettingsService>().UpdateSetting(userId, SettingsKey, stored);
    }

    /// <summary>For tests: the settings access is replaced.</summary>
    internal SettingsGuideSourceStore(IMinecraftSocket socket, Func<string, Task<Stored>> reader, Func<string, Stored, Task> writer)
    {
        this.socket = socket;
        this.reader = reader;
        this.writer = writer;
    }

    public async Task<GuideSource?> Load()
    {
        var (_, stored) = await Read();
        return Enum.TryParse<GuideSource>(stored.Source, true, out var source) ? source : null;
    }

    public async Task<GuideChoice> LoadChoice()
    {
        var (_, stored) = await Read();
        return Enum.TryParse<GuideChoice>(stored.Advisor, true, out var choice) ? choice : GuideChoice.Unset;
    }

    public async Task Save(GuideSource source)
    {
        var (userId, stored) = await Read();
        stored.Source = source.ToString();
        await Write(userId, stored);
    }

    public async Task SaveChoice(GuideChoice choice)
    {
        var (userId, stored) = await Read();
        stored.Advisor = choice.ToString();
        await Write(userId, stored);
    }

    /// <summary>The cached read belongs to the account it was made for; a changed account reads again.</summary>
    private async Task<(string UserId, Stored Stored)> Read()
    {
        var userId = socket.UserId;
        Task<Stored> task;
        lock (sync)
        {
            if (read == null || readFor != userId)
            {
                readFor = userId;
                read = ReadFromSettings(userId);
            }
            task = read;
        }
        return (userId, await task);
    }

    private async Task<Stored> ReadFromSettings(string userId)
    {
        try
        {
            if (userId == null)
                return new Stored();
            return await reader(userId) ?? new Stored();
        }
        catch
        {
            // a failed read is not cached, the next call asks again
            lock (sync)
                if (readFor == userId)
                    read = null;
            throw;
        }
    }

    private Task Write(string userId, Stored stored)
    {
        if (userId == null)
            return Task.CompletedTask;
        return writer(userId, stored);
    }

    public class Stored
    {
        public string Source { get; set; }
        /// <summary>"On" or "Off", missing when the user never chose.</summary>
        public string Advisor { get; set; }
    }
}

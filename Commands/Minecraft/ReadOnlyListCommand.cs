using System.Collections.Generic;
using System.Linq;
using System;
using System.Threading.Tasks;
using Coflnet.Sky.ModCommands.Dialogs;
using Newtonsoft.Json;
using Coflnet.Sky.Commands.Shared;

namespace Coflnet.Sky.Commands.MC;

public abstract class ReadOnlyListCommand<T> : McCommand
{
    public override bool IsPublic => true;
    protected virtual int HidetopWithoutPremium => 0;
    protected Dictionary<string, Func<IEnumerable<T>, IOrderedEnumerable<T>>> sorters = new Dictionary<string, Func<IEnumerable<T>, IOrderedEnumerable<T>>>();
    protected virtual async Task<bool> CanRun(MinecraftSocket socket, string args)
    {
        if (MinimumTier == AccountTier.PREMIUM)
            return await socket.RequirePremium();
        if (MinimumTier == AccountTier.PREMIUM_PLUS)
            return await socket.ReguirePremPlus();
        return true;
    }
    protected virtual AccountTier MinimumTier => AccountTier.NONE;
    public override async Task Execute(MinecraftSocket socket, string args)
    {
        if (!await CanRun(socket, args))
        {
            return;
        }
        var arguments = JsonConvert.DeserializeObject<string>(args);
        var title = GetTitle(arguments);
        if (arguments.ToLower() == "help")
        {
            PrintHelp(socket);
            return;
        }
        var elements = (await GetElements(socket, arguments)).ToList();
        if (sorters.TryGetValue(arguments.Split(' ')[0], out var sorter))
        {
            elements = sorter(elements).ToList();
            arguments = RemoveSortArgument(arguments);
        }
        arguments = RemoveNonPageArguments(arguments);
        elements = FilterElementsForProfile(socket, elements).ToList();
        var allElements = elements;
        if (!int.TryParse(arguments, out int page) && arguments.Length > 1)
        {
            // search
            elements = Search(elements, arguments).ToList();
        }
        if (page < 0)
            page = elements.Count / PageSize + page;
        if (page == 0)
            page = 1;
        var toDisplay = elements.Skip((page - 1) * PageSize).Take(PageSize);
        var totalPages = elements.Count / PageSize + 1;
        DialogBuilder dialog = PrintResult(socket, title, page, toDisplay, totalPages);
        if (toDisplay.Count() == 0)
            dialog.MsgLine(NoMatchText);
        PrintSumary(socket, dialog, elements, toDisplay, allElements);
        socket.SendMessage(dialog.Build());
    }

    protected virtual void PrintHelp(MinecraftSocket socket)
    {
        socket.Dialog(db => db.MsgLine(Title).MsgLine($"Usage: {McColorCodes.AQUA}/cofl {Slug} {McColorCodes.GOLD}[sort] {McColorCodes.AQUA}[search|page] ")
                        .If(() => sorters.Count > 0, db => db.MsgLine($"Sort options: {McColorCodes.GOLD}" + string.Join($"{McColorCodes.GRAY}, {McColorCodes.GOLD}", sorters.Keys))));
    }

    protected virtual DialogBuilder PrintResult(MinecraftSocket socket, string title, int page, IEnumerable<T> toDisplay, int totalPages)
    {
        return DialogBuilder.New.MsgLine($"{title} (page {page}/{totalPages})", GetPageCommand(title, page + 1), $"Click to go to next page ({page + 1})")
        .ForEach(toDisplay, (db, elem, i) =>
        {
            if (HidetopWithoutPremium > 0 && page <= 1 && i <= HidetopWithoutPremium && !socket.sessionLifesycle.TierManager.HasAtLeast(AccountTier.STARTER_PREMIUM))
            {
                db.MsgLine($"Top {HidetopWithoutPremium} require starter premium to see");
            }
            else
                Format(socket, db, elem);
        });
    }

    protected virtual string GetPageCommand(string title, int page) => $"/cofl {Slug} {page}";

    protected virtual string NoMatchText => "No elements found";

    protected virtual string RemoveSortArgument(string arguments)
    {
        if (arguments.Split(' ').Length == 1)
            return "";
        arguments = arguments.Split(' ').Skip(1).Aggregate((a, b) => a + " " + b);
        return arguments;
    }

    /// <summary>Removes arguments that are neither the page nor a search, e.g. a day count.</summary>
    protected virtual string RemoveNonPageArguments(string arguments) => arguments;

    protected virtual void PrintSumary(MinecraftSocket socket, DialogBuilder db, IEnumerable<T> elements, IEnumerable<T> toDisplay)
    {
    }

    /// <summary>
    /// Summary hook that also gets the elements before the search was applied, defaults to the filtered summary
    /// </summary>
    protected virtual void PrintSumary(MinecraftSocket socket, DialogBuilder db, IEnumerable<T> elements, IEnumerable<T> toDisplay, IEnumerable<T> unfilteredElements)
    {
        PrintSumary(socket, db, elements, toDisplay);
    }

    /// <summary>Applies a search argument, defaults to a substring match on <see cref="GetSearchText"/></summary>
    protected virtual IEnumerable<T> Search(IEnumerable<T> elements, string query)
    {
        var lower = query.ToLower();
        return elements.Where(e => GetSearchText(e).ToLower().Contains(lower));
    }

    protected virtual IEnumerable<T> FilterElementsForProfile(MinecraftSocket socket, IEnumerable<T> elements)
    {
        return elements;
    }
    protected virtual string GetTitle(string arguments)
    {
        return Title;
    }
    protected abstract Task<IEnumerable<T>> GetElements(MinecraftSocket socket, string val);
    protected abstract void Format(MinecraftSocket socket, DialogBuilder db, T elem);
    protected abstract string GetId(T elem);
    /// <summary>Text a search argument is matched against, defaults to <see cref="GetId"/></summary>
    protected virtual string GetSearchText(T elem) => GetId(elem);
    protected virtual string Title => "Elements";
    protected virtual int PageSize => 14;
}

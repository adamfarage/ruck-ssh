using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using RuckSsh.Models;

namespace RuckSsh.ViewModels;

/// <summary>A piece of the item name; Hit = matched by the query (drawn highlighted).</summary>
public record NameRun(string Text, bool Hit);

public record QuickConnectItem(string Group, string Name, string Detail, HostNode? Host, string? AdHoc)
{
    public IReadOnlyList<NameRun> Runs { get; init; } = [new(Name, false)];

    /// <summary>Set in snippet mode: the command Enter sends to the active tab.</summary>
    public string? Snippet { get; init; }
}

public partial class QuickConnectViewModel : ObservableObject
{
    private const int RecentCount = 5;

    /// <summary>Recent entries for ad hoc targets are stored as "ssh:&lt;text as typed&gt;".</summary>
    public const string AdHocPrefix = "ssh:";
    private readonly List<QuickConnectItem> _all;
    private readonly IReadOnlyList<string> _recent;
    private readonly HostNode? _tabHost;
    private readonly List<QuickConnectItem> _snippets;
    private readonly string _hostFooter;

    public QuickConnectViewModel(MainViewModel main)
    {
        var saved = main.SavedHosts().Select(h => new QuickConnectItem("SAVED", h.Name, WithTags($"{h.Parent?.PathText ?? "Root"} · {SshCommand.Target(h)}", h), h, null)).ToList();
        var tailnet = main.Tailnet.Children.OfType<HostNode>().Select(h => new QuickConnectItem("TAILNET", h.Name, WithTags(h.Detail ?? h.HostName, h), h, null)).ToList();
        var netbird = main.NetBirdFolder.Children.OfType<HostNode>().Select(h => new QuickConnectItem("NETBIRD", h.Name, WithTags(h.Detail ?? h.HostName, h), h, null)).ToList();
        _all = saved.Concat(tailnet).Concat(netbird).ToList();
        _recent = main.Recent;
        _hostFooter = $"Searching {saved.Count} saved hosts · {tailnet.Count} tailnet nodes" + (netbird.Count > 0 ? $" · {netbird.Count} NetBird peers" : "");
        _footer = _hostFooter;

        _tabHost = main.SelectedTab?.Host;
        _snippets = SshCommand.Snippets(_tabHost)
            .Select(line => new QuickConnectItem("SNIPPETS", line, "", null, null) { Snippet = line })
            .ToList();

        View = CollectionViewSource.GetDefaultView(Results);
        View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(QuickConnectItem.Group)));
        Filter();
    }

    public ObservableCollection<QuickConnectItem> Results { get; } = new();
    public ICollectionView View { get; }

    [ObservableProperty] private string _footer;
    [ObservableProperty] private string _query = "";
    [ObservableProperty] private QuickConnectItem? _selected;

    /// <summary>Shown above the list in snippet mode when there is nothing to send to.</summary>
    [ObservableProperty] private string? _hint;

    partial void OnQueryChanged(string value) => Filter();

    private void Filter()
    {
        Results.Clear();
        var q = Query.Trim();
        Hint = null;
        Footer = _hostFooter;
        if (q.StartsWith('>'))
        {
            FilterSnippets(q[1..].Trim());
        }
        else if (q.Length == 0)
        {
            var recent = _recent
                .Select(key => key.StartsWith(AdHocPrefix)
                    ? new QuickConnectItem("RECENT", $"ssh {key[AdHocPrefix.Length..]}", "Ad hoc, as typed", null, key[AdHocPrefix.Length..])
                    : _all.FirstOrDefault(i => i.Host!.PathText == key))
                .OfType<QuickConnectItem>()
                .Take(RecentCount)
                .ToList();
            foreach (var item in recent) Results.Add(item with { Group = "RECENT" });
            foreach (var item in _all.Except(recent)) Results.Add(item);
        }
        else
        {
            var matches = _all
                .Select(item => (Item: item, Match: Match(item, q)))
                .Where(x => x.Match is not null)
                .OrderBy(x => x.Item.Group == "SAVED" ? 0 : 1)
                .ThenByDescending(x => x.Match!.Value.Score)
                .ThenBy(x => x.Item.Name.Length);
            foreach (var (item, match) in matches) Results.Add(item with { Runs = match!.Value.Runs });
            Results.Add(new QuickConnectItem("AD HOC", $"ssh {q}", "Connect to it exactly as typed", null, q));
        }
        Selected = Results.FirstOrDefault();
    }

    /// <summary>The host's tags (its own and its folders') at the end of the detail line, so the detail match finds them too.</summary>
    private static string WithTags(string detail, HostNode host)
    {
        var tags = SshCommand.Tags(host);
        return tags.Count == 0 ? detail : $"{detail} · #{string.Join(" #", tags)}";
    }

    /// <summary>"&gt;" mode: the active tab's snippets, fuzzy matched like host names, in saved order when the query is empty.</summary>
    private void FilterSnippets(string q)
    {
        if (_tabHost is null)
        {
            Hint = "Snippets are sent to the active tab. Select a saved, tailnet or NetBird host's tab first.";
            return;
        }
        Footer = $"Snippets for {_tabHost.Name} · Enter sends one to the active tab";
        if (_snippets.Count == 0)
        {
            Hint = $"No snippets for {_tabHost.Name}. Add them in its settings or a folder's.";
            return;
        }
        var matches = _snippets
            .Select(item => (Item: item, Match: q.Length == 0 ? ((int Score, IReadOnlyList<NameRun> Runs)?)(0, item.Runs) : Match(item, q)))
            .Where(x => x.Match is not null)
            .OrderByDescending(x => x.Match!.Value.Score);
        foreach (var (item, match) in matches) Results.Add(item with { Runs = match!.Value.Runs });
    }

    /// <summary>Fuzzy: the query's letters appear in the name in order. Runs of letters and word starts score higher.
    /// Falls back to a plain substring of the detail line (folder, user@host, os · tags, #tags), without highlight.</summary>
    private static (int Score, IReadOnlyList<NameRun> Runs)? Match(QuickConnectItem item, string query)
    {
        var name = item.Name;
        var hits = new bool[name.Length];
        int score = 0, from = 0, last = -2;
        foreach (var c in query)
        {
            var i = name.IndexOf(c.ToString(), from, StringComparison.OrdinalIgnoreCase);
            if (i < 0)
                return item.Detail.Contains(query, StringComparison.OrdinalIgnoreCase) ? (0, [new NameRun(name, false)]) : null;
            score += i == last + 1 ? 3 : 1;
            if (i == 0 || !char.IsLetterOrDigit(name[i - 1])) score += 2;
            hits[i] = true;
            last = i;
            from = i + 1;
        }

        var runs = new List<NameRun>();
        for (int start = 0, end; start < name.Length; start = end)
        {
            for (end = start + 1; end < name.Length && hits[end] == hits[start]; end++) { }
            runs.Add(new NameRun(name[start..end], hits[start]));
        }
        return (score + 100, runs);
    }
}

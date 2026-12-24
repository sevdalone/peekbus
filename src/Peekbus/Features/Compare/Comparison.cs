using Peekbus.Features.Bus;

namespace Peekbus.Features.Compare;

public sealed record Difference(string Name, string Icon, string What, string Left, string Right, bool IsHeading = false, bool IsMissingLeft = false, bool IsMissingRight = false)
{
    public static Difference Heading(string name, int count) => new(name, "inbox", count.ToString("N0"), "", "", true);
    public bool IsRow => !IsHeading;
    public string Spoken => IsHeading ? $"{Name}, {What}" : $"{Name}, {What}: {Left}, {Right}";
}

public sealed record Comparison(IReadOnlyList<Difference> Missing, IReadOnlyList<Difference> Changed, int Same)
{
    private const string There = "Exists";
    private const string Gone = "Missing";

    public int Count => Missing.Count + Changed.Count;

    public static Comparison Between(IReadOnlyList<Described> left, IReadOnlyList<Described> right, StringComparer names)
    {
        var (ours, theirs) = (ByKey(left), ByKey(right));
        var (ourChildren, theirChildren) = (Children(left), Children(right));
        var missing = new List<Difference>();
        var changed = new List<Difference>();
        var same = 0;
        foreach (var (key, one) in ours)
        {
            if (!theirs.TryGetValue(key, out var other))
            {
                if (HasParent(one, theirs)) missing.Add(new Difference(one.Name, one.Icon, What(one, ourChildren), There, Gone, IsMissingRight: true));
                continue;
            }
            var before = changed.Count;
            var values = other.Settings.ToDictionary(s => s.Name, s => s.Value);
            foreach (var setting in one.Settings)
            {
                var value = values.Remove(setting.Name, out var found) ? found : Described.Unset;
                if (value != setting.Value) changed.Add(new Difference(one.Name, one.Icon, setting.Name, setting.Value, value));
            }
            changed.AddRange(other.Settings.Where(s => values.ContainsKey(s.Name)).Select(s => new Difference(one.Name, one.Icon, s.Name, Described.Unset, s.Value)));
            if (changed.Count == before) same++;
        }
        missing.AddRange(theirs.Where(t => !ours.ContainsKey(t.Key) && HasParent(t.Value, ours)).Select(t => new Difference(t.Value.Name, t.Value.Icon, What(t.Value, theirChildren), Gone, There, IsMissingLeft: true)));
        return new Comparison(
            [.. missing.OrderBy(d => d.IsMissingLeft).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.What, StringComparer.Ordinal)],
            [.. changed.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)], same);

        Dictionary<string, Described> ByKey(IReadOnlyList<Described> all) => all.DistinctBy(Key, names).ToDictionary(Key, names);
        bool HasParent(Described one, Dictionary<string, Described> side) => one.Parent.Length == 0 || side.ContainsKey(one.Parent);
        Dictionary<string, int> Children(IReadOnlyList<Described> all) => all.Where(d => d.Parent.Length > 0).CountBy(d => d.Parent, names).ToDictionary(names);
        string What(Described one, Dictionary<string, int> side) => side.GetValueOrDefault(Key(one)) switch
        {
            0 => one.What,
            1 => $"{one.What} with 1 subscription",
            var children => $"{one.What} with {children} subscriptions",
        };
    }

    public static string Key(Described one) => $"{one.What}\n{one.Name}";

    public IReadOnlyList<Difference> Rows(string filter)
    {
        var text = filter.Trim();
        bool Fits(Difference row) => text.Length == 0 || row.Name.Contains(text, StringComparison.OrdinalIgnoreCase);
        List<Difference> missing = [.. Missing.Where(Fits)];
        List<Difference> changed = [.. Changed.Where(Fits)];
        return
        [
            .. missing.Count > 0 ? [Difference.Heading("Only in one of them", missing.Count), .. missing] : Array.Empty<Difference>(),
            .. changed.Count > 0 ? [Difference.Heading("Set differently", changed.Count), .. changed] : Array.Empty<Difference>(),
        ];
    }

    public string Summary => $"{(Count == 1 ? "1 difference" : $"{Count:N0} differences")}, {Same:N0} the same";
}

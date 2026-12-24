using Peekbus.Features.Bus;

namespace Peekbus.Features.Alerts;

public sealed record Rise(BusEntity Entity, long Added);

public sealed record DeadLetterAlert(IReadOnlyList<Rise> Rises)
{
    public long Total => Rises.Sum(r => r.Added);
    public BusEntity Worst => Rises[0].Entity;
    public string Text => $"{Added(Rises[0].Added)} in {Name(Worst)}{Rises.Count switch
    {
        1 => "",
        2 => $" and {Rises[1].Added:N0} in {Name(Rises[1].Entity)}",
        _ => $" and {Rises.Skip(1).Sum(r => r.Added):N0} in {Rises.Count - 1} other places",
    }}.";

    private static string Added(long count) => count == 1 ? "1 new dead letter" : $"{count:N0} new dead letters";
    private static string Name(BusEntity entity) => entity.Kind == EntityKind.Subscription ? $"{entity.ShortTopic} / {entity.Name}" : entity.ShortName;
}

public sealed class DeadLetterWatch
{
    private readonly Dictionary<string, long> _known = [];
    private readonly Dictionary<string, long> _lower = [];
    private readonly Dictionary<string, Rise> _open = [];
    private bool _hasRead;

    public int Least { get; private set; }
    public bool IsOn => Least > 0;
    public DeadLetterAlert? Alert => _open.Count == 0 ? null : new([.. _open.Values.OrderByDescending(r => r.Added)]);

    public void Start(int least)
    {
        Least = least;
        if (!IsOn) _open.Clear();
    }

    public void Forget()
    {
        _known.Clear();
        _lower.Clear();
        _open.Clear();
        _hasRead = false;
    }

    public void Seen(string key) => _open.Remove(key);

    public void Dismiss() => _open.Clear();

    private long Settled(string key, long now)
    {
        var known = _known.GetValueOrDefault(key);
        if (now >= known)
        {
            _lower.Remove(key);
            return known;
        }
        if (_lower.Remove(key, out var lower)) return Math.Min(lower, now);
        _lower[key] = now;
        return known;
    }

    public bool Read(IReadOnlyList<BusEntity> entities)
    {
        var hasRisen = false;
        var present = new HashSet<string>();
        foreach (var entity in entities)
        {
            if (!entity.HoldsMessages) continue;
            present.Add(entity.Key);
            var now = entity.DeadLetters;
            var before = Settled(entity.Key, now);
            if (!_hasRead || !IsOn)
            {
                _known[entity.Key] = now;
                continue;
            }
            if (now - before < Least)
            {
                _known[entity.Key] = before;
                if (before == 0 && now == 0) _open.Remove(entity.Key);
                continue;
            }
            _known[entity.Key] = now;
            _open[entity.Key] = new Rise(entity, now - before + (_open.GetValueOrDefault(entity.Key)?.Added ?? 0));
            hasRisen = true;
        }
        foreach (var gone in _known.Keys.Where(k => !present.Contains(k)).ToList())
        {
            _known.Remove(gone);
            _lower.Remove(gone);
            _open.Remove(gone);
        }
        _hasRead = true;
        return hasRisen;
    }
}

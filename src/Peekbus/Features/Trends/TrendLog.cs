using Peekbus.Features.Bus;

namespace Peekbus.Features.Trends;

public sealed class TrendLog
{
    public const int Most = 180;
    public const int MostInAll = 250_000;
    private const int Fewest = 24;

    private sealed class Line
    {
        public List<Reading> Readings { get; } = [];
        public int Taken { get; set; }
    }

    private readonly Dictionary<(EntityKind, string), Line> _lines = [];

    public void Read(IReadOnlyList<BusEntity> entities, DateTimeOffset now)
    {
        var most = Math.Clamp(MostInAll / Math.Max(1, entities.Count), Fewest, Most);
        foreach (var entity in entities)
        {
            if (!entity.HoldsMessages) continue;
            if (!_lines.TryGetValue((entity.Kind, entity.Key), out var line)) _lines[(entity.Kind, entity.Key)] = line = new Line();
            Add(line.Readings, new Reading(now, entity.DeadLetters, entity.Active), most);
            line.Taken++;
        }
        if (_lines.Count <= entities.Count) return;
        var known = entities.Select(e => (e.Kind, e.Key)).ToHashSet();
        foreach (var gone in _lines.Keys.Where(k => !known.Contains(k)).ToList()) _lines.Remove(gone);
    }

    private static void Add(List<Reading> readings, Reading next, int most)
    {
        if (readings.Count > 1 && IsSame(readings[^1], next) && IsSame(readings[^2], next)) readings.RemoveAt(readings.Count - 1);
        readings.Add(next);
        if (readings.Count <= most) return;
        var last = readings.Count - 1;
        var kept = readings.Where((_, i) => i == last || i % 2 == 0).ToList();
        readings.Clear();
        readings.Capacity = kept.Count;
        readings.AddRange(kept);
    }

    private static bool IsSame(Reading one, Reading other) => one.DeadLetters == other.DeadLetters && one.Active == other.Active;

    public Trend? Of(BusEntity? entity, Shelf shelf) =>
        entity is not null && _lines.TryGetValue((entity.Kind, entity.Key), out var line) ? new Trend([.. line.Readings], line.Taken, shelf, entity.OnlyShelf) : null;

    public void Forget() => _lines.Clear();
}

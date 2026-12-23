using CommunityToolkit.Mvvm.ComponentModel;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Entities;

public sealed partial class EntityRow(string key, string name, string icon, int depth) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DeadText), nameof(Spoken))]
    private long _dead;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DeadText), nameof(Spoken))]
    private BusEntity? _entity;

    public string Key { get; } = key;
    public string Name { get; } = name;
    public string Icon { get; } = icon;
    public Avalonia.Thickness Indent { get; } = new(8 + depth * 18, 0, 10, 0);
    public bool IsHeading => Icon.Length == 0;
    public bool IsEntity => !IsHeading;
    public string DeadText => Dead > 0 ? $"{Dead:N0}{(Entity?.MayHoldMore(Shelf.DeadLetters) == true ? "+" : "")}" : "";
    public string Spoken => Dead > 0 ? $"{Name}, {DeadText} dead letters" : Name;
}

public sealed partial class EntityTreeViewModel : ObservableObject
{
    private readonly HashSet<string> _opened = [];
    private IReadOnlyList<BusEntity> _entities = [];

    [ObservableProperty]
    private IReadOnlyList<EntityRow> _rows = [];

    [ObservableProperty]
    private EntityRow? _selected;

    [ObservableProperty]
    private string _filter = "";

    [ObservableProperty]
    private bool _foundNothing;

    public event Action<BusEntity>? Opened;

    partial void OnFilterChanged(string value) => Rebuild();

    partial void OnSelectedChanged(EntityRow? value)
    {
        if (value?.Entity is { } entity) Opened?.Invoke(entity);
    }

    public void Show(IReadOnlyList<BusEntity> entities)
    {
        if (_entities.Count == 0)
            foreach (var topic in entities.Where(e => e.Kind == EntityKind.Subscription && e.DeadLetters > 0)) _opened.Add(topic.Topic);
        _entities = entities;
        Rebuild();
    }

    public void Clear()
    {
        _opened.Clear();
        _entities = [];
        Filter = "";
        Rebuild();
    }

    public void Select(BusEntity entity)
    {
        if (entity.Kind == EntityKind.Subscription && _opened.Add(entity.Topic)) Rebuild();
        if (Filter.Length > 0 && Rows.All(r => r.Key != entity.Key)) Filter = "";
        Selected = Rows.FirstOrDefault(r => r.Key == entity.Key && r.IsEntity);
    }

    public void Toggle(EntityRow row)
    {
        if (row.Entity is not { Kind: EntityKind.Topic } topic || Filter.Length > 0) return;
        if (!_opened.Remove(topic.Name)) _opened.Add(topic.Name);
        Rebuild();
    }

    public void SetOpen(EntityRow row, bool open)
    {
        if (row.Entity is { Kind: EntityKind.Topic } topic && _opened.Contains(topic.Name) != open) Toggle(row);
    }

    private void Rebuild()
    {
        var known = Rows.Where(r => r.IsEntity).ToDictionary(r => (r.Key, r.Icon));
        var rows = new List<EntityRow>(_entities.Count + 2);
        var subscriptions = _entities.Where(e => e.Kind == EntityKind.Subscription).ToLookup(e => e.Topic);
        var topics = new List<EntityRow>();
        foreach (var topic in _entities.Where(e => e.Kind == EntityKind.Topic))
        {
            var children = subscriptions[topic.Name].ToList();
            var matches = Matches(topic) ? children : children.Where(Matches).ToList();
            if (Filter.Length > 0 && matches.Count == 0 && !Matches(topic)) continue;
            var open = Filter.Length > 0 || _opened.Contains(topic.Name);
            topics.Add(Row(topic, open ? "chevron-down" : "chevron-right", 0, open ? 0 : children.Sum(c => c.DeadLetters)));
            if (open) topics.AddRange(matches.Select(s => Row(s, "git-branch", 1, s.DeadLetters)));
        }
        var queues = _entities.Where(e => e.Kind == EntityKind.Queue && Matches(e)).Select(q => Row(q, "inbox", 0, q.DeadLetters)).ToList();
        if (topics.Count > 0) rows.AddRange([new EntityRow("topics", "Topics", "", 0), .. topics]);
        if (queues.Count > 0) rows.AddRange([new EntityRow("queues", "Queues", "", 0), .. queues]);
        FoundNothing = rows.Count == 0 && Filter.Length > 0;
        if (rows.Select(r => (r.Key, r.Icon)).SequenceEqual(Rows.Select(r => (r.Key, r.Icon)))) return;
        var selected = Selected?.Key;
        Rows = rows;
        Selected = rows.FirstOrDefault(r => r.Key == selected && r.IsEntity);

        EntityRow Row(BusEntity entity, string icon, int depth, long dead)
        {
            var row = known.GetValueOrDefault((entity.Key, icon)) ?? new EntityRow(entity.Key, entity.Name, icon, depth);
            row.Entity = entity;
            row.Dead = dead;
            return row;
        }
    }

    private bool Matches(BusEntity entity) => Filter.Length == 0 || entity.Name.Contains(Filter.Trim(), StringComparison.OrdinalIgnoreCase);
}

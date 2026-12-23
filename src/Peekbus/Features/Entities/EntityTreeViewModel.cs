using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Platform;

namespace Peekbus.Features.Entities;

public sealed partial class EntityRow(string id, string name, string context, string icon, int depth) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DeadText), nameof(Spoken))]
    private long _dead;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Spoken))]
    private string _activeText = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DeadText), nameof(Spoken))]
    private BusEntity? _entity;

    public string Id { get; } = id;
    public string Key => Entity?.Key ?? "";
    public string Name { get; } = name;
    public string Context { get; } = context;
    public string Icon { get; } = icon;
    public Avalonia.Thickness Indent { get; } = new(8 + depth * 18, 0, 10, 0);
    public bool HasContext => Context.Length > 0 && IsEntity;
    public string Count => IsHeading ? Context : "";
    public double Height => HasContext ? 44 : 28;
    public bool IsHeading => Icon.Length == 0;
    public bool IsEntity => !IsHeading;
    public string DeadText => Dead > 0 ? $"{Dead:N0}{(Entity?.MayHoldMore(Shelf.DeadLetters) == true ? "+" : "")}" : "";
    public string Spoken => string.Join(", ", new[] { Name, Context, Dead > 0 ? $"{DeadText} dead letters" : "", ActiveText.Length > 0 ? $"{ActiveText} active" : "" }.Where(p => p.Length > 0));
}

public sealed partial class EntityTreeViewModel(AppFolder folder) : ObservableObject
{
    private const string ViewFile = "view.json";
    private const int LargeNamespace = 25;
    private const int AttentionLimit = 8;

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

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SortsByName), nameof(SortsByDeadLetters), nameof(SortsByActive), nameof(SortText))]
    private EntitySort _sort = folder.Read(ViewFile, EntityViewJson.Default.EntityView)?.Sort ?? EntitySort.Name;

    public bool SortsByName => Sort == EntitySort.Name;
    public bool SortsByDeadLetters => Sort == EntitySort.DeadLetters;
    public bool SortsByActive => Sort == EntitySort.Active;
    public string SortText => Sort switch
    {
        EntitySort.DeadLetters => "Sorted by most dead letters",
        EntitySort.Active => "Sorted by most active messages",
        _ => "Sorted by name",
    };

    [RelayCommand]
    private void SortBy(EntitySort sort)
    {
        if (Sort == sort) return;
        Sort = sort;
        folder.Write(ViewFile, new EntityView(sort), EntityViewJson.Default.EntityView);
        Rebuild();
        Sorted?.Invoke();
    }

    public event Action<BusEntity>? Opened;
    public event Action? Sorted;
    public event Action<BusEntity>? Hovered;
    public event Action<EntityRow>? Revealed;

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
        if (Selected is { Entity: { } current } && current.Key == entity.Key && current.Kind == entity.Kind) return;
        Selected = Rows.FirstOrDefault(r => r.Key == entity.Key && r.IsEntity);
        if (Selected is not null) Revealed?.Invoke(Selected);
    }

    public void Hover(EntityRow row)
    {
        if (row.Entity is { HoldsMessages: true } entity) Hovered?.Invoke(entity);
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
        var known = Rows.ToDictionary(r => r.Id);
        var subscriptions = _entities.Where(e => e.Kind == EntityKind.Subscription).ToLookup(e => e.Topic);
        var shared = SharedPrefix(_entities.Select(e => e.Path).Where(p => p.Length > 0).Distinct().ToList());
        var repeated = _entities.Where(e => e.Kind != EntityKind.Subscription).GroupBy(e => (e.Kind, e.ShortName.ToLowerInvariant())).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var topics = new List<EntityRow>();
        var topicCount = 0;
        foreach (var topic in _entities.Where(e => e.Kind == EntityKind.Topic).OrderByDescending(t => subscriptions[t.Name].Sum(Weight)).ThenBy(e => e.ShortName, StringComparer.OrdinalIgnoreCase))
        {
            var children = subscriptions[topic.Name].OrderByDescending(Weight).ToList();
            var matches = Matches(topic) ? children : children.Where(Matches).ToList();
            if (Filter.Length > 0 && matches.Count == 0 && !Matches(topic)) continue;
            topicCount++;
            var open = Filter.Length > 0 || _opened.Contains(topic.Name);
            topics.Add(Row("topic", topic, Context(topic), open ? "chevron-down" : "chevron-right", 0, open ? 0 : children.Sum(c => c.DeadLetters), open ? 0 : children.Sum(c => c.Active)));
            if (open) topics.AddRange(matches.Select(s => Row("topic", s, s.Route, "git-branch", 1, s.DeadLetters, s.Active)));
        }
        var queues = _entities.Where(e => e.Kind == EntityKind.Queue && Matches(e)).OrderByDescending(Weight).ThenBy(e => e.ShortName, StringComparer.OrdinalIgnoreCase)
            .Select(q => Row("queue", q, Context(q), "inbox", 0, q.DeadLetters, q.Active)).ToList();
        var attention = _entities.Count <= LargeNamespace || Filter.Length > 0 || !SortsByName ? [] : _entities.Where(e => e is { HoldsMessages: true, DeadLetters: > 0 })
            .OrderByDescending(e => e.DeadLetters).ThenBy(e => e.Key, StringComparer.Ordinal).Take(AttentionLimit)
            .Select(e => Row("attention", e, e.Kind == EntityKind.Subscription ? e.ShortTopic : Context(e), e.Kind == EntityKind.Subscription ? "git-branch" : "inbox", 0, e.DeadLetters, e.Active)).ToList();
        List<EntityRow> rows = [.. Section("Most dead letters", attention, 0), .. Section("Queues", queues, queues.Count), .. Section(_entities.Any(e => e.IsRabbit) ? "Exchanges" : "Topics", topics, topicCount)];
        FoundNothing = rows.Count == 0 && Filter.Length > 0;
        if (rows.Select(Shape).SequenceEqual(Rows.Select(Shape))) return;
        var selected = Selected;
        var entity = selected?.Entity;
        Rows = rows;
        Selected = rows.FirstOrDefault(r => r.Id == selected?.Id)
            ?? rows.FirstOrDefault(r => entity is not null && r.Entity?.Key == entity.Key && r.Entity.Kind == entity.Kind);

        IEnumerable<EntityRow> Section(string title, List<EntityRow> content, int count) =>
            content.Count == 0 ? [] : content.Prepend(new EntityRow($"section {title}", title, count > 0 ? count.ToString("N0") : "", "", 0));

        string Context(BusEntity entity) => entity.Path.Length <= shared || !repeated.Contains((entity.Kind, entity.ShortName.ToLowerInvariant())) ? "" : entity.Path[shared..];

        EntityRow Row(string section, BusEntity entity, string context, string icon, int depth, long dead, long active)
        {
            var id = $"{section} {entity.Kind} {entity.Key}";
            var row = known.TryGetValue(id, out var old) && old.Icon == icon && old.Context == context ? old : new EntityRow(id, entity.ShortName, context, icon, depth);
            row.Entity = entity;
            row.Dead = dead;
            row.ActiveText = (SortsByActive || row.Entity?.IsRabbit == true) && active > 0 ? active.ToString("N0") : "";
            return row;
        }
    }

    private static (string, string, string) Shape(EntityRow row) => (row.Id, row.Icon, row.Context);

    private static int SharedPrefix(List<string> paths)
    {
        if (paths.Count < 2) return 0;
        var length = 0;
        while (paths.TrueForAll(p => p.Length > length && p[length] == paths[0][length])) length++;
        return paths[0].LastIndexOf('.', Math.Max(0, length - 1)) + 1;
    }

    private long Weight(BusEntity entity) => Sort switch
    {
        EntitySort.DeadLetters => entity.DeadLetters,
        EntitySort.Active => entity.Active,
        _ => 0,
    };

    private bool Matches(BusEntity entity) => Filter.Length == 0 || entity.Name.Contains(Filter.Trim(), StringComparison.OrdinalIgnoreCase);
}

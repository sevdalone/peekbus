using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Messages;

namespace Peekbus.Features.Flow;

public sealed partial class FlowMapViewModel(IBus bus, Action<BusEntity, Shelf, string> open, Action close, Action<Action>? beforeReading = null) : ObservableObject
{
    private const int ShortestTrace = 2;

    private readonly Dictionary<string, int> _order = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<BusEntity> _entities = [];
    private EverywhereViewModel? _search;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))]
    private FlowPlan _plan = FlowPlan.Empty;

    [ObservableProperty]
    private string _filter = "";

    [ObservableProperty]
    private bool _onlyDead;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedName), nameof(SelectedCounts), nameof(CanOpenDead), nameof(CanOpenActive), nameof(CanOpenTopic), nameof(OpenTopicLabel))]
    private FlowNode? _selected;

    [ObservableProperty]
    private string _summary = "";

    [ObservableProperty]
    private string _traceText = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasTrace))]
    private string _traceStatus = "";

    [ObservableProperty]
    private bool _isTracing;

    [ObservableProperty]
    private IReadOnlyDictionary<string, Shelf>? _traced;

    public bool HasTrace => TraceStatus.Length > 0;
    public bool IsEmpty => Plan.Nodes.Count == 0;
    public bool HasSelection => Selected is not null;
    public string SelectedName => Selected is not { } node ? "" : node.Entity?.Key.Replace("/", " / ") ?? node.Label;
    public string SelectedCounts => Selected switch
    {
        null => "",
        { Entity: null } => "Messages are forwarded here, but this connection has no such queue or topic.",
        { Entity: { IsBinding: true } binding } => $"{binding.Topic} sends {(binding.Route == "every message" ? "every message" : $"messages with {binding.Route}")} to {binding.ForwardsTo}",
        { Entity: { Kind: EntityKind.Topic, IsRabbit: true }, After.Count: var count, Column: FlowColumn.Topics } => count == 1 ? "1 binding" : $"{count} bindings",
        { Entity: { Kind: EntityKind.Topic, IsRabbit: true } } => "exchange",
        { Entity: { Kind: EntityKind.Topic }, After.Count: var count, Column: FlowColumn.Topics } => count == 1 ? "1 subscription" : $"{count} subscriptions",
        { Entity.Kind: EntityKind.Topic } => "topic",
        { Entity: { } place } => $"{place.CountText(Shelf.DeadLetters)} {(place.DeadLetters == 1 ? "dead letter" : "dead letters")}, {place.CountText(Shelf.Active)} active",
    };
    public bool CanOpenDead => Selected?.Entity is { HoldsMessages: true, DeadLetters: > 0 };
    public bool CanOpenActive => Selected?.Entity is { HoldsMessages: true };
    public string OpenTopicLabel => Selected?.Entity?.IsRabbit == true ? "Open exchange" : "Open topic";
    public bool CanOpenTopic => Selected?.Entity is { Kind: EntityKind.Topic };

    partial void OnFilterChanged(string value) => Arrange();
    partial void OnOnlyDeadChanged(bool value) => Arrange();

    public void Show(IReadOnlyList<BusEntity> entities)
    {
        _entities = entities;
        Arrange();
    }

    private void Arrange()
    {
        var chosen = Selected?.Key;
        Plan = FlowLayout.Arrange(_entities, Filter.Trim(), OnlyDead, _order);
        Selected = chosen is null ? null : Plan.Nodes.FirstOrDefault(n => n.Key == chosen);
        var dead = _entities.Count(e => e.HoldsMessages && e.DeadLetters > 0);
        Summary = dead switch { 0 => "No dead letters", 1 => "1 place has dead letters", _ => $"{dead:N0} places have dead letters" };
    }

    [RelayCommand]
    private void OpenDead() => Open(Shelf.DeadLetters);

    [RelayCommand]
    private void OpenActive() => Open(Shelf.Active);

    [RelayCommand]
    public void OpenSelected() => Open(Selected is { } node && Traced?.TryGetValue(node.Entity?.Key ?? "", out var shelf) == true ? shelf : CanOpenDead ? Shelf.DeadLetters : Shelf.Active);

    private void Open(Shelf shelf)
    {
        if (Selected?.Entity is not { } entity) return;
        open(entity, shelf, Traced?.TryGetValue(entity.Key, out var found) == true && found == shelf ? TraceText.Trim() : "");
    }

    [RelayCommand]
    private Task Trace()
    {
        if (beforeReading is null || TraceText.Trim().Length < ShortestTrace) return Follow();
        beforeReading(() => _ = Follow());
        return Task.CompletedTask;
    }

    private async Task Follow()
    {
        var text = TraceText.Trim();
        StopTrace();
        if (text.Length < ShortestTrace)
        {
            TraceStatus = text.Length == 0 ? "" : "Type at least 2 characters to trace.";
            return;
        }
        (Filter, OnlyDead) = ("", false);
        Selected = null;
        var search = _search = new EverywhereViewModel(text, bus, _ => { }, () => { });
        var found = new Dictionary<string, Shelf>();
        (Traced, IsTracing, TraceStatus) = (new Dictionary<string, Shelf>(), true, $"Looking for “{text}”");
        search.Hits.CollectionChanged += (_, change) =>
        {
            if (search != _search || change.NewItems is null) return;
            var before = found.Count;
            foreach (Hit hit in change.NewItems) found.TryAdd(hit.Entity.Key, hit.Shelf);
            if (found.Count > before) Traced = new Dictionary<string, Shelf>(found);
        };
        await search.Search(_entities);
        if (search != _search) return;
        IsTracing = false;
        TraceStatus = found.Count == 0 ? $"“{text}”: {search.NothingText}"
            : $"“{text}” is waiting in {(found.Count == 1 ? "1 place" : $"{found.Count} places")}: {string.Join(", ", found.Take(3).Select(f => $"{f.Key.Replace("/", " / ")}{(f.Value switch { Shelf.DeadLetters => " (dead letter)", Shelf.NotForwarded => " (not forwarded)", _ => "" })}"))}{(found.Count > 3 ? " and more" : "")}.";
        if (found.Count == 1) Selected = Plan.Nodes.FirstOrDefault(n => n.Entity is { } entity && found.ContainsKey(entity.Key));
    }

    [RelayCommand]
    private void ClearTrace()
    {
        StopTrace();
        (TraceText, Selected) = ("", null);
    }

    private void StopTrace()
    {
        _search?.Close();
        _search = null;
        (Traced, IsTracing, TraceStatus) = (null, false, "");
    }

    [RelayCommand]
    public void Close()
    {
        StopTrace();
        close();
    }
}

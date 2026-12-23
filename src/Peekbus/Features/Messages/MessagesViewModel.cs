using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Messages;

public sealed partial class MessageRow(BusMessage message) : ObservableObject
{
    [ObservableProperty]
    private bool _isChecked;

    [ObservableProperty]
    private bool _isEdited;

    public BusMessage Message { get; } = message;
    public string Sequence { get; } = message.Sequence.ToString();
    public string Enqueued { get; } = message.ScheduledFor is { } time ? time.ToLocalTime().ToString(time.ToLocalTime().Date == DateTime.Today ? "HH:mm:ss" : "MMM d, HH:mm")
        : message.Enqueued.ToLocalTime().ToString(message.Enqueued.ToLocalTime().Date == DateTime.Today ? "HH:mm:ss.fff" : "MMM d, HH:mm");
    public bool IsScheduled => Message.ScheduledFor is not null;
    public string Subject => Message.Subject.Length > 0 ? Message.Subject : "(no subject)";
    public string Id => Message.MessageId;
    public string Error => Message.Error;
    public string Tries { get; } = message.DeliveryCount.ToString();
    public string Size { get; } = message.Body.Length < 1024 ? $"{message.Body.Length} B" : $"{message.Body.Length / 1024.0:F1} KB";
    public string Spoken => $"{Subject}, {(IsScheduled ? "scheduled for " : "")}{Enqueued}, {Error}";
}

public sealed partial class ErrorChip(string error, int count, bool isExact) : ObservableObject
{
    [ObservableProperty]
    private int _count = count;

    [ObservableProperty]
    private bool _isOn;

    public string Error { get; } = error;
    public bool IsExact { get; } = isExact;
    public string Label => IsExact ? Error : $"has “{Error}”";
}

public sealed partial class MessagesViewModel : ObservableObject
{
    private const int FirstPage = 50;
    private const int WholeAtOnce = IBus.QuickRead;
    private const int SmallestPage = 500;
    private const int LargestPage = 1_000;
    private const int RowsPerRun = 50_000;
    private const int EmulatorRowsPerRun = 500;
    private const long BytesPerRun = 256L * 1024 * 1024;
    private const int ChipLimit = 6;
    private static readonly TimeSpan SlowAfter = TimeSpan.FromMilliseconds(200);

    private readonly Dictionary<(string Entity, long Sequence), string> _edits = [];
    private List<MessageRow> _all = [];
    private IBus? _bus;
    private bool _showsAllChips;
    private CancellationTokenSource _loading = new();
    private AvaloniaList<MessageRow> _rowList = [];
    private HashSet<long> _wasChecked = [];
    private bool _readsBack;
    private long _next;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Subtitle), nameof(HasEntity), nameof(IsTopic), nameof(HoldsMessages), nameof(ActiveText), nameof(DeadText), nameof(CanChange))]
    private BusEntity? _entity;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsActiveShelf), nameof(IsDeadShelf), nameof(CanChange), nameof(EmptyTitle), nameof(EmptyText))]
    private Shelf _shelf = Shelf.Active;

    [ObservableProperty]
    private IReadOnlyList<MessageRow> _rows = [];

    [ObservableProperty]
    private IReadOnlyList<ErrorChip> _chips = [];

    [ObservableProperty]
    private MessageRow? _selected;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyText))]
    private string _search = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanLoadMore))]
    private bool _isLoading;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanLoadMore))]
    private bool _isLoadingRest;

    [ObservableProperty]
    private string _restText = "";

    [ObservableProperty]
    private bool _isSlow;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SortText))]
    private bool _isNewestFirst = true;

    [ObservableProperty]
    private int _hiddenChips;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SortText), nameof(CanLoadMore))]
    private bool _hasMore;

    [ObservableProperty]
    private string _problem = "";

    [ObservableProperty]
    private string _shownText = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasChecked), nameof(CheckedText), nameof(AllChecked))]
    private int _checkedCount;

    public bool HasEntity => Entity is not null;
    public bool HoldsMessages => Entity is { HoldsMessages: true };
    public bool IsTopic => Entity is { HoldsMessages: false };
    public string Title => Entity?.ShortName ?? "";
    public string Subtitle => Entity switch
    {
        null => "",
        { Kind: EntityKind.Subscription, ForwardsTo.Length: > 0 } e => $"subscription of {e.ShortTopic}, forwards to {e.ShortTarget}",
        { Kind: EntityKind.Subscription } e => $"subscription of {e.ShortTopic}",
        { Kind: EntityKind.Topic, Path.Length: > 0 } e => $"topic in {e.Path}",
        { Kind: EntityKind.Topic } => "topic",
        { ForwardsTo.Length: > 0 } e => $"queue, forwards to {e.ShortTarget}",
        _ => "queue",
    };
    public string ActiveText => Entity?.CountText(Shelf.Active) ?? "0";
    public string DeadText => Entity?.CountText(Shelf.DeadLetters) ?? "0";
    public bool IsActiveShelf => Shelf == Shelf.Active;
    public bool IsDeadShelf => Shelf == Shelf.DeadLetters;
    public bool CanChange => IsDeadShelf && Entity is { HoldsMessages: true };
    public bool HasChecked => CheckedCount > 0;
    public string CheckedText => $"{CheckedCount:N0} selected";
    public bool AllChecked => Rows.Count > 0 && CheckedCount == Rows.Count;
    public string EmptyTitle => Search.Length > 0 || ActiveError.Length > 0 ? "No messages match" : IsDeadShelf ? "No dead letters" : "No active messages";
    public string EmptyText => Search.Length > 0 || ActiveError.Length > 0 ? "Clear the search or the error filter to see the rest."
        : IsDeadShelf ? "Messages that fail too often end up here." : "Messages show up here while they wait to be processed.";
    public string ActiveError => Chips.FirstOrDefault(c => c.IsOn)?.Error ?? "";
    public string SortText => (IsNewestFirst ? "Newest first" : "Oldest first") + (!HasMore ? "" : _readsBack ? ". Older messages aren’t loaded yet" : ". Newer messages aren’t loaded yet");
    public bool CanLoadMore => HasMore && !IsLoading;
    public Task<bool> Whole { get; private set; } = Task.FromResult(true);
    public bool CanPurge => Entity is { HoldsMessages: true } entity && Rows.Count > 0 && !(IsActiveShelf && entity.RequiresSession);
    public int HiddenCount => _all.Count - Rows.Count;
    public int EditCount => _edits.Count;
    public IReadOnlyDictionary<long, string> Edits =>
        _edits.Where(e => e.Key.Entity == Entity?.Key).ToDictionary(e => e.Key.Sequence, e => e.Value);
    private MessageFilter CurrentFilter => new(ActiveError, Search, Chips.FirstOrDefault(c => c.IsOn)?.IsExact ?? false);

    public void Attach(IBus? bus)
    {
        _loading.Cancel();
        _bus = bus;
        Entity = null;
        _edits.Clear();
        Replace([]);
    }

    public async Task<bool> Open(BusEntity entity, Shelf shelf, MessageFilter filter)
    {
        var target = entity.HoldsMessages ? shelf : Shelf.Active;
        if (Entity?.Key != entity.Key || Entity.Kind != entity.Kind || Shelf != target)
        {
            _loading.Cancel();
            HasMore = false;
            Replace([]);
        }
        Entity = entity;
        Shelf = target;
        return await Load(filter);
    }

    public Task<bool> Reload(bool forgetEmptyFilter = false) => Load(CurrentFilter, forgetEmptyFilter);

    private async Task ShowSlow(CancellationToken cancel)
    {
        await Task.Delay(SlowAfter, cancel).ContinueWith(_ => { }, TaskScheduler.Default);
        if (!cancel.IsCancellationRequested && IsLoading && Rows.Count == 0) IsSlow = true;
    }

    private async Task<bool> Load(MessageFilter filter, bool forgetEmptyFilter = false)
    {
        _loading.Cancel();
        var loading = _loading = new CancellationTokenSource();
        Problem = "";
        IsLoadingRest = false;
        Whole = Task.FromResult(false);
        var kept = Selected?.Message.Sequence ?? -1;
        if (Entity is not { HoldsMessages: true } entity || _bus is not { } bus)
        {
            Replace([]);
            IsLoading = false;
            IsSlow = false;
            IsEmpty = false;
            return Entity is not null;
        }
        _wasChecked = [.. _all.Where(r => r.IsChecked).Select(r => r.Message.Sequence)];
        IsLoading = true;
        IsEmpty = false;
        _ = ShowSlow(loading.Token);
        var isRead = await Attempt(loading, async () =>
        {
            Replace(await ReadFirst(bus, entity, loading.Token), filter);
            Selected = Rows.FirstOrDefault(r => r.Message.Sequence == kept) ?? Rows.FirstOrDefault();
        });
        var other = Shelf == Shelf.Active ? Shelf.DeadLetters : Shelf.Active;
        if (isRead && entity.Count(other) > 0) _ = bus.Warm(entity, other);
        if (isRead && HasMore)
        {
            Whole = LoadRest(bus, entity, loading, forgetEmptyFilter);
            return true;
        }
        if (loading == _loading) Finish(isRead && forgetEmptyFilter);
        Whole = Task.FromResult(isRead);
        return isRead;
    }

    private async Task<bool> Attempt(CancellationTokenSource loading, Func<Task> read)
    {
        try
        {
            await read();
            return true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            if (loading == _loading) Problem = Friendly.Explain(failure);
        }
        return false;
    }

    private async Task<bool> LoadRest(IBus bus, BusEntity entity, CancellationTokenSource loading, bool forgetEmptyFilter)
    {
        var limit = _all.Count + (entity.CountsByPeeking ? EmulatorRowsPerRun - _all.Count % EmulatorRowsPerRun : RowsPerRun);
        var bytes = 0L;
        IsLoading = true;
        IsLoadingRest = !HasAllCounted;
        ShowProgress();
        var isRead = await Attempt(loading, async () =>
        {
            while (HasMore && _all.Count < limit && bytes < BytesPerRun)
            {
                var size = Math.Min(Math.Clamp(_all.Count, SmallestPage, LargestPage), limit - _all.Count);
                var rows = await ReadNext(bus, entity, size, loading.Token);
                bytes += rows.Sum(r => (long)r.Message.Body.Length);
                Add(rows);
                ShowProgress();
            }
        });
        if (loading == _loading) Finish(isRead && !HasMore && forgetEmptyFilter);
        return isRead;
    }

    private void Finish(bool forgetEmptyFilter)
    {
        IsLoading = false;
        IsLoadingRest = false;
        if (forgetEmptyFilter && Rows.Count == 0 && !CurrentFilter.IsEmpty) Replace(_all);
        IsSlow = false;
        IsEmpty = Rows.Count == 0 && Problem.Length == 0 && Entity is { HoldsMessages: true };
    }

    private void ShowProgress()
    {
        IsSlow = Rows.Count == 0;
        var total = Entity is { CountsByPeeking: false } entity ? entity.Count(Shelf) : 0;
        RestText = total > _all.Count ? $"Loading the rest, {100 * _all.Count / total}%" : "Loading the rest";
    }

    [RelayCommand]
    private async Task LoadMore()
    {
        if (_bus is not { } bus || Entity is not { } entity || !CanLoadMore) return;
        Problem = "";
        _loading.Cancel();
        await (Whole = LoadRest(bus, entity, _loading = new CancellationTokenSource(), false));
    }

    [RelayCommand]
    private void StopLoading()
    {
        if (!IsLoading || !HasMore) return;
        _loading.Cancel();
        _loading = new CancellationTokenSource();
        Finish(false);
    }

    private async Task<List<MessageRow>> ReadFirst(IBus bus, BusEntity entity, CancellationToken cancel)
    {
        _readsBack = false;
        _next = 0;
        if (!IsNewestFirst) return await ReadNext(bus, entity, FirstPage, cancel);
        if (entity.Count(Shelf) <= WholeAtOnce && !entity.MayHoldMore(Shelf))
        {
            var expected = (int)entity.Count(Shelf);
            var whole = await ReadNext(bus, entity, expected > 0 && !entity.CountsByPeeking ? expected : WholeAtOnce, cancel);
            if (!HasMore || whole.Count < WholeAtOnce) return whole;
        }
        _readsBack = true;
        _next = long.MaxValue;
        if (await ReadBack(bus, entity, FirstPage, cancel) is { } newest) return newest;
        _readsBack = false;
        _next = 0;
        return await ReadNext(bus, entity, WholeAtOnce, cancel);
    }

    private async Task<List<MessageRow>> ReadNext(IBus bus, BusEntity entity, int size, CancellationToken cancel)
    {
        if (_readsBack) return await ReadBack(bus, entity, size, cancel) ?? [];
        var (shelf, from) = (Shelf, _next);
        var rows = await Task.Run(async () => Rowed(await bus.Peek(entity, shelf, from, size, cancel)), cancel);
        return Took(rows, rows.Count >= size, r => r[^1].Message.Sequence + 1, cancel);
    }

    private async Task<List<MessageRow>?> ReadBack(IBus bus, BusEntity entity, int size, CancellationToken cancel)
    {
        var (shelf, before) = (Shelf, _next);
        var rows = await Task.Run(async () => await bus.PeekBack(entity, shelf, before, size, cancel) is { } read ? Rowed(read) : null, cancel);
        return rows is null ? null : Took(rows, rows.Count >= size, r => r[0].Message.Sequence, cancel);
    }

    private static List<MessageRow> Rowed(IReadOnlyList<BusMessage> messages)
    {
        var rows = new List<MessageRow>(messages.Count);
        foreach (var message in messages)
        {
            _ = message.Error;
            rows.Add(new MessageRow(message));
        }
        return rows;
    }

    private List<MessageRow> Took(List<MessageRow> rows, bool hasMore, Func<List<MessageRow>, long> next, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        HasMore = hasMore;
        if (rows.Count > 0) _next = next(rows);
        foreach (var row in rows)
        {
            row.IsEdited = Entity is { } entity && _edits.ContainsKey((entity.Key, row.Message.Sequence));
            row.IsChecked = _wasChecked.Contains(row.Message.Sequence);
        }
        return rows;
    }

    private void Add(List<MessageRow> rows)
    {
        if (_readsBack) _all.InsertRange(0, rows);
        else _all.AddRange(rows);
        BuildChips(CurrentFilter);
        if (_readsBack != IsNewestFirst)
        {
            ApplyFilter();
            return;
        }
        var filter = CurrentFilter with { Text = Search.Trim() };
        var matches = filter.IsEmpty ? [.. rows] : rows.Where(FilterRows(filter)).ToList();
        if (IsNewestFirst) matches.Reverse();
        if (!filter.IsEmpty)
        {
            var visible = matches.ToHashSet();
            foreach (var row in rows) row.IsChecked &= visible.Contains(row);
        }
        foreach (var row in matches) row.PropertyChanged += OnRowChanged;
        _rowList.AddRange(matches);
        Selected ??= Rows.FirstOrDefault();
        Describe();
        CountChecked();
    }

    private void Replace(List<MessageRow> rows, MessageFilter? filter = null)
    {
        foreach (var row in _all) row.PropertyChanged -= OnRowChanged;
        _all = rows;
        Search = filter?.Text ?? "";
        BuildChips(filter ?? MessageFilter.None);
        ApplyFilter();
        if (rows.Count == 0) Selected = null;
    }

    [RelayCommand]
    private void ShowAllChips()
    {
        _showsAllChips = true;
        BuildChips(CurrentFilter);
    }

    private void BuildChips(MessageFilter filter)
    {
        var known = Chips.Where(c => c.IsExact).ToDictionary(c => c.Error);
        var all = _all.Where(r => r.Error.Length > 0).CountBy(r => r.Error).Select(Chip).OrderByDescending(c => c.Count).ToList();
        var chips = _showsAllChips ? [.. all] : all.Take(ChipLimit).ToList();
        if (filter.Error.Length > 0)
        {
            var match = all.FirstOrDefault(c => c.Error.Equals(filter.Error, StringComparison.OrdinalIgnoreCase))
                ?? new ErrorChip(filter.Error, all.Where(c => filter.MatchesError(c.Error)).Sum(c => c.Count), filter.IsExactError);
            if (!chips.Contains(match)) chips.Insert(0, match);
            match.IsOn = true;
        }
        HiddenChips = all.Except(chips).Count();
        if (!chips.SequenceEqual(Chips)) Chips = chips;

        ErrorChip Chip(KeyValuePair<string, int> error)
        {
            var chip = known.GetValueOrDefault(error.Key) ?? new ErrorChip(error.Key, error.Value, true);
            (chip.Count, chip.IsOn) = (error.Value, false);
            return chip;
        }
    }

    partial void OnSearchChanged(string value) => ApplyFilter();

    [RelayCommand]
    private void ToggleChip(ErrorChip chip)
    {
        var turnOn = !chip.IsOn;
        foreach (var other in Chips) other.IsOn = false;
        chip.IsOn = turnOn;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var filter = CurrentFilter with { Text = Search.Trim() };
        var matches = filter.IsEmpty ? [.. _all] : _all.Where(FilterRows(filter)).ToList();
        foreach (var row in _all) row.PropertyChanged -= OnRowChanged;
        if (!filter.IsEmpty)
        {
            var visible = matches.ToHashSet();
            foreach (var row in _all)
                if (row.IsChecked && !visible.Contains(row)) row.IsChecked = false;
        }
        if (IsNewestFirst) matches.Reverse();
        var selected = Selected;
        Rows = _rowList = new AvaloniaList<MessageRow>(matches);
        foreach (var row in matches) row.PropertyChanged += OnRowChanged;
        Selected = selected is not null && matches.Contains(selected) ? selected : matches.FirstOrDefault();
        IsEmpty = !IsLoading && matches.Count == 0 && Problem.Length == 0 && Entity is { HoldsMessages: true };
        if (IsLoadingRest) IsSlow = matches.Count == 0;
        Describe();
    }

    private void Describe()
    {
        OnPropertyChanged(nameof(CanPurge));
        ShownText = Rows.Count == _all.Count ? ActionCount(_all.Count) : $"{Rows.Count:N0} of {ActionCount(_all.Count)}";
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyText));
        CountChecked();
    }

    private string ActionCount(int count) => $"{count:N0}{(HasMore && !HasAllCounted ? "+" : "")} {(count == 1 ? "message" : "messages")}";
    private bool HasAllCounted => Entity is { CountsByPeeking: false } entity && _all.Count > 0 && _all.Count == entity.Count(Shelf);

    private static Func<MessageRow, bool> FilterRows(MessageFilter filter)
    {
        var matches = filter.Compile();
        return row => matches(row.Message);
    }

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(MessageRow.IsChecked)) CountChecked();
    }

    private void CountChecked()
    {
        CheckedCount = Rows.Count(r => r.IsChecked);
        OnPropertyChanged(nameof(AllChecked));
    }

    [RelayCommand]
    private async Task ToggleSort()
    {
        IsNewestFirst = !IsNewestFirst;
        if (HasMore)
        {
            Selected = null;
            await Reload();
            return;
        }
        ApplyFilter();
        Selected = Rows.FirstOrDefault();
    }

    public void CheckThrough(MessageRow target)
    {
        var rows = Rows.ToList();
        var (from, to) = (Selected is null ? 0 : rows.IndexOf(Selected), rows.IndexOf(target));
        if (!CanChange || from < 0 || to < 0) return;
        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++) rows[i].IsChecked = true;
    }

    [RelayCommand]
    public void ToggleAll() => CheckAll(!AllChecked);

    public void CheckAll(bool isChecked)
    {
        foreach (var row in Rows)
        {
            row.PropertyChanged -= OnRowChanged;
            row.IsChecked = isChecked;
            row.PropertyChanged += OnRowChanged;
        }
        CountChecked();
    }

    public void ToggleSelected()
    {
        if (Selected is { } row && CanChange) row.IsChecked = !row.IsChecked;
    }

    public void ForgetEdits(BusEntity entity, IEnumerable<long> sequences)
    {
        foreach (var sequence in sequences) _edits.Remove((entity.Key, sequence));
    }

    public void RemoveRows(IReadOnlyCollection<long> sequences)
    {
        var gone = sequences.ToHashSet();
        var filter = CurrentFilter;
        var left = _all.Where(r => !gone.Contains(r.Message.Sequence)).ToList();
        Replace(left, filter);
        if (Rows.Count == 0 && left.Count > 0 && !IsLoadingRest) Replace(left);
    }

    public void ForgetMissingEdits()
    {
        if (HasMore || !IsDeadShelf || Entity is not { } entity) return;
        var present = _all.Select(r => r.Message.Sequence).ToHashSet();
        ForgetEdits(entity, [.. Edits.Keys.Where(s => !present.Contains(s))]);
    }

    public IReadOnlyList<long> Targets()
    {
        if (!HasChecked && Selected is { } row) row.IsChecked = true;
        return [.. Rows.Where(r => r.IsChecked).Select(r => r.Message.Sequence)];
    }

    public void Edit(long sequence, string? body)
    {
        if (Entity is null) return;
        if (body is null) _edits.Remove((Entity.Key, sequence));
        else _edits[(Entity.Key, sequence)] = body;
        if (_all.Find(r => r.Message.Sequence == sequence) is { } row) row.IsEdited = body is not null;
    }
}

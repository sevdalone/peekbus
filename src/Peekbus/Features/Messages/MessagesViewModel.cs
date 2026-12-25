using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Messages;

public sealed partial class MessageRow(BusMessage message) : ObservableObject
{
    private const int LongestShown = 300;

    [ObservableProperty]
    private bool _isChecked;

    [ObservableProperty]
    private bool _isEdited;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Spoken))]
    private BulkRow? _bulk;

    public BusMessage Message { get; } = message;
    public string Sequence { get; } = message.Sequence.ToString();
    public string Enqueued { get; } = message.ScheduledFor is { } time ? time.ToLocalTime().ToString(time.ToLocalTime().Date == DateTime.Today ? "HH:mm:ss" : "MMM d, HH:mm")
        : !message.IsTimed ? "" : message.Enqueued.ToLocalTime().ToString(message.Enqueued.ToLocalTime().Date == DateTime.Today ? "HH:mm:ss.fff" : "MMM d, HH:mm");
    public bool IsScheduled => Message.ScheduledFor is not null;
    public string Subject => Message.Subject.Length > 0 ? Shorten(Message.Subject) : "(no subject)";
    public string Id => Shorten(Message.MessageId);
    public string Error => Message.Error;
    public string ShownError => Shorten(Message.Error);
    public string Tries { get; } = message.DeliveryCount.ToString();
    public string Size { get; } = Math.Max(message.FullSize, message.Body.Length) is var size and < 1024 ? $"{size} B" : $"{Math.Max(message.FullSize, message.Body.Length) / 1024.0:F1} KB";
    public string Spoken => $"{Subject}, {(IsScheduled ? "scheduled for " : "")}{Enqueued}, {ShownError}{(Bulk is { After.Length: > 0 } bulk ? $", {(bulk.Now.Length > 0 ? $"now {bulk.Now}, " : "")}after the edit {bulk.After}" : "")}";

    public static string Shorten(string text) => text.Length <= LongestShown ? text : $"{text[..LongestShown]}…";
}

public sealed partial class ErrorChip(string error, int count, bool isExact) : ObservableObject
{
    [ObservableProperty]
    private int _count = count;

    [ObservableProperty]
    private bool _isOn;

    public string Error { get; } = error;
    public bool IsExact { get; } = isExact;
    public string Label => IsExact ? MessageRow.Shorten(Error) : $"has “{Error}”";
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
    private readonly Dictionary<long, string?> _beforeBulk = [];
    private List<MessageRow> _all = [];
    private IBus? _bus;
    private bool _showsAllChips;
    private bool _isCheckingMany;
    private CancellationTokenSource _loading = new();
    private AvaloniaList<MessageRow> _rowList = [];
    private HashSet<long> _wasChecked = [];
    private bool _readsBack;
    private long _next;
    private bool _mayMarkRedelivered;
    private bool _mayUseDelivery;
    private MessageFilter _waitingFilter = MessageFilter.None;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Subtitle), nameof(HasEntity), nameof(IsTopic), nameof(HoldsMessages), nameof(ActiveText), nameof(DeadText), nameof(CanChange), nameof(CanSelect), nameof(HasDeadShelf), nameof(HasActiveShelf), nameof(TimeTitle), nameof(SequenceTitle), nameof(AskTitle), nameof(AskText), nameof(MayAsk), nameof(TopicText), nameof(FixNote))]
    private BusEntity? _entity;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsActiveShelf), nameof(IsDeadShelf), nameof(CanChange), nameof(FixNote), nameof(EmptyTitle), nameof(EmptyText))]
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

    [ObservableProperty]
    private bool _asksFirst;

    partial void OnAsksFirstChanged(bool value)
    {
        OnPropertyChanged(nameof(CanPurge));
        Describe();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SortText), nameof(CanLoadMore))]
    private bool _hasMore;

    [ObservableProperty]
    private string _problem = "";

    [ObservableProperty]
    private string _shownText = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasChecked), nameof(CheckedText), nameof(AllChecked), nameof(ShowsChecked), nameof(CanEditTogether), nameof(CanCompareTwo))]
    private int _checkedCount;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBulkEditing), nameof(ShowsChecked), nameof(CanEditTogether), nameof(CanCompareTwo))]
    private BulkEditViewModel? _bulk;

    public event Action? BulkApplied;
    public bool IsBulkEditing => Bulk is not null;
    public bool ShowsChecked => HasChecked && Bulk is null;
    public bool CanCompareTwo => CheckedCount == 2 && Bulk is null;
    public bool CanEditTogether => CanChange && CheckedCount > 1 && Bulk is null;

    public bool HasEntity => Entity is not null;
    public bool HoldsMessages => Entity is { HoldsMessages: true };
    public bool IsTopic => Entity is { HoldsMessages: false };
    public string Title => Entity?.ShortName ?? "";
    public string Subtitle => Entity switch
    {
        null => "",
        { IsRabbit: true, Kind: EntityKind.Topic } e => $"{e.QueueType} exchange",
        { IsRabbit: true } e => (e.QueueType == "stream" ? "stream" : $"{e.QueueType} queue") + (e.DeadLettersTo.Length > 0 ? $", dead letters go to “{e.DeadLettersTo}”" : ""),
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
    public bool CanChange => IsDeadShelf && Entity is { HoldsMessages: true, MayFix: true };
    public bool CanSelect => HoldsMessages;
    public bool HasDeadShelf => Entity?.OnlyShelf is not Shelf.Active;
    public bool HasActiveShelf => Entity?.OnlyShelf is not Shelf.DeadLetters;
    public string TimeTitle => Entity?.IsRabbit == true ? "Time" : "Enqueued";
    public string SequenceTitle => Entity?.IsRabbit == true ? "Position" : "Sequence";
    public string TopicText => Entity?.IsRabbit == true ? "An exchange passes each message to the queues bound to it and keeps none itself." : "A topic copies each message to its subscriptions and keeps none itself.";
    public bool MayAsk => Entity?.ReadCost is ReadCost.MarksRedelivered or ReadCost.UsesDelivery;
    public string AskTitle => Entity?.ReadCost switch
    {
        ReadCost.Unreadable => "Peekbus can’t read streams",
        ReadCost.UsesDelivery => "Reading here can remove messages",
        _ => "Read these messages?",
    };
    public string AskText => Entity?.ReadCost switch
    {
        ReadCost.Unreadable => "Its management plugin has no way to read them. The other queues work.",
        ReadCost.UsesDelivery => $"RabbitMQ {(Entity.DeliveryLimit == BusEntity.UnknownDeliveryLimit ? "may limit" : $"allows {Entity.DeliveryLimit:N0}")} failed deliveries per message in this queue, and before version 4.3 every look counts as one. A message over the limit is {(Entity.DeadLettersTo.Length > 0 ? $"moved to “{Entity.DeadLettersTo}”" : "deleted")}. Peekbus reads up to the first 1,000 messages.",
        _ => "RabbitMQ has no way to only look. It hands the messages to Peekbus, which puts them straight back in the same place. Your apps then see them marked as redelivered, and can’t get them during that moment.",
    };
    public string FixNote => IsDeadShelf && Entity is { IsRabbit: true, HoldsMessages: true, MayFix: false, ReadCost: not ReadCost.Unreadable }
        ? "Resend and delete are off here. Before RabbitMQ 4.3, putting back the messages you didn’t pick uses up one of their deliveries. Purge still works." : "";
    public bool HasChecked => CheckedCount > 0;
    public string CheckedText => $"{CheckedCount:N0} selected";
    public bool AllChecked => Rows.Count > 0 && CheckedCount == Rows.Count;
    public string EmptyTitle => Search.Length > 0 || ActiveError.Length > 0 ? "No messages match" : IsDeadShelf ? "No dead letters" : "No active messages";
    public string EmptyText => Search.Length > 0 || ActiveError.Length > 0 ? "Clear the search or the error filter to see the rest."
        : IsDeadShelf ? "Messages that fail too often end up here." : "Messages show up here while they wait to be processed.";
    public string ActiveError => Chips.FirstOrDefault(c => c.IsOn)?.Error ?? "";
    public string SortText => (IsNewestFirst ? "Newest first" : "Oldest first") + (!HasMore ? "" : _readsBack ? ". Older messages aren’t loaded yet" : ". Newer messages aren’t loaded yet") + (IsCapped ? $". RabbitMQ hands out only the oldest {_all.Count:N0}" : "");
    public bool IsCapped => !HasMore && Entity is { IsRabbit: true } entity && _all.Count is Rabbit.RabbitBus.MostFromQuorum or >= Rabbit.RabbitBus.MostAtOnce && entity.Count(Shelf) > _all.Count;
    public bool CanLoadMore => HasMore && !IsLoading;
    public Task<bool> Whole { get; private set; } = Task.FromResult(true);
    public bool CanPurge => Entity is { HoldsMessages: true } entity && entity.MayPurge && (Rows.Count > 0 || AsksFirst) && !(IsActiveShelf && entity.RequiresSession);
    public int HiddenCount => _all.Count - Rows.Count;
    public int EditCount => _edits.Count;
    public IReadOnlyDictionary<long, string> Edits =>
        _edits.Where(e => e.Key.Entity == Entity?.Key).ToDictionary(e => e.Key.Sequence, e => e.Value);
    private MessageFilter CurrentFilter => new(ActiveError, Search, Chips.FirstOrDefault(c => c.IsOn)?.IsExact ?? false);

    public void Attach(IBus? bus)
    {
        EndBulk(false);
        _loading.Cancel();
        _bus = bus;
        Entity = null;
        AsksFirst = _mayMarkRedelivered = _mayUseDelivery = false;
        _edits.Clear();
        Replace([]);
    }

    public async Task<bool> Open(BusEntity entity, Shelf shelf, MessageFilter filter)
    {
        var target = entity.OnlyShelf ?? (entity.HoldsMessages ? shelf : Shelf.Active);
        if (Entity?.Key != entity.Key || Entity.Kind != entity.Kind || Shelf != target)
        {
            EndBulk(false);
            _loading.Cancel();
            HasMore = false;
            Replace([]);
        }
        Entity = entity;
        Shelf = target;
        return await Load(filter);
    }

    public Task<bool> Reload(bool forgetEmptyFilter = false) => Load(CurrentFilter, forgetEmptyFilter);

    private bool MayReadNow(BusEntity entity, bool mayUseDelivery)
    {
        if (entity.ReadCost == ReadCost.None) return true;
        if (entity.Count(Shelf) == 0) return false;
        return entity.ReadCost == ReadCost.UsesDelivery ? mayUseDelivery : entity.ReadCost == ReadCost.MarksRedelivered && _mayMarkRedelivered;
    }

    public void Counted(BusEntity entity)
    {
        Entity = entity;
        if (IsEmpty && !IsLoading && entity.ReadCost != ReadCost.None && entity.Count(Shelf) > 0) (IsEmpty, AsksFirst) = (false, true);
    }

    public Task<bool> ReadAnyway()
    {
        if (Entity?.ReadCost == ReadCost.UsesDelivery) _mayUseDelivery = true;
        else _mayMarkRedelivered = true;
        return Load(_waitingFilter);
    }

    private async Task ShowSlow(CancellationToken cancel)
    {
        await Task.Delay(SlowAfter, cancel).ContinueWith(_ => { }, TaskScheduler.Default);
        if (!cancel.IsCancellationRequested && IsLoading && Rows.Count == 0) IsSlow = true;
    }

    private async Task<bool> Load(MessageFilter filter, bool forgetEmptyFilter = false)
    {
        _loading.Cancel();
        var loading = _loading = new CancellationTokenSource();
        var mayUseDelivery = _mayUseDelivery;
        _mayUseDelivery = false;
        Problem = "";
        IsLoadingRest = false;
        Whole = Task.FromResult(false);
        var kept = Selected?.Message.Key ?? -1;
        if (Entity is not { HoldsMessages: true } entity || _bus is not { } bus)
        {
            Replace([]);
            IsLoading = false;
            IsSlow = false;
            IsEmpty = false;
            AsksFirst = false;
            return Entity is not null;
        }
        if (!MayReadNow(entity, mayUseDelivery))
        {
            _waitingFilter = filter;
            Replace([]);
            HasMore = IsLoading = IsSlow = false;
            IsEmpty = entity.ReadCost != ReadCost.Unreadable && entity.Count(Shelf) == 0;
            AsksFirst = !IsEmpty;
            return true;
        }
        AsksFirst = false;
        _wasChecked = [.. _all.Where(r => r.IsChecked).Select(r => r.Message.Key)];
        IsLoading = true;
        IsEmpty = false;
        _ = ShowSlow(loading.Token);
        var isRead = await Attempt(loading, async () =>
        {
            Replace(await ReadFirst(bus, entity, loading.Token), filter);
            Selected = Rows.FirstOrDefault(r => r.Message.Key == kept) ?? Rows.FirstOrDefault();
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
        if (entity.IsRabbit) return await ReadNext(bus, entity, Rabbit.RabbitBus.MostAtOnce, cancel);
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
            row.IsEdited = Entity is { } entity && _edits.ContainsKey((entity.Key, row.Message.Key));
            row.IsChecked = _wasChecked.Contains(row.Message.Key);
            if (Bulk is not null) row.Bulk = row.IsChecked ? BulkRow.Waiting : BulkRow.NotSelected;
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
        ShownText = AsksFirst ? MayAsk ? "Not read yet" : "" : Rows.Count == _all.Count ? IsCapped ? $"First {_all.Count:N0} of {Entity!.Count(Shelf):N0} messages" : ActionCount(_all.Count) : $"{Rows.Count:N0} of {ActionCount(_all.Count)}";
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
        if (!_isCheckingMany && change.PropertyName == nameof(MessageRow.IsChecked)) CountChecked();
    }

    private void CountChecked()
    {
        CheckedCount = Rows.Count(r => r.IsChecked);
        OnPropertyChanged(nameof(AllChecked));
        Bulk?.Follow([.. Rows.Where(r => r.IsChecked)]);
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
        if (!CanSelect || from < 0 || to < 0) return;
        CheckMany(rows[Math.Min(from, to)..(Math.Max(from, to) + 1)], true);
    }

    [RelayCommand]
    public void ToggleAll() => CheckAll(!AllChecked);

    public void CheckAll(bool isChecked) => CheckMany(Rows, isChecked);

    private void CheckMany(IReadOnlyList<MessageRow> rows, bool isChecked)
    {
        _isCheckingMany = true;
        foreach (var row in rows) row.IsChecked = isChecked;
        _isCheckingMany = false;
        CountChecked();
    }

    public void ToggleSelected()
    {
        if (Selected is { } row && CanSelect) row.IsChecked = !row.IsChecked;
    }

    public void ForgetEdits(BusEntity entity, IEnumerable<long> sequences)
    {
        foreach (var sequence in sequences) _edits.Remove((entity.Key, sequence));
    }

    public void RemoveRows(IReadOnlyCollection<long> sequences)
    {
        var gone = sequences.ToHashSet();
        var filter = CurrentFilter;
        var left = _all.Where(r => !gone.Contains(r.Message.Key)).ToList();
        Replace(left, filter);
        if (Rows.Count == 0 && left.Count > 0 && !IsLoadingRest) Replace(left);
    }

    public void ForgetMissingEdits()
    {
        if (HasMore || !IsDeadShelf || Entity is not { } entity) return;
        var present = _all.Select(r => r.Message.Key).ToHashSet();
        ForgetEdits(entity, [.. Edits.Keys.Where(s => !present.Contains(s))]);
    }

    public IReadOnlyList<long> Targets()
    {
        if (!HasChecked && Selected is { } row) row.IsChecked = true;
        return [.. Rows.Where(r => r.IsChecked).Select(r => r.Message.Key)];
    }

    public string NotLoaded(bool takesAll) => !takesAll ? ""
        : HasMore ? $"Only the {Rows.Count:N0} messages loaded so far are included. {(IsLoadingRest ? "The rest is still loading." : "Use Load more at the bottom to add the rest.")}"
        : IsCapped ? $"Only the first {Rows.Count:N0} messages are included, because RabbitMQ hands out no more at once." : "";

    public IReadOnlyList<BusMessage> Chosen() => [.. Rows.Where(r => r.IsChecked).Select(r => r.Message)];

    public string? EditOf(long key) => Entity is { } entity ? _edits.GetValueOrDefault((entity.Key, key)) : null;

    public BulkEditViewModel? StartBulk()
    {
        if (!CanEditTogether) return Bulk;
        var bulk = new BulkEditViewModel(this);
        foreach (var row in _all) row.Bulk = BulkRow.NotSelected;
        Bulk = bulk;
        bulk.Follow([.. Rows.Where(r => r.IsChecked)]);
        return bulk;
    }

    public void EndBulk(bool keepsEdits)
    {
        if (Bulk is not { } bulk) return;
        bulk.Over();
        if (!keepsEdits)
            foreach (var key in _beforeBulk.Keys.ToList()) Restore(key);
        _beforeBulk.Clear();
        Bulk = null;
        foreach (var row in _all) (row.Bulk, row.IsEdited) = (null, EditOf(row.Message.Key) is not null);
        BulkApplied?.Invoke();
    }

    internal BulkSource SourceOf(BusMessage message) =>
        new(message.Key, message, _beforeBulk.TryGetValue(message.Key, out var before) ? before : EditOf(message.Key));

    internal void ApplyBulk(IReadOnlyList<BulkResult> results)
    {
        if (Entity is not { } entity) return;
        var byKey = results.ToDictionary(r => r.Key);
        foreach (var key in _beforeBulk.Keys.Where(k => byKey.GetValueOrDefault(k)?.Body is null).ToList()) Restore(key);
        foreach (var (key, _, body) in results)
        {
            if (body is null) continue;
            if (!_beforeBulk.ContainsKey(key)) _beforeBulk[key] = EditOf(key);
            _edits[(entity.Key, key)] = body;
        }
        foreach (var row in _all) (row.Bulk, row.IsEdited) = (byKey.GetValueOrDefault(row.Message.Key)?.Row ?? BulkRow.NotSelected, EditOf(row.Message.Key) is not null);
        BulkApplied?.Invoke();
    }

    private void Restore(long key)
    {
        if (Entity is not { } entity || !_beforeBulk.Remove(key, out var before)) return;
        if (before is null) _edits.Remove((entity.Key, key));
        else _edits[(entity.Key, key)] = before;
    }

    public void Edit(long sequence, string? body)
    {
        if (Entity is null) return;
        if (body is null) _edits.Remove((Entity.Key, sequence));
        else _edits[(Entity.Key, sequence)] = body;
        if (_all.Find(r => r.Message.Key == sequence) is { } row) row.IsEdited = body is not null;
    }
}

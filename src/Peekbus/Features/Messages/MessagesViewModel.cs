using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Messages;

public sealed partial class MessageRow(BusMessage message, RowFields? fields = null) : ObservableObject
{
    private sealed record Kept(MessageField Field, string Value);

    private Kept? _group;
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
    public bool IsDeferred => Message.IsDeferred;
    public string Subject => Message.Subject.Length > 0 ? Shorten(Message.Subject) : "(no subject)";
    public string Id => Shorten(Message.MessageId);
    public string Error => Message.Error;
    public string ShownError => Shorten(Message.Error);
    public string Tries { get; } = message.DeliveryCount.ToString();
    public string Size { get; } = message.Size < 1024 ? $"{message.Size} B" : $"{message.Size / 1024.0:F1} KB";
    public string Spoken => $"{Subject}, {(IsScheduled ? "scheduled for " : "")}{Enqueued}, {ShownError}{(IsDeferred ? ", deferred" : "")}{(IsNew ? ", new" : "")}{(fields is null ? "" : string.Concat(fields.Columns.Select((c, i) => $", {c.Label} {Cell(i)}")))}{(Bulk is { After.Length: > 0 } bulk ? $", {(bulk.Now.Length > 0 ? $"now {bulk.Now}, " : "")}after the edit {bulk.After}" : "")}";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Spoken))]
    private bool _isNew;

    public string? Cell1 => Cell(0);
    public string? Cell2 => Cell(1);
    public string? Cell3 => Cell(2);

    private string? Cell(int at) => fields is not null && at < fields.Columns.Count ? Plain.Show(Shorten(fields.Columns[at].Read(Message))) : null;

    public void ColumnsChanged()
    {
        OnPropertyChanged(nameof(Cell1));
        OnPropertyChanged(nameof(Cell2));
        OnPropertyChanged(nameof(Cell3));
        OnPropertyChanged(nameof(Spoken));
    }

    public string ValueOf(MessageField field)
    {
        if (field.IsError) return Error;
        if (_group is { } known && known.Field == field) return known.Value;
        var value = field.Read(Message);
        _group = new Kept(field, value);
        return value;
    }

    public static string Shorten(string text) => text.Length <= LongestShown ? text : $"{text[..LongestShown]}…";
}

public sealed partial class ErrorChip(MessageField source, string error, int count, bool isExact) : ObservableObject
{
    [ObservableProperty]
    private int _count = count;

    [ObservableProperty]
    private bool _isOn;

    public string Error { get; } = error;
    public bool IsExact { get; } = isExact;
    public bool IsBlank => IsExact && Error.Length == 0;
    public bool IsCalm => !source.IsError;
    public string Tip => source.IsError ? "Show only this error" : IsBlank ? $"Show only messages without {source.Label}" : $"Show only this {source.Label}";
    public string Label => IsBlank ? "No value" : IsExact ? Plain.Show(MessageRow.Shorten(Error)) : $"has “{Error}”";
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
    private const int MostChips = 200;
    private const int SampledRows = 200;
    private const int MostLiveFailures = 3;
    private static readonly TimeSpan SlowAfter = TimeSpan.FromMilliseconds(200);

    private readonly Dictionary<(string Place, long Sequence), MessageEdit> _edits = [];
    private static string Place(BusEntity entity, Shelf shelf) => $"{shelf}:{entity.Key}";
    private readonly Dictionary<long, MessageEdit?> _beforeBulk = [];
    private List<MessageRow> _all = [];
    private readonly RowFields _fields = new();
    private readonly LiveTail _tail = new();
    private bool _isRead;
    private bool _isCatchingUp;
    private int _liveFailures;
    private int _liveRows;
    private long _liveBytes;
    private IBus? _bus;
    private QueueViews? _views;
    private SavedSearches _searches = new();
    private bool _showsAllChips;
    private bool _isCheckingMany;
    private bool _areAllDeferred;
    private CancellationTokenSource _loading = new();
    private AvaloniaList<MessageRow> _rowList = [];
    private HashSet<long> _wasChecked = [];
    private bool _readsBack;
    private long _next;
    private bool _mayMarkRedelivered;
    private bool _mayUseDelivery;
    private MessageFilter _waitingFilter = MessageFilter.None;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Subtitle), nameof(HasEntity), nameof(IsTopic), nameof(HoldsMessages), nameof(ActiveText), nameof(DeadText), nameof(NotDeliveredText), nameof(HasNotDelivered), nameof(NotDeliveredTip), nameof(CanChange), nameof(CanSelect), nameof(HasDeadShelf), nameof(HasActiveShelf), nameof(TimeTitle), nameof(SequenceTitle), nameof(AskTitle), nameof(AskText), nameof(MayAsk), nameof(TopicText), nameof(FixNote), nameof(MayFollow), nameof(ShowsListBar))]
    private BusEntity? _entity;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsActiveShelf), nameof(IsDeadShelf), nameof(IsDeadTab), nameof(IsNotDeliveredTab), nameof(HasNotDelivered), nameof(ShowsLiveNote), nameof(CanEditTogether), nameof(GroupLabel), nameof(GroupSpoken), nameof(CanChange), nameof(FixNote), nameof(EmptyTitle), nameof(EmptyText), nameof(LiveTip), nameof(MayFollow), nameof(ShowsListBar))]
    private Shelf _shelf = Shelf.Active;

    [ObservableProperty]
    private IReadOnlyList<MessageRow> _rows = [];

    [ObservableProperty]
    private IReadOnlyList<ErrorChip> _chips = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanChange), nameof(ShowsLiveNote))]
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

    [ObservableProperty, NotifyPropertyChangedFor(nameof(LiveSpoken), nameof(EmptyText))]
    private bool _isLive;

    [ObservableProperty]
    private int _hiddenChips;

    [ObservableProperty]
    private string _leftOutChips = "";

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

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasChecked), nameof(CheckedText), nameof(AllChecked), nameof(ShowsChecked), nameof(CanChange), nameof(ShowsLiveNote), nameof(CanEditTogether), nameof(CanCompareTwo))]
    private int _checkedCount;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBulkEditing), nameof(ShowsChecked), nameof(CanEditTogether), nameof(CanCompareTwo))]
    private BulkEditViewModel? _bulk;

    public event Action? BulkApplied;
    public bool IsBulkEditing => Bulk is not null;
    public bool ShowsChecked => HasChecked && Bulk is null;
    public bool CanCompareTwo => CheckedCount == 2 && Bulk is null;
    public bool CanEditTogether => IsDeadShelf && CanChange && CheckedCount > 1 && Bulk is null;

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
    public string NotDeliveredText => Entity?.CountText(Shelf.NotDelivered) ?? "0";
    public bool IsDeadShelf => Shelf != Shelf.Active;
    public bool IsDeadTab => Shelf == Shelf.DeadLetters;
    public bool IsNotDeliveredTab => Shelf == Shelf.NotDelivered;
    public bool HasNotDelivered => Entity?.NotDelivered > 0 || IsNotDeliveredTab;
    public string NotDeliveredTip => "Messages an app sent from here in a transaction, which Service Bus couldn’t deliver. Azure calls them transfer dead letters.";
    public bool CanChange => Entity is { HoldsMessages: true, MayFix: true } && (IsDeadShelf || HasChecked && _areAllDeferred || !HasChecked && Selected is { IsDeferred: true });
    public bool ShowsLiveNote => IsActiveShelf && !CanChange;
    public int DeferredCount => IsActiveShelf ? _all.Count(r => r.IsDeferred) : 0;
    public bool MayChange(BusMessage message) => Entity is { HoldsMessages: true, MayFix: true } && (IsDeadShelf || message.IsDeferred);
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
    public string GroupLabel => _fields.Group.IsError ? IsDeadShelf ? "Error" : "Group by" : _fields.Group.Label;
    public string GroupSpoken => _fields.Group.IsError && !IsDeadShelf ? "Group messages by a field" : $"Grouped by {GroupLabel}. Choose another field";
    public bool HasColumns => _fields.Columns.Count > 0;
    public bool HasManyColumns => _fields.Columns.Count > 1;
    public string? Column1 => ColumnLabel(0);
    public string? Column2 => ColumnLabel(1);
    public string? Column3 => ColumnLabel(2);
    public bool HasLoaded => _all.Count > 0;
    public bool MayFollow => Entity is { HoldsMessages: true, IsRabbit: false, IsPartitioned: false } entity && !entity.HidesMessages(Shelf) && _tail.IsNumberedInOrder;
    public bool ShowsListBar => HasLoaded || MayFollow;
    public string LiveSpoken => IsLive ? "Live is on. New messages show as they arrive" : "Live is off";
    public string LiveTip => IsNotDeliveredTab ? "Add new undelivered messages as they arrive (L)" : IsDeadShelf ? "Add new dead letters as they arrive (L)" : "Add new messages as they arrive (L). They stay in the list after your apps take them.";
    private string? ColumnLabel(int at) => at < _fields.Columns.Count ? _fields.Columns[at].Label : null;
    private bool IsChipOn => Chips.Any(c => c.IsOn);
    public string EmptyTitle => Search.Length > 0 || IsChipOn ? "No messages match" : Entity?.HidesMessages(Shelf) == true ? "Messages don’t stay here" : IsNotDeliveredTab ? "Nothing is stuck here" : IsDeadShelf ? "No dead letters" : "No active messages";
    public string EmptyText => Search.Length > 0 || IsChipOn ? "Clear the search or the filter above to see the rest."
        : Entity is { } entity && entity.HidesMessages(Shelf) ? $"Service Bus passes them on to {Plain.Show(entity.ForwardsTo)}, and lets no one read them on the way."
        : IsLive && MayFollow ? "New messages show up here as they arrive."
        : IsNotDeliveredTab ? NotDeliveredTip
        : IsDeadShelf ? "Messages that fail too often end up here." : "Messages show up here while they wait to be processed.";
    public string ActiveError => Chips.FirstOrDefault(c => c.IsOn)?.Error ?? "";
    public string SortText => (IsNewestFirst ? "Newest first" : "Oldest first") + (!HasMore ? "" : _readsBack ? ". Older messages aren’t loaded yet" : ". Newer messages aren’t loaded yet") + (IsCapped ? $". RabbitMQ hands out only the oldest {_all.Count:N0}" : "");
    public bool IsCapped => !HasMore && Entity is { IsRabbit: true } entity && _all.Count is Rabbit.RabbitBus.MostFromQuorum or >= Rabbit.RabbitBus.MostAtOnce && entity.Count(Shelf) > _all.Count;
    public bool CanLoadMore => HasMore && !IsLoading;
    public Task<bool> Whole { get; private set; } = Task.FromResult(true);
    public bool CanPurge => Entity is { HoldsMessages: true } entity && entity.MayPurge && (Rows.Count > 0 || AsksFirst) && !(IsActiveShelf && entity.RequiresSession);
    public int HiddenCount => _all.Count - Rows.Count;
    public int EditCount => _edits.Count;
    public IReadOnlyDictionary<long, MessageEdit> Edits =>
        _edits.Where(e => Entity is { } entity && e.Key.Place == Place(entity, Shelf)).ToDictionary(e => e.Key.Sequence, e => e.Value);
    private MessageFilter CurrentFilter => Chips.FirstOrDefault(c => c.IsOn) is { } on ? new(on.Error, Search, on.IsExact) { Field = _fields.Group, IsBlank = on.IsBlank } : new("", Search) { Field = _fields.Group };

    public void Attach(IBus? bus, QueueViews? views = null, SavedSearches? searches = null)
    {
        _views = views;
        _searches = searches ?? new SavedSearches();
        EndBulk(false);
        _loading.Cancel();
        _bus = bus;
        Entity = null;
        IsLive = false;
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
        var view = _views?.For(entity.Key) ?? (_views is null ? new QueueView(_fields.Group, _fields.Columns) : QueueView.Usual);
        UseGroup(filter.Error.Length > 0 ? filter.Field : view.Group);
        UseColumns(view.Columns);
        return await Load(filter);
    }

    private void UseGroup(MessageField field)
    {
        _fields.Group = field;
        OnPropertyChanged(nameof(GroupLabel));
        OnPropertyChanged(nameof(GroupSpoken));
    }

    private void UseColumns(IReadOnlyList<MessageField> columns)
    {
        if (_fields.Columns.SequenceEqual(columns)) return;
        _fields.Columns = columns;
        OnPropertyChanged(nameof(HasColumns));
        OnPropertyChanged(nameof(HasManyColumns));
        OnPropertyChanged(nameof(Column1));
        OnPropertyChanged(nameof(Column2));
        OnPropertyChanged(nameof(Column3));
        foreach (var row in _all) row.ColumnsChanged();
    }

    private void KeepView()
    {
        if (Entity is { } entity) _views?.Keep(entity.Key, new QueueView(_fields.Group, _fields.Columns));
    }

    public async Task GroupBy(MessageField field)
    {
        if (field == _fields.Group) return;
        UseGroup(field);
        KeepView();
        _showsAllChips = false;
        foreach (var chip in Chips) chip.IsOn = false;
        Chips = [];
        ApplyFilter();
        var rows = _all.ToList();
        await Task.Run(() => rows.ForEach(r => r.ValueOf(field)));
        if (field == _fields.Group) BuildChips(CurrentFilter);
    }

    public void ToggleColumn(MessageField field)
    {
        if (_fields.Columns.Contains(field)) UseColumns([.. _fields.Columns.Where(c => c != field)]);
        else if (_fields.Columns.Count < RowFields.Most) UseColumns([.. _fields.Columns, field]);
        KeepView();
    }

    private async Task<FieldPicker> Pick(FieldPicker picker, Func<IReadOnlyList<MessageField>, IEnumerable<FieldChoice>> choices, Action mark)
    {
        var sample = Rows.Take(SampledRows).Select(r => r.Message).ToList();
        picker.Offer([.. choices(await Task.Run(() => MessageField.In(sample)))]);
        mark();
        return picker;
    }

    public FieldPicker PickGroup(out Task ready)
    {
        var usual = new FieldChoice(MessageField.Error, IsDeadShelf ? "Error" : "Don’t group");
        var picker = new FieldPicker("Group by", "", true, choice => _ = GroupBy(choice.Field));
        ready = Pick(picker, found => [usual, .. found.Append(_fields.Group).Where(f => !f.IsError).Distinct().Select(f => new FieldChoice(f, f.Label))], () => picker.Mark(c => c.Field == _fields.Group, _ => true));
        return picker;
    }

    public FieldPicker PickColumns(out Task ready)
    {
        FieldPicker? picker = null;
        picker = new FieldPicker("Columns", ColumnsHint, false, choice =>
        {
            ToggleColumn(choice.Field);
            Mark();
        });
        ready = Pick(picker, found => found.Where(f => f is not { Source: FieldSource.Detail, Key: "subject" or "tries" }).Union(_fields.Columns).Select(f => new FieldChoice(f, f.Label)), Mark);
        return picker;

        void Mark()
        {
            var isFull = _fields.Columns.Count == RowFields.Most;
            picker!.Mark(c => _fields.Columns.Contains(c.Field), c => !isFull || _fields.Columns.Contains(c.Field));
            picker.Hint = isFull ? $"{RowFields.Most} is the most. Take one out to add another." : ColumnsHint;
        }
    }

    private static readonly string ColumnsHint = $"Add up to {RowFields.Most} fields to the list. Peekbus remembers them for this queue.";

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

    public SavedSearchPicker PickSearch() => new(_searches, SavedSearch.Of(CurrentFilter), Use);

    private async Task Use(SavedSearch search)
    {
        var filter = search.Filter;
        if (search.Field is { } field && field != _fields.Group)
        {
            var (entity, shelf) = (Entity, Shelf);
            UseGroup(field);
            _showsAllChips = false;
            Chips = [];
            var rows = _all.ToList();
            await Task.Run(() => rows.ForEach(r => r.ValueOf(field)));
            if (field != _fields.Group || entity?.Key != Entity?.Key || shelf != Shelf) return;
        }
        BuildChips(filter);
        Search = filter.Text;
        ApplyFilter();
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
        _tail.Restart();
        (_isRead, _liveFailures, _liveRows, _liveBytes) = (false, 0, 0, 0);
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
        if (isRead) _isRead = true;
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
        if (_isRead && !HasMore && Entity?.Count(Shelf) == _all.Count) _tail.Counted(_all.Count);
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
        var rows = await Task.Run(async () => Rowed(await bus.Peek(entity, shelf, from, size, cancel), _fields), cancel);
        return Took(rows, rows.Count >= size, r => r[^1].Message.Sequence + 1, cancel);
    }

    private async Task<List<MessageRow>?> ReadBack(IBus bus, BusEntity entity, int size, CancellationToken cancel)
    {
        var (shelf, before) = (Shelf, _next);
        var rows = await Task.Run(async () => await bus.PeekBack(entity, shelf, before, size, cancel) is { } read ? Rowed(read, _fields) : null, cancel);
        return rows is null ? null : Took(rows, rows.Count >= size, r => r[0].Message.Sequence, cancel);
    }

    private static List<MessageRow> Rowed(IReadOnlyList<BusMessage> messages, RowFields fields)
    {
        var group = fields.Group;
        var rows = new List<MessageRow>(messages.Count);
        foreach (var message in messages)
        {
            var row = new MessageRow(message, fields);
            _ = message.Error;
            row.ValueOf(group);
            rows.Add(row);
        }
        return rows;
    }

    private List<MessageRow> Took(List<MessageRow> rows, bool hasMore, Func<List<MessageRow>, long> next, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        HasMore = hasMore;
        if (rows.Count > 0) _next = next(rows);
        Prepare(rows);
        return rows;
    }

    private void Prepare(List<MessageRow> rows)
    {
        if (rows.Count > 0) _tail.Took(rows[^1].Message.Sequence);
        foreach (var row in rows)
        {
            row.IsEdited = Entity is { } entity && _edits.ContainsKey((Place(entity, Shelf), row.Message.Key));
            row.IsChecked = _wasChecked.Contains(row.Message.Key);
            if (Bulk is not null) row.Bulk = row.IsChecked ? BulkRow.Waiting : BulkRow.NotSelected;
        }
    }

    [RelayCommand]
    public void ToggleLive()
    {
        if (!MayFollow) return;
        IsLive = !IsLive;
        if (_isRead) Problem = "";
        (_liveFailures, _liveRows, _liveBytes) = (0, 0, 0);
    }

    public async Task CatchUp()
    {
        if (!IsLive || !_isRead || _isCatchingUp || IsLoading || Bulk is not null || !MayFollow || HasMore && !_readsBack || _bus is not { } bus || Entity is not { } entity) return;
        var (loading, all, shelf, isWhole) = (_loading, _all, Shelf, !HasMore);
        var loaded = shelf == Shelf.Active ? [] : all.ToList();
        _isCatchingUp = true;
        try
        {
            var (rows, counted) = await Task.Run(async () =>
            {
                var arrivals = await _tail.ReadNew(bus, entity, shelf, loaded, isWhole, loading.Token);
                return (Rowed(arrivals.Messages, _fields), arrivals.Counted);
            }, loading.Token);
            if (loading != _loading || all != _all || !IsLive || Bulk is not null) return;
            _tail.Counted(counted);
            _liveFailures = 0;
            if (rows.Count > 0) Arrive(rows);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            if (loading != _loading || ++_liveFailures < MostLiveFailures) return;
            IsLive = false;
            Problem = $"Live stopped. {Friendly.Explain(failure)}";
        }
        finally
        {
            _isCatchingUp = false;
        }
    }

    partial void OnSelectedChanged(MessageRow? value)
    {
        if (value is not null) value.IsNew = false;
    }

    private void Arrive(List<MessageRow> rows)
    {
        Prepare(rows);
        foreach (var row in rows) row.IsNew = IsDeadShelf;
        var isAfter = _all.Count == 0 || rows[0].Message.Sequence > _all[^1].Message.Sequence;
        _all.AddRange(rows);
        if (!isAfter) _all.Sort((a, b) => a.Message.Sequence.CompareTo(b.Message.Sequence));
        BuildChips(CurrentFilter);
        var filter = CurrentFilter with { Text = Search.Trim() };
        var matches = filter.IsEmpty ? rows : rows.Where(FilterRows(filter)).ToList();
        foreach (var row in matches) row.PropertyChanged += OnRowChanged;
        if (isAfter && IsNewestFirst) _rowList.InsertRange(0, matches.AsEnumerable().Reverse());
        else if (isAfter) _rowList.AddRange(matches);
        else
            foreach (var row in matches) _rowList.Insert(PlaceOf(row.Message.Sequence), row);
        if (matches.Count > 0) IsEmpty = false;
        Selected ??= Rows.FirstOrDefault();
        Describe();
        _liveRows += rows.Count;
        _liveBytes += rows.Sum(r => (long)r.Message.Body.Length);
        if (_liveRows < RowsPerRun && _liveBytes < BytesPerRun) return;
        IsLive = false;
        Problem = $"Live stopped after {_liveRows:N0} new messages to save memory. Refresh, then turn it on again.";
    }

    private int PlaceOf(long sequence)
    {
        var (low, high) = (0, _rowList.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_rowList[middle].Message.Sequence > sequence == IsNewestFirst) low = middle + 1;
            else high = middle;
        }
        return low;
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
        var field = _fields.Group;
        var known = Chips.Where(c => c.IsExact).ToDictionary(c => c.Error);
        var all = _all.Select(r => r.ValueOf(field)).Where(v => v.Length > 0 || !field.IsError).CountBy(v => v).OrderByDescending(c => c.Value).ToList();
        if (all is [{ Key: "" }]) all.Clear();
        var chips = all.Take(_showsAllChips ? MostChips : ChipLimit).Select(Chip).ToList();
        if (filter.Error.Length > 0 || filter.IsBlank)
        {
            var match = chips.Find(c => c.Error.Equals(filter.Error, StringComparison.OrdinalIgnoreCase))
                ?? (all.FindIndex(c => c.Key.Equals(filter.Error, StringComparison.OrdinalIgnoreCase)) is >= 0 and var at ? Chip(all[at]) : new ErrorChip(field, filter.Error, all.Where(c => filter.MatchesError(c.Key)).Sum(c => c.Value), filter.IsExactError));
            if (!chips.Contains(match)) chips.Insert(0, match);
            match.IsOn = true;
        }
        var left = all.Count - chips.Count(c => c.IsExact && c.Count > 0);
        HiddenChips = _showsAllChips ? 0 : left;
        LeftOutChips = _showsAllChips && left > 0 ? $"and {left:N0} more values" : "";
        if (!chips.SequenceEqual(Chips)) Chips = chips;

        ErrorChip Chip(KeyValuePair<string, int> error)
        {
            var chip = known.GetValueOrDefault(error.Key) ?? new ErrorChip(field, error.Key, error.Value, true);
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
        OnPropertyChanged(nameof(HasLoaded));
        OnPropertyChanged(nameof(MayFollow));
        OnPropertyChanged(nameof(ShowsListBar));
        CountChecked();
    }

    private string ActionCount(int count) => $"{count:N0}{(HasMore && !HasAllCounted ? "+" : "")} {(count == 1 ? "message" : "messages")}";
    private bool HasAllCounted => Entity is { CountsByPeeking: false } entity && _all.Count > 0 && _all.Count == entity.Count(Shelf);

    private static Func<MessageRow, bool> FilterRows(MessageFilter filter)
    {
        var matches = filter.CompileText();
        return row => filter.MatchesError(row.ValueOf(filter.Field)) && matches(row.Message);
    }

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
    {
        if (!_isCheckingMany && change.PropertyName == nameof(MessageRow.IsChecked)) CountChecked();
    }

    private void CountChecked()
    {
        var areAllDeferred = Rows.Where(r => r.IsChecked).All(r => r.IsDeferred);
        var hasTurned = areAllDeferred != _areAllDeferred;
        _areAllDeferred = areAllDeferred;
        CheckedCount = Rows.Count(r => r.IsChecked);
        if (hasTurned)
        {
            OnPropertyChanged(nameof(CanChange));
            OnPropertyChanged(nameof(ShowsLiveNote));
        }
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

    public void ForgetEdits(BusEntity entity, Shelf shelf, IEnumerable<long> sequences)
    {
        foreach (var sequence in sequences) _edits.Remove((Place(entity, shelf), sequence));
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
        if (HasMore || Entity is not { } entity) return;
        var present = _all.Select(r => r.Message.Key).ToHashSet();
        ForgetEdits(entity, Shelf, [.. Edits.Keys.Where(s => !present.Contains(s))]);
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

    public string IdOf(long key) => _all.Find(r => r.Message.Key == key)?.Message.MessageId is { } id && _all.Count(r => r.Message.MessageId == id) == 1 ? id : "";

    public string? EditOf(long key) => WholeEditOf(key)?.Body;

    public MessageEdit? WholeEditOf(long key) => Entity is { } entity ? _edits.GetValueOrDefault((Place(entity, Shelf), key)) : null;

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
        foreach (var row in _all) (row.Bulk, row.IsEdited) = (null, WholeEditOf(row.Message.Key) is not null);
        BulkApplied?.Invoke();
    }

    internal BulkSource SourceOf(BusMessage message) =>
        new(message.Key, message, _beforeBulk.TryGetValue(message.Key, out var before) ? before : WholeEditOf(message.Key));

    internal void ApplyBulk(IReadOnlyList<BulkResult> results)
    {
        if (Entity is not { } entity) return;
        var byKey = results.ToDictionary(r => r.Key);
        foreach (var key in _beforeBulk.Keys.Where(k => byKey.GetValueOrDefault(k) is not { Row.IsChange: true }).ToList()) Restore(key);
        foreach (var result in results)
        {
            if (!result.Row.IsChange) continue;
            var key = result.Key;
            if (!_beforeBulk.ContainsKey(key)) _beforeBulk[key] = WholeEditOf(key);
            _edits[(Place(entity, Shelf), key)] = new MessageEdit(result.Body, result.Properties);
        }
        foreach (var row in _all) (row.Bulk, row.IsEdited) = (byKey.GetValueOrDefault(row.Message.Key)?.Row ?? BulkRow.NotSelected, WholeEditOf(row.Message.Key) is not null);
        BulkApplied?.Invoke();
    }

    private void Restore(long key)
    {
        if (Entity is not { } entity || !_beforeBulk.Remove(key, out var before)) return;
        if (before is null) _edits.Remove((Place(entity, Shelf), key));
        else _edits[(Place(entity, Shelf), key)] = before;
    }

    public void Edit(long sequence, string? body) => Keep(sequence, new MessageEdit(body, WholeEditOf(sequence)?.Properties ?? MessageEdit.None));

    public void ForgetProperties(long sequence) => Keep(sequence, new MessageEdit(EditOf(sequence), MessageEdit.None));

    public IReadOnlyList<MessageProperty> PropertiesOf(BusMessage message) => WholeEditOf(message.Key) is { Properties.Count: > 0 } edit
        ? [.. message.Properties.Select(p => edit.Properties.TryGetValue(p.Name, out var value) ? p with { Value = value, Before = p.Value } : p)] : message.Properties;

    private void Keep(long sequence, MessageEdit edit)
    {
        if (Entity is null) return;
        if (edit.IsEmpty) _edits.Remove((Place(Entity, Shelf), sequence));
        else _edits[(Place(Entity, Shelf), sequence)] = edit;
        if (_all.Find(r => r.Message.Key == sequence) is { } row) row.IsEdited = !edit.IsEmpty;
    }
}

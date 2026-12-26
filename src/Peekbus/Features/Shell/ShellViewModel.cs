using Peekbus.Features.Alerts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Ai;
using Peekbus.Features.Bus;
using Peekbus.Features.Commands;
using Peekbus.Features.Compare;
using Peekbus.Features.Compose;
using Peekbus.Features.Connections;
using Peekbus.Features.Entities;
using Peekbus.Features.EntitySettings;
using Peekbus.Features.Export;
using Peekbus.Features.Import;
using Peekbus.Features.Flow;
using Peekbus.Features.Docker;
using Peekbus.Features.Messages;
using Peekbus.Features.Plans;
using Peekbus.Features.Removed;
using Peekbus.Features.Terminal;
using Peekbus.Features.Updates;
using Peekbus.Features.Trends;
using Peekbus.Features.Settings;
using Peekbus.Platform;

namespace Peekbus.Features.Shell;

public sealed record Question(string Text, string Yes, Action Accept)
{
    public string No { get; init; } = "Stay here";
    public bool CanAccept => Yes.Length > 0;
}

public sealed partial class ShellViewModel : ObservableObject
{
    private const int LeastCountSeconds = 20;
    private const int CountRest = 10;
    private static readonly TimeSpan CopiesCheckedEvery = TimeSpan.FromHours(1);

    private readonly ConnectionStore _store;
    private readonly INamespaceFinder _finder;
    private readonly IAzureAccounts _accounts;
    private readonly IAiModels _aiModels;
    private readonly AiSettings _aiSettings;
    private readonly PreferenceStore _preferences;
    private AskViewModel? _conversation;
    private readonly Dictionary<string, ComposeViewModel> _drafts = [];
    private ScheduledRuns? _runs;
    private static readonly TimeSpan SoonEnoughForFocus = TimeSpan.FromSeconds(1);
    private readonly OpeningMark _opening;
    private Task _warming = Task.CompletedTask;
    private IBus? _warmed;
    private bool _opensNothing;
    private bool _mustReopen;
    private bool _isOpeningItself;
    private bool _isLateReview;
    private readonly WriteLock _writeLock;
    private IReadOnlyList<BusEntity> _entities = [];
    private IBus? _bus;
    private DateTimeOffset _countsRead;
    private Task? _refresh;
    private CancellationTokenSource _reading = new();
    private int _entries;
    private bool _tickedByReview;
    private Action? _afterReading;
    private bool _isOpeningByIntent;
    private readonly TimeProvider _clock;
    private readonly DeadLetterWatch _watch = new();
    private readonly TrendLog _trends = new();
    private readonly IContainers _containers;
    private DateTimeOffset _copiesChecked;

    public ShellViewModel(ConnectionStore store, AppFolder folder, INamespaceFinder finder, IAzureAccounts accounts, IAiModels aiModels, IContainers containers, IReleases releases, Version version, TimeProvider clock)
    {
        Updates = new UpdatesViewModel(releases, folder, version, clock);
        _store = store;
        _finder = finder;
        _accounts = accounts;
        _aiModels = aiModels;
        _containers = containers;
        _aiSettings = new AiSettings(folder);
        _clock = clock;
        _opening = new OpeningMark(folder);
        _copiesChecked = clock.GetUtcNow();
        _preferences = new PreferenceStore(folder);
        _writeLock = new WriteLock(clock, () => Connection is { } connection && _store.IsKeptReadOnly(connection));
        _writeLock.Last(_preferences.Read().UnlockLength);
        _watch.Start(_preferences.Read().AlertLeast);
        Messages = new MessagesViewModel();
        Export = new ExportViewModel(Messages, clock);
        Inspector = new InspectorViewModel(Messages);
        Inspector.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(InspectorViewModel.CanCopy)) OnPropertyChanged(nameof(CanCopy));
        };
        Tree = new EntityTreeViewModel(folder);
        Tree.Opened += entity =>
        {
            if (!_isOpeningByIntent && Messages.Entity?.Key != Destination(entity).Key)
                _ = Open(entity, BestShelf(entity), MessageFilter.None);
        };
        Tree.Hovered += entity => _ = _bus?.Warm(entity, BestShelf(entity));
        Commands = new CommandBarViewModel(() => new CommandContext(_entities, Messages.Entity?.Key ?? "", _writeLock.IsOpen)
            { OtherConnections = OtherConnections, UnlockLabel = _writeLock.IsBarred ? "" : _writeLock.UnlockLabel, CanExport = CanExport, CanImport = CanImport, CanCompare = CanCompare, HasRemoved = HasRemoved }, intent => _ = Run(intent));
        Messages.BulkApplied += () =>
        {
            if (Plan is { IsReviewing: true, Plan.Action: PlanAction.Resend }) FollowSelection();
        };
        Messages.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MessagesViewModel.CheckedCount)) FollowSelection();
            if (change.PropertyName is nameof(MessagesViewModel.CheckedCount) or nameof(MessagesViewModel.Rows) or nameof(MessagesViewModel.ShownText)) OnPropertyChanged(nameof(ShowsExport));
            if (change.PropertyName is nameof(MessagesViewModel.CanChange) or nameof(MessagesViewModel.AsksFirst) or nameof(MessagesViewModel.Bulk)) OnPropertyChanged(nameof(CanFix));
            if (change.PropertyName is nameof(MessagesViewModel.Entity) or nameof(MessagesViewModel.Shelf)) ShowTrend();
            if (change.PropertyName == nameof(MessagesViewModel.Entity))
            {
                ShowSubscriptions();
                OnPropertyChanged(nameof(NewMessageHint));
                OnPropertyChanged(nameof(MayWrite));
                OnPropertyChanged(nameof(MayImport));
                ShowReading();
            }
        };
    }

    public MessagesViewModel Messages { get; }
    public ExportViewModel Export { get; }
    public UpdatesViewModel Updates { get; }
    public InspectorViewModel Inspector { get; }
    public EntityTreeViewModel Tree { get; }
    public CommandBarViewModel Commands { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(OtherConnections))]
    private IReadOnlyList<Connection> _connections = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ConnectionName), nameof(IsConnected), nameof(CanRemove), nameof(IsSample), nameof(OtherConnections), nameof(IsProduction), nameof(MarkLabel), nameof(CanCompare))]
    private Connection? _connection;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWorking), nameof(IsConnecting), nameof(IsSample), nameof(IsAlerting))]
    private ConnectViewModel? _connect;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWorking), nameof(IsSettingUpAi), nameof(IsChoosingSettings), nameof(IsSample), nameof(IsAlerting))]
    private AiAppsViewModel? _aiApps;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWorking), nameof(IsConnecting), nameof(IsChoosingSettings), nameof(IsSample), nameof(IsAlerting))]
    private SettingsViewModel? _settings;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPlanning), nameof(IsShowingDetails), nameof(IsInspecting), nameof(ShowsSide), nameof(RemovedSpan))]
    private PlanViewModel? _plan;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSearchingEverywhere), nameof(CanFix), nameof(IsReadingEntity), nameof(IsShowingDetails), nameof(IsInspecting))]
    private EverywhereViewModel? _everywhere;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsMapping), nameof(ShowsSide), nameof(CanFix), nameof(IsReadingEntity), nameof(IsShowingDetails), nameof(IsInspecting))]
    private FlowMapViewModel? _flow;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsComparing), nameof(ShowsSide), nameof(CanFix), nameof(IsReadingEntity), nameof(IsShowingDetails), nameof(IsInspecting))]
    private CompareViewModel? _compare;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsShowingRemoved), nameof(ShowsSide), nameof(CanFix), nameof(IsReadingEntity), nameof(IsShowingDetails), nameof(IsInspecting))]
    private RemovedViewModel? _removed;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsComparingMessages), nameof(ShowsSide), nameof(CanFix), nameof(IsReadingEntity), nameof(IsShowingDetails), nameof(IsInspecting))]
    private MessagePairViewModel? _pair;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsShowingDetails), nameof(IsInspecting))]
    private EntitySettingsViewModel? _details;

    [ObservableProperty]
    private Trend? _trend;

    [ObservableProperty]
    private bool _hasRemoved;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAskingAi), nameof(CanFix), nameof(IsReadingEntity), nameof(IsShowingDetails), nameof(IsInspecting))]
    private AskViewModel? _ask;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsComposing), nameof(CanFix), nameof(CanCopy), nameof(IsReadingEntity), nameof(IsShowingDetails), nameof(IsInspecting))]
    private ComposeViewModel? _compose;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAsking))]
    private Question? _question;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAlerting))]
    private DeadLetterAlert? _alert;

    [ObservableProperty]
    private string _problem = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasCrashed))]
    private string _crashPath = "";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private IReadOnlyList<BusEntity> _subscriptions = [];

    [ObservableProperty]
    private string _noSubscriptions = "";

    [ObservableProperty]
    private bool _isSlowed;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLoading), nameof(IsWaiting), nameof(HasProgress), nameof(HasNoProgress))]
    private Listing? _loading;

    public TimeSpan CountsEvery { get; private set; } = TimeSpan.FromSeconds(LeastCountSeconds);
    public bool IsLoading => Loading is not null;
    public bool IsWaiting => Loading is null;
    public bool HasProgress => Loading is { Topics: > 0 };
    public bool HasNoProgress => Loading is { Topics: 0 };

    public string ConnectionName => Connection?.Name ?? "No connection";
    public IReadOnlyList<Connection> OtherConnections => [.. Connections.Where(c => c.Id != Connection?.Id)];
    public bool IsConnected => Connection is not null;
    public bool CanCompare => Connection is { Kind: not ConnectionKind.Sample };
    public bool CanRemove => Connection is { Kind: not ConnectionKind.Sample };
    public bool IsSample => Connection is { Kind: ConnectionKind.Sample } && IsWorking;
    public bool IsConnecting => Connect is not null && Settings is null;
    public bool IsWorking => Connect is null && AiApps is null && Settings is null;
    public bool IsChoosingSettings => Settings is not null && AiApps is null;
    public bool IsSettingUpAi => AiApps is not null;
    public bool IsProduction => Connection is { IsProduction: true };
    public string MarkLabel => IsProduction ? "Remove the production mark" : "Mark as production";
    public bool IsAlerting => Alert is not null && IsWorking;
    public bool IsWatching => _watch.IsOn && _bus is not null;
    public bool HasCrashed => CrashPath.Length > 0;
    public bool CanExport => Messages.Rows.Count > 0 && IsReadingEntity && IsWorking;
    public bool ShowsExport => Messages is { HasChecked: false, Rows.Count: > 0 };
    public bool IsPlanning => Plan is not null;
    public bool IsShowingDetails => Details is not null && Plan is null && IsReadingEntity;
    public bool IsInspecting => Plan is null && Compose is null && !IsShowingDetails;
    public bool MayWrite => Messages.Entity is { MaySend: true };
    public bool MayImport => Messages.Entity is { MaySend: true } entity && (!entity.IsRabbit || entity.Kind == EntityKind.Queue);
    public bool CanImport => MayImport && IsReadingEntity && IsWorking && _bus is not null && Plan is not { IsRunning: true };
    private bool NeedsUnlockToRead => Messages.Entity?.ReadCost == ReadCost.UsesDelivery && !IsUnlocked;
    public string ReadLabel => NeedsUnlockToRead ? _writeLock.UnlockLabel : Messages.Entity?.ReadCost == ReadCost.UsesDelivery ? "Read once" : "Read messages";
    public string ReadNote => NeedsUnlockToRead && _writeLock.IsBarred ? $"Reading this queue can lose messages, and changes are off for {ConnectionName}." : Messages.Entity?.ReadCost == ReadCost.UsesDelivery ? "Peekbus asks again before every read of this queue." : $"Peekbus won’t ask again until you leave {ConnectionName}.";
    public string NewMessageHint => $"Write a message to {(Messages.Entity is { } entity ? entity.SendTarget : "this queue")} ({(OperatingSystem.IsMacOS() ? "⌘N" : "Ctrl N")})";
    public bool IsComposing => Compose is not null;
    public bool CanCopy => Inspector.CanCopy;
    public bool IsSearchingEverywhere => Everywhere is not null;
    public bool IsAskingAi => Ask is not null;
    public bool IsMapping => Flow is not null;
    public bool ShowsSide => Flow is null && Compare is null && Pair is null && (Removed is null || Plan is not null);
    public int RemovedSpan => Plan is null ? 3 : 1;
    public bool IsComparing => Compare is not null;
    public bool IsComparingMessages => Pair is not null;
    public bool IsShowingRemoved => Removed is not null;
    public bool IsReadingEntity => Everywhere is null && Ask is null && Flow is null && Compose is null && Compare is null && Pair is null && Removed is null;
    public bool CanFix => Messages is { CanChange: true, AsksFirst: false, Bulk: null } && IsReadingEntity;
    public bool IsAsking => Question is not null;
    public bool IsUnlocked => _writeLock.IsOpen;
    public bool IsReadOnly => !IsUnlocked;
    public string LockText => _writeLock.IsBarred ? "Always read-only" : IsUnlocked ? $"Unlocked, {Math.Ceiling(_writeLock.Remaining.TotalMinutes):F0} min left" : "Read-only";
    public string LockHint => _writeLock.IsBarred ? $"Changes are off for {ConnectionName}. Open Settings" : IsUnlocked ? "Make read-only now" : $"Allow send, resend, delete and purge for {_writeLock.Length.TotalMinutes:F0} minutes";

    public event Action<Look>? LookChosen;
    public event Action<DeadLetterAlert>? Alerted;
    public event Action? ExportAsked;
    public event Action? ImportAsked;

    partial void OnEverywhereChanged(EverywhereViewModel? value)
    {
        if (value is null) Inspector.EndPreview();
    }

    public async Task Start(OpenRequest? request = null)
    {
        Updates.Watch(_preferences.Read().TellsAboutVersions);
        Connections = _store.Load();
        _opensNothing = _opening.WasLeft();
        if (Named(request?.Name) is { } named) await Enter(named);
        else if (Connections.Count == 0) ShowConnect();
        else
        {
            var entering = Enter(Connections[0]);
            if (request is { Folder.Length: > 0 }) SearchFolder(request.Folder);
            await entering;
            return;
        }
        if (request is { Folder.Length: > 0 }) SearchFolder(request.Folder);
    }

    private Connection? Named(string? name) => name is { Length: > 0 } ? OpenRequest.Find(Connections, name) : null;

    public async Task Follow(OpenRequest request)
    {
        Connections = _store.Load();
        if (request.Folder.Length > 0) SearchFolder(request.Folder);
        else if (Named(request.Name) is { } named)
        {
            if (named.Id != Connection?.Id || _bus is null) await Use(named);
            else LeaveForm();
        }
    }

    private void SearchFolder(string folder)
    {
        ShowConnect();
        Connect!.LookIn(folder);
    }

    [RelayCommand]
    private void ShowAiApps()
    {
        if (Settings is null)
        {
            if (Connection is null) return;
            LeaveForm();
        }
        var connection = Connection ?? Connection.Sample;
        AiApps = new AiAppsViewModel(connection, Environment.ProcessPath ?? "Peekbus", isAllowed =>
        {
            _store.Change(connection.Id, c => c with { AiMayRead = isAllowed });
            Reload(connection.Id);
        }, () =>
        {
            AiApps = null;
            Settings?.ShowRules();
        });
    }

    private void Reload(string id)
    {
        Connections = _store.Load();
        if (Connection?.Id == id && Connections.FirstOrDefault(c => c.Id == id) is { } changed) Connection = changed;
        if (Plan is { } plan) plan.IsProduction = IsProduction;
        foreach (var draft in _drafts.Values) draft.IsProduction = IsProduction;
    }

    [RelayCommand]
    private void ToggleProduction()
    {
        if (Connection is not { } connection || !CanRemove) return;
        try
        {
            _store.Change(connection.Id, c => c with { IsProduction = !connection.IsProduction });
            Reload(connection.Id);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Problem = $"Peekbus couldn’t save the production mark. {failure.Message}";
        }
    }

    [RelayCommand]
    private Task OpenAlert() => Alert is { } alert ? Open(_entities.FirstOrDefault(e => e.Key == alert.Worst.Key && e.Kind == alert.Worst.Kind) ?? alert.Worst, alert.Worst is { DeadLetters: 0, NotDelivered: > 0 } ? Shelf.NotDelivered : Shelf.DeadLetters, MessageFilter.None) : Task.CompletedTask;

    [RelayCommand]
    private void DismissCrash() => CrashPath = "";

    [RelayCommand]
    private void DismissAlert()
    {
        _watch.Dismiss();
        Alert = null;
    }

    [RelayCommand]
    public void ShowSettings()
    {
        AiApps = null;
        if (Settings is not null) return;
        var page = new SettingsViewModel(_preferences, _store, _aiSettings, _aiModels, Prefer, FollowRules, ShowAiApps, LeaveSettings);
        Settings = page;
        _ = page.FindModels();
    }

    private void Prefer(Preferences preferences)
    {
        _writeLock.Last(preferences.UnlockLength);
        _watch.Start(preferences.AlertLeast);
        Alert = _watch.Alert;
        Updates.Watch(preferences.TellsAboutVersions);
        LookChosen?.Invoke(preferences.Look);
        ShowLock();
    }

    private void FollowRules(string id)
    {
        var usedWebSockets = Connection?.UsesWebSockets;
        Reload(id);
        if (Connection?.Id != id) return;
        ShowLock();
        _conversation?.PermissionChanged();
        if (Connection.UsesWebSockets != usedWebSockets) _mustReopen = !_mustReopen;
    }

    private void CloseSettings()
    {
        var hasNewModels = Settings is { HasNewModels: true };
        Settings = null;
        if (hasNewModels) _ = _conversation?.FollowSettings();
    }

    private void LeaveSettings()
    {
        CloseSettings();
        if (_mustReopen && MayLeave("Reconnect", () => _ = Reconnect())) _ = Reconnect();
    }

    private async Task Reconnect()
    {
        if (Connection is not { } connection) return;
        var (place, shelf) = (Messages.Entity, Messages.Shelf);
        await Enter(connection);
        if (place is not null && Connection?.Id == connection.Id && Messages.Entity?.Key != place.Key && Plan is null && IsReadingEntity) await Open(place, shelf, MessageFilter.None);
    }

    [RelayCommand]
    private void ShowConnect()
    {
        LeaveForm();
        Connect = new ConnectViewModel(_store, _finder, _accounts, _containers, connection =>
        {
            Connect = null;
            Connections = _store.Load();
            _ = Use(connection);
        }, () => Connect = null, IsConnected);
    }

    private void LeaveForm()
    {
        Connect?.Abandon();
        Connect = null;
        AiApps = null;
        CloseSettings();
    }

    [RelayCommand]
    private Task Use(Connection connection) =>
        MayLeave($"Switch to {connection.Name}", () => _ = Enter(connection)) ? Enter(connection) : Task.CompletedTask;

    private bool IsChanging()
    {
        if (Plan is { IsRunning: true } running) Question = new Question($"“{running.Plan.Title}” is still running. Stop it or wait for it to finish first.", "", () => { });
        else if (_drafts.Values.Any(d => d.IsRunning)) Question = new Question("Messages are still being sent. Stop it or wait for it to finish first.", "", () => { });
        else return false;
        return true;
    }

    public bool MayLeave(string yes, Action leave)
    {
        if (IsChanging()) return false;
        var unsent = _drafts.Values.Count(d => d.IsDirty);
        if (Messages.EditCount == 0 && unsent == 0) return true;
        if (unsent > 0)
        {
            var edits = Messages.EditCount == 0 ? "" : $" and {(Messages.EditCount == 1 ? "1 edit" : $"{Messages.EditCount} edits")}";
            Question = new Question($"You have {(unsent == 1 ? "1 unsent message" : $"{unsent} unsent messages")}{edits}. Leaving drops {(unsent == 1 && Messages.EditCount == 0 ? "it" : "them")}.", yes, leave);
            return false;
        }
        Question = new Question(
            Messages.EditCount == 1 ? "1 edited message hasn’t been resent. Leaving drops the edit." : $"{Messages.EditCount} edited messages haven’t been resent. Leaving drops the edits.",
            yes, leave);
        return false;
    }

    [RelayCommand]
    private void AcceptQuestion()
    {
        if (Question is { Yes.Length: > 0 } && IsChanging()) return;
        var accept = Question?.Accept;
        Question = null;
        accept?.Invoke();
    }

    [RelayCommand]
    private void DismissQuestion() => Question = null;

    private async Task Enter(Connection connection)
    {
        var entry = ++_entries;
        _mustReopen = false;
        Leave();
        _runs = new ScheduledRuns(_store, connection, _clock);
        Connection = connection;
        ShowLock();
        HasRemoved = _store.CopiesOf(connection).Any;
        ShowEntities(_store.CachedEntities(connection));
        try
        {
            var opened = new GuardedBus(await Task.Run(() => _store.Open(connection)), _writeLock);
            if (entry != _entries)
            {
                await opened.DisposeAsync();
                return;
            }
            _bus = opened;
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            if (entry != _entries) return;
            _entities = [];
            Problem = Friendly.Explain(failure);
            return;
        }
        Messages.Attach(_bus, new QueueViews(_store, connection), new SavedSearches(_store, connection));
        if (_opensNothing)
        {
            _opensNothing = false;
            await RefreshCounts();
            if (entry == _entries) Question = new Question("Peekbus closed unexpectedly while it was opening messages last time, so it didn’t open any by itself now. Click a queue to read it.", "", () => { }) { No = "OK" };
            return;
        }
        _isOpeningItself = true;
        _opening.Make();
        await Task.WhenAll(OpenWorst(entry), RefreshCounts());
        await OpenWorst(entry);
        await _warming;
        if (entry == _entries) EndOpening();
    }

    public void EndOpening()
    {
        if (!_isOpeningItself) return;
        _opening.Clear();
        _isOpeningItself = false;
    }

    private void Leave()
    {
        LeaveForm();
        Everywhere?.Close();
        Flow?.Close();
        Compare?.Close();
        Pair = null;
        Details?.Close();
        Removed = null;
        HasRemoved = false;
        _trends.Forget();
        Trend = null;
        _conversation?.Abandon();
        _conversation = Ask = null;
        Compose = null;
        _drafts.Clear();
        Question = null;
        _reading.Cancel();
        _reading = new CancellationTokenSource();
        _refresh = null;
        _countsRead = default;
        EndOpening();
        IsRefreshing = false;
        Loading = null;
        if (_bus is { } previous) _ = previous.DisposeAsync().AsTask();
        _bus = null;
        _writeLock.Close();
        ShowLock();
        Plan = null;
        Problem = "";
        Messages.Attach(null);
        Tree.Clear();
        _watch.Forget();
        Alert = null;
        Export.Dismiss();
    }

    private Task OpenWorst(int entry) =>
        entry == _entries && Messages.Entity is null && _entities.Where(e => e.HoldsMessages).MaxBy(e => e.DeadLetters) is { DeadLetters: > 0 } worst
            ? Open(worst, Shelf.DeadLetters, MessageFilter.None) : Task.CompletedTask;

    private static Shelf BestShelf(BusEntity entity) => entity.DeadLetters > 0 ? Shelf.DeadLetters : entity.NotDelivered > 0 ? Shelf.NotDelivered : Shelf.Active;

    [RelayCommand]
    private void RemoveConnection()
    {
        if (Connection is not { } connection || Plan is { IsRunning: true }) return;
        if (_drafts.Values.Any(d => d.IsRunning))
        {
            Question = new Question("Messages are still being sent. Stop it or wait for it to finish first.", "", () => { });
            return;
        }
        Question = new Question($"Forget {connection.Name}? This deletes its saved connection{(HasRemoved ? " and the copies of messages you removed" : "")} from this computer. Nothing changes {(connection.IsRabbit ? "in RabbitMQ" : "in Azure")}.", "Forget it", () => _ = Forget(connection));
    }

    private async Task Forget(Connection connection)
    {
        _entries++;
        _store.Remove(connection);
        Connections = _store.Load();
        if (Connections.Count > 0)
        {
            await Enter(Connections[0]);
            return;
        }
        Leave();
        ShowEntities([]);
        Connection = null;
        ShowConnect();
    }

    [RelayCommand]
    public async Task Refresh()
    {
        if (_bus is null && Connection is { } connection)
        {
            await Enter(connection);
            return;
        }
        await Task.WhenAll(RefreshCounts(), Messages.Reload());
    }

    private async Task RefreshAfterChange(PlanViewModel done)
    {
        var isSendAgain = done.Plan.Action is PlanAction.SendAgain or PlanAction.Import;
        HasRemoved = Connection is { } connection && _store.CopiesOf(connection).Any;
        if (Removed is { } removed) _ = removed.Read();
        if (done is { Plan.Action: PlanAction.Resend, DoneCount: > 0 } && Messages.Entity?.Key == done.Plan.Entity.Key) Messages.EndBulk(true);
        if (done.IsClean && !isSendAgain)
        {
            Messages.ForgetEdits(done.Plan.Entity, done.Plan.Shelf, done.Sequences);
            if (Messages.Entity?.Key == done.Plan.Entity.Key && Messages.Shelf == done.Plan.Shelf)
                Messages.RemoveRows(done.Plan.Action == PlanAction.Purge ? [.. Messages.Rows.Select(r => r.Message.Key)] : done.Sequences);
        }
        await (isSendAgain || done.Plan.Target is not null ? RefreshCounts() : Recount(done.Plan.Entity));
        if ((Messages.Entity?.Key == done.Plan.Entity.Key || done.Plan.Action == PlanAction.Import && Messages.Entity?.SendTarget == done.Plan.Entity.SendTarget) && await Messages.Reload(true) && await Messages.Whole) Messages.ForgetMissingEdits();
    }

    public bool PausesCounts => Plan is { IsRunning: true, PerSecond: 0, IsPaused: false };

    public Task RefreshCounts() => _refresh is { IsCompleted: false } running ? running : _refresh = ReadCounts();

    private void WarmFirst(IBus bus)
    {
        if (_warmed == bus || !_isOpeningItself || Messages.Entity is not null || _entities.FirstOrDefault(e => e.Kind == EntityKind.Queue && !e.IsRabbit) is not { } queue) return;
        _warmed = bus;
        _warming = bus.Warm(queue, Shelf.Active);
    }

    private async Task ReadCounts()
    {
        if (_bus is not { } bus || Connection is not { } connection) return;
        var isFirst = _entities.Count == 0;
        var isReading = true;
        var started = _clock.GetTimestamp();
        IsRefreshing = true;
        Loading = isFirst ? new Listing([], 0, 0) : null;
        Status = isFirst ? "Reading queues and topics" : "Updating counts";
        var progress = new Progress<Listing>(listing =>
        {
            if (!isReading || bus != _bus) return;
            Status = isFirst ? listing.Text : $"Updating counts, {listing.Percent:F0}%";
            if (!isFirst)
            {
                WarmFirst(bus);
                return;
            }
            Loading = listing;
            ShowEntities(listing.Entities);
            WarmFirst(bus);
        });
        try
        {
            var entities = await bus.ListEntities(progress, _reading.Token);
            if (bus != _bus) return;
            Problem = "";
            _countsRead = _clock.GetUtcNow();
            CountsEvery = TimeSpan.FromSeconds(Math.Max(LeastCountSeconds, CountRest * _clock.GetElapsedTime(started).TotalSeconds));
            ShowEntities(entities);
            _trends.Read(entities, _countsRead);
            ShowTrend();
            var hasRisen = _watch.Read(entities);
            Alert = _watch.Alert;
            if (hasRisen && Alert is { } alert) Alerted?.Invoke(alert);
            await _store.Cache(connection, entities);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            if (bus == _bus) Problem = Friendly.Explain(failure);
        }
        finally
        {
            isReading = false;
            if (bus == _bus)
            {
                Loading = null;
                IsRefreshing = false;
                Tick();
            }
        }
    }

    private async Task Recount(BusEntity entity)
    {
        if (_bus is not { } bus) return;
        try
        {
            var counted = await bus.Recount(entity, _reading.Token);
            if (bus != _bus) return;
            ShowEntities([.. _entities.Select(e => e.Key == counted.Key && e.Kind == counted.Kind ? counted : e)]);
            _trends.Read(_entities, _clock.GetUtcNow());
            ShowTrend();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            if (bus == _bus) Problem = Friendly.Explain(failure);
        }
    }

    private void ShowTrend() => Trend = _trends.Of(Messages.Entity, Messages.Shelf);

    private void ShowSubscriptions()
    {
        IReadOnlyList<BusEntity> found = Messages.Entity is { Kind: EntityKind.Topic } topic
            ? [.. _entities.Where(e => e.Kind == EntityKind.Subscription && e.Topic == topic.Name)] : [];
        if (!found.SequenceEqual(Subscriptions)) Subscriptions = found;
        NoSubscriptions = found.Count > 0 || Messages.Entity is not { Kind: EntityKind.Topic } ? ""
            : Messages.Entity.IsRabbit ? "Nothing is bound to this exchange, so messages sent to it are dropped."
            : IsLoading ? "Peekbus hasn’t read this topic’s subscriptions yet." : "Nothing subscribes to this topic, so messages sent to it are dropped.";
    }

    [RelayCommand]
    private Task OpenEntity(BusEntity entity) => Open(entity, BestShelf(entity), MessageFilter.None);

    [RelayCommand]
    private Task OpenTarget(BusEntity entity) =>
        _entities.FirstOrDefault(e => e.Kind != EntityKind.Subscription && e.Name.Equals(entity.ForwardsTo, StringComparison.OrdinalIgnoreCase)) is { } target ? OpenEntity(target) : Task.CompletedTask;

    private void ShowEntities(IReadOnlyList<BusEntity> entities)
    {
        _entities = entities;
        Tree.Show(entities);
        Flow?.Show(entities);
        foreach (var draft in _drafts.Values) draft.Show(entities);
        if (Messages.Entity is { } open && entities.FirstOrDefault(e => e.Key == open.Key && e.Kind == open.Kind) is { } updated) Messages.Counted(updated);
        ShowSubscriptions();
    }

    public void CheckPace() => IsSlowed = _bus?.IsSlowed(IsLoading) == true;

    public void Tick()
    {
        ShowLock();
        Compose?.Tick();
        if (_clock.GetUtcNow() - _copiesChecked >= CopiesCheckedEvery) _ = DeleteOldCopies();
        if (IsRefreshing) return;
        Status = Problem.Length > 0 ? "Counts may be out of date"
            : _countsRead == default ? ""
            : (_clock.GetUtcNow() - _countsRead).TotalSeconds is var age and >= 5 ? $"Counts read {age:F0} s ago" : "Counts are current";
    }

    private async Task DeleteOldCopies()
    {
        _copiesChecked = _clock.GetUtcNow();
        await Task.Run(_store.DeleteOldCopies);
        HasRemoved = Connection is { } connection && _store.CopiesOf(connection).Any;
        if (Removed is { } removed) await removed.Read();
    }

    [RelayCommand]
    private void ToggleLock()
    {
        if (_writeLock.IsOpen)
        {
            _writeLock.Close();
            StopChanges();
        }
        else _writeLock.Open();
        ShowLock();
        if (_writeLock.IsBarred) ShowSettings();
    }

    private void StopChanges()
    {
        Plan?.StopCommand.Execute(null);
        foreach (var draft in _drafts.Values) draft.StopCommand.Execute(null);
    }

    private void ShowLock()
    {
        _writeLock.Check();
        if (_writeLock.IsBarred) StopChanges();
        OnPropertyChanged(nameof(IsUnlocked));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(LockText));
        OnPropertyChanged(nameof(LockHint));
        ShowReading();
        Plan?.LockChanged();
        Compose?.LockChanged();
    }

    private void ShowReading()
    {
        OnPropertyChanged(nameof(ReadLabel));
        OnPropertyChanged(nameof(ReadNote));
    }

    [RelayCommand]
    private async Task ReadMessages()
    {
        if (NeedsUnlockToRead) ToggleLock();
        else if (Messages.AsksFirst)
        {
            var next = _afterReading;
            _afterReading = null;
            if (await Messages.ReadAnyway()) await SelectAll(next);
        }
    }

    private async Task SelectAll(Action? review)
    {
        if (review is null) return;
        var (entity, shelf, started) = (Messages.Entity, Messages.Shelf, _clock.GetTimestamp());
        if (!await Messages.Whole || Messages.Rows.Count == 0) return;
        if (!IsReadingEntity || Connect is not null || Settings is not null || AiApps is not null || Messages.Entity?.Key != entity?.Key || Messages.Shelf != shelf) return;
        Messages.CheckAll(true);
        _isLateReview = _clock.GetElapsedTime(started) > SoonEnoughForFocus;
        review();
        _isLateReview = false;
    }

    private void BeforeReadingAll(Action read)
    {
        var queues = _entities.Count(e => e is { HoldsMessages: true, ReadCost: ReadCost.MarksRedelivered } && e.Active + e.DeadLetters > 0);
        if (queues == 0) read();
        else Question = new Question($"This reads the messages in {(queues == 1 ? "1 queue" : $"{queues:N0} queues")} and puts them back. Your apps then see them marked as redelivered.", "Search them", read);
    }

    private BusEntity Destination(BusEntity entity) => !entity.IsBinding ? entity
        : _entities.FirstOrDefault(e => e.Name == entity.ForwardsTo && e.Kind == (entity.ToExchange ? EntityKind.Topic : EntityKind.Queue)) ?? entity;

    [RelayCommand]
    private Task ShowActive() => SwitchShelf(Shelf.Active);

    [RelayCommand]
    private Task ShowDeadLetters() => SwitchShelf(Shelf.DeadLetters);

    [RelayCommand]
    private Task ShowNotDelivered() => SwitchShelf(Shelf.NotDelivered);

    private Task SwitchShelf(Shelf shelf) =>
        Messages.Entity is { } entity && Messages.Shelf != shelf ? Open(entity, shelf, MessageFilter.None) : Task.CompletedTask;

    private async Task<bool> Open(BusEntity entity, Shelf shelf, MessageFilter filter)
    {
        if (Plan is { IsRunning: true })
        {
            if (Messages.Entity is { } busy) Tree.Select(busy);
            return false;
        }
        _afterReading = null;
        Export.Dismiss();
        Plan = null;
        Compose = null;
        Everywhere?.Close();
        Ask = null;
        LeavePages();
        LeaveForm();
        _isOpeningByIntent = true;
        Tree.Select(entity);
        _isOpeningByIntent = false;
        var place = Destination(entity);
        var opened = entity.IsBinding ? BestShelf(place) : shelf;
        if (opened != Shelf.Active)
        {
            _watch.Seen(place.Key);
            Alert = _watch.Alert;
        }
        if (Details is { } details) _ = details.Follow(place);
        if (!await Messages.Open(place, opened, filter)) return false;
        if (!_isOpeningItself) _opening.Clear();
        return true;
    }

    [RelayCommand]
    public void PlanResend() => PlanResend(Plan is { IsReviewing: true, Plan.Action: PlanAction.Resend } open ? open.Plan.Target?.Key ?? "" : "");

    internal void PlanResend(string chosen)
    {
        if (Plan is null && Messages.Bulk is { HoldReason.Length: > 0 }) return;
        RememberTick();
        if (Messages is not { CanChange: true, Entity: { } entity } || Messages.Targets() is not { Count: > 0 } targets) return;
        var messages = Messages.Chosen();
        var shelf = Messages.Shelf;
        var others = shelf == Shelf.NotDelivered ? ActionPlan.Targets(_entities) : ActionPlan.OtherTargets(entity, _entities);
        var target = chosen.Length == 0 ? null : others.FirstOrDefault(t => t.Key == chosen);
        if (target is null && chosen.Length > 0)
        {
            Plan = null;
            return;
        }
        var plan = shelf == Shelf.NotDelivered ? ActionPlan.ResendUndelivered(entity, messages, target, _entities)
            : target is not null ? ActionPlan.ResendTo(entity, messages, target, _entities, shelf)
            : entity.IsRabbit ? ActionPlan.SendBack(entity, messages, _entities) : ActionPlan.Resend(entity, targets.Count, _entities, shelf);
        target = plan.Target;
        if (shelf == Shelf.Active) plan = plan.Including(ActionPlan.DeferredNote);
        IReadOnlyList<long> sent = target is not null ? [.. messages.Where(m => ActionPlan.MayArrive(m, target)).Select(m => m.Key)]
            : entity.IsRabbit ? ActionPlan.MayGoBack(messages, _entities) : targets;
        var edits = EditsFor(sent);
        if (Messages.Bulk is { } bulk) plan = plan.Editing(edits.Count, bulk.Detail);
        Review(plan.Including(NotLoaded()), sent, edits, others);
    }

    [RelayCommand]
    public void EditTogether()
    {
        if (Plan is { IsRunning: true } || !Messages.CanEditTogether) return;
        if (Plan is { Plan.Action: not PlanAction.Resend }) Plan = null;
        if (Messages.StartBulk() is not { } bulk) return;
        bulk.ReviewAsked += PlanResend;
        bulk.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(BulkEditViewModel.HoldReason) && Plan is { IsReviewing: true, Plan.Action: PlanAction.Resend } open) open.HoldReason = bulk.HoldReason;
        };
        if (Plan is { } review) review.HoldReason = bulk.HoldReason;
    }

    public void LeaveTogether()
    {
        if (Messages.Bulk is not { } bulk || Plan is { IsRunning: true }) return;
        if (!bulk.HasInput) bulk.DiscardCommand.Execute(null);
        else Question = new Question("You haven’t resent these messages with your edit yet. Discard it?", "Discard edit", () => bulk.DiscardCommand.Execute(null));
    }

    [RelayCommand]
    public void PlanDelete()
    {
        if (Messages.IsBulkEditing)
        {
            LeaveTogether();
            return;
        }
        RememberTick();
        if (Messages is { CanChange: true, Entity: { } entity } && Messages.Targets() is { Count: > 0 } targets)
            Review(ActionPlan.Delete(entity, targets.Count, Messages.Shelf).Including(Messages.IsActiveShelf ? ActionPlan.DeferredNote : "").Including(NotLoaded()), targets);
    }

    [RelayCommand]
    private void PlanPurge()
    {
        if (Messages is { CanPurge: true, Entity: { } entity })
            Review(ActionPlan.Purge(entity, Messages.Shelf).Including(Messages.HiddenCount > 0 ? $"This includes {ActionPlan.Messages(Messages.HiddenCount)} hidden by your filter." : "")
                .Including(Messages.DeferredCount is var deferred and > 0 ? $"{ActionPlan.Messages(deferred)} an app deferred {(deferred == 1 ? "stays" : "stay")}. Select {(deferred == 1 ? "it to delete it" : "them to delete them")}." : ""), []);
    }

    private void RememberTick()
    {
        if (Plan is null) _tickedByReview = !Messages.HasChecked;
    }

    partial void OnPlanChanged(PlanViewModel? value)
    {
        if (value is not null || !_tickedByReview) return;
        _tickedByReview = false;
        if (Messages.CheckedCount == 1) Messages.CheckAll(false);
    }

    private string NotLoaded() => Messages.NotLoaded(Messages.AllChecked) is { Length: > 0 } text ? Messages.HasMore ? text : $"{text} Repeat this for the rest." : "";

    private void FollowSelection()
    {
        if (Plan is not { IsReviewing: true, Plan.Action: PlanAction.Resend or PlanAction.Delete } open) return;
        if (!Messages.HasChecked)
        {
            Plan = null;
            return;
        }
        if (open.Plan.Action == PlanAction.Resend) PlanResend();
        else PlanDelete();
    }

    private IReadOnlyList<Edit> EditsFor(IReadOnlyList<long> targets)
    {
        var edits = Messages.Edits;
        if (edits.Count == 0) return [];
        var wanted = targets.ToHashSet();
        var edited = Messages.Rows.Where(r => wanted.Contains(r.Message.Key) && edits.ContainsKey(r.Message.Key)).ToList();
        return [.. edited.Select(r => new Edit(r.Message.Key, edits[r.Message.Key].Body is null || edited.Count > 1 && r.Bulk is { IsChange: true } ? "" : InspectorViewModel.Format(r.Message), edits[r.Message.Key].Body)
        {
            Properties = edits[r.Message.Key].Properties,
            PropertyLines = edited.Count > 1 ? [] : [.. Messages.PropertiesOf(r.Message).Where(p => p.IsEdited).SelectMany(p => new[] { new EditedLine($"{Plain.Show(p.Name)}: {Plain.Show(p.Before!)}", false), new EditedLine($"{Plain.Show(p.Name)}: {Plain.Show(p.Value)}", true) })],
        })];
    }

    private static ResendTarget Choice(BusEntity target) => new(target.Key, Plain.Show(target.Name), target.Kind == EntityKind.Queue ? "" : "topic", target.Kind == EntityKind.Queue ? "inbox" : "waypoints");

    public async Task Import(string path)
    {
        if (!CanImport || Messages.Entity is not { } entity) return;
        var bus = _bus;
        MessageFile file;
        try
        {
            file = await Task.Run(() => MessageFile.Open(path));
        }
        catch (UnreadableFileException failure)
        {
            Export.Refuse(failure.Message);
            return;
        }
        if (bus != _bus || !CanImport) return;
        Export.Dismiss();
        PlanImport(file, new BusEntity(entity.Kind == EntityKind.Subscription ? EntityKind.Topic : entity.Kind, entity.SendTarget).Key);
    }

    private void PlanImport(MessageFile file, string chosen)
    {
        var targets = ActionPlan.Targets(_entities).ToList();
        if (!targets.Any(t => t.Key == chosen) && _entities.FirstOrDefault(e => e.Kind != EntityKind.Subscription && e.Key == chosen) is { } own) targets.Add(own);
        if (targets.FirstOrDefault(t => t.Key == chosen) is not { } target) return;
        Review(ActionPlan.Import(file, target, _entities), [], others: [.. targets.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)], file: file);
    }

    private IReadOnlyList<ResendTarget> TargetsFor(ActionPlan plan, IReadOnlyList<BusEntity> others)
    {
        var entity = plan.Entity;
        if (plan.Shelf == Shelf.NotDelivered)
            return SameList([plan.Home is { } home ? Choice(home) with { Note = "where they were going" } : new("", "Choose a destination", "", "arrow-right"),
                .. others.Where(o => o.Key != plan.Home?.Key).OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase).Select(Choice)]);
        List<ResendTarget> targets =
        [
            entity.IsRabbit ? new("", "Where they came from", "", "arrow-right") : new("", Plain.Show(entity.SendTarget), "where they came from", entity.Kind == EntityKind.Queue ? "inbox" : "waypoints"),
            .. others.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase).Select(Choice),
        ];
        return SameList(targets);
    }

    private IReadOnlyList<ResendTarget> SameList(IReadOnlyList<ResendTarget> targets) => Plan is { } open && open.Targets.SequenceEqual(targets) ? open.Targets : targets;

    private string PlaceOf(Connection connection) =>
        Connections.Any(c => c.Id != connection.Id && c.Name == connection.Name && c.Host != connection.Host) ? $"{connection.Name} ({connection.Host})" : connection.Name;

    private void Review(ActionPlan plan, IReadOnlyList<long> targets, IReadOnlyList<Edit>? edits = null, IReadOnlyList<BusEntity>? others = null, KeptBatch? batch = null, MessageFile? file = null)
    {
        if (_bus is null || Connection is not { } connection || Plan is { IsRunning: true }) return;
        var review = new PlanViewModel(PlaceOf(connection), plan, targets, edits ?? [], _bus, _writeLock)
        {
            TakesFocus = Plan is null && !_isLateReview,
            KeepIds = Plan?.KeepIds ?? false,
            StartsWithFew = Plan is { IsReviewing: true, StartsWithFew: true },
            Arrival = plan.Arrival(_entities),
            IdOf = key => Messages.IdOf(key),
            PerSecond = Plan is { IsReviewing: true } last ? last.PerSecond : 0,
            IsProduction = IsProduction,
            KeepsCopy = Plan is { IsReviewing: true, KeepsCopy: true },
            Copies = _store.CopiesOf(connection),
            Batch = batch,
            File = file,
            Targets = others is null ? [] : file is not null ? SameList([.. others.Select(Choice)]) : TargetsFor(plan, others),
            HoldReason = plan.Action == PlanAction.Resend ? Messages.Bulk?.HoldReason ?? "" : "",
        };
        review.TargetChosen += key =>
        {
            if (file is null) PlanResend(key);
            else PlanImport(file, key);
        };
        review.RestAsked += rest => PlanImport(rest, plan.Entity.Key);
        review.SendAgainAsked += id => _ = SendAgain(connection, id);
        review.Unlocked += ShowLock;
        review.SettingsAsked += ShowSettings;
        review.Closed += changed =>
        {
            Plan = null;
            if (changed && plan.Action is not (PlanAction.SendAgain or PlanAction.Import)) Messages.CheckAll(false);
        };
        review.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(PlanViewModel.ResultTitle)) _ = RefreshAfterChange(review);
        };
        Plan = review;
    }

    private async Task FindEverywhere(string text)
    {
        if (_bus is not { } bus || Plan is { IsRunning: true }) return;
        if (Connection is not { IsRabbit: true })
        {
            await SearchAll(text, null);
            return;
        }
        await RefreshCounts();
        if (bus != _bus) return;
        var counted = _entities;
        BeforeReadingAll(() =>
        {
            if (bus == _bus) _ = SearchAll(text, counted);
        });
    }

    private async Task SearchAll(string text, IReadOnlyList<BusEntity>? counted)
    {
        if (_bus is null) return;
        Plan = null;
        LeaveForm();
        Compose = null;
        Ask = null;
        LeavePages();
        Everywhere?.Close();
        var search = new EverywhereViewModel(text, _bus,
            hit => _ = Open(hit.Entity, hit.Shelf, new MessageFilter("", text)), () => Everywhere = null);
        search.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(EverywhereViewModel.Selected) && search.Selected is { } hit) Inspector.Preview(hit.Row.Message, hit.Entity.Key);
        };
        Everywhere = search;
        if (counted is null) await RefreshCounts();
        await search.Search(counted ?? _entities);
    }

    [RelayCommand]
    public void NewMessage()
    {
        if (Messages.Entity is { MaySend: true } entity) Write(entity);
    }

    [RelayCommand]
    private void SendCopy()
    {
        if (Inspector.Message is not { IsEditable: true } message || (Everywhere?.Selected?.Entity ?? Messages.Entity) is not { } shown) return;
        var entity = shown.IsRabbit && message.Origin.Length > 0 && _entities.FirstOrDefault(e => e.Kind == EntityKind.Queue && e.Name == message.Origin) is { } origin ? origin : shown;
        var edited = Inspector.HasEdits ? Inspector.Document.Text : null;
        if (_drafts.TryGetValue(DraftKey(entity), out var draft) && draft.IsRunning) Write(entity);
        else if (draft is { IsDirty: true })
            Question = new Question($"You’re already writing a message to {entity.SendTarget}. Replace it with this copy?", "Replace it", () => Write(entity)?.Copy(message, edited));
        else Write(entity)?.Copy(message, edited);
    }

    private static string DraftKey(BusEntity entity) => entity.Kind == EntityKind.Subscription ? entity.SendTarget : entity.Key;

    private ComposeViewModel? Write(BusEntity entity)
    {
        if (_bus is not { } bus || _runs is not { } runs || Connection is not { } connection || Plan is { IsRunning: true }) return null;
        LeaveForm();
        Plan = null;
        Everywhere?.Close();
        LeavePages();
        Ask = null;
        if (!_drafts.TryGetValue(DraftKey(entity), out var draft))
        {
            var target = entity.Kind != EntityKind.Subscription ? entity
                : _entities.FirstOrDefault(e => e.Kind == EntityKind.Topic && e.Name == entity.SendTarget) ?? new BusEntity(EntityKind.Topic, entity.SendTarget);
            _drafts[DraftKey(entity)] = draft = new ComposeViewModel(connection.Name, target, bus, _writeLock, runs, _clock) { IsProduction = IsProduction };
            draft.Closed += () => Compose = null;
            draft.Unlocked += ShowLock;
            draft.SettingsAsked += ShowSettings;
            draft.Asked += question => Question = question;
            draft.Sent += () =>
            {
                if (bus == _bus) _ = Refresh();
            };
            draft.Show(_entities);
        }
        draft.Tick();
        draft.LockChanged();
        return Compose = draft;
    }

    [RelayCommand]
    private void ShowFlow()
    {
        if (_bus is not { } bus || Plan is { IsRunning: true }) return;
        LeaveForm();
        if (Flow is not null) return;
        LeavePages();
        Plan = null;
        Compose = null;
        Everywhere?.Close();
        Ask = null;
        var map = new FlowMapViewModel(bus, (entity, shelf, text) => _ = Open(entity, shelf, new MessageFilter("", text)), () => Flow = null, Connection is { IsRabbit: true } ? BeforeReadingAll : null);
        map.Show(_entities);
        Flow = map;
    }

    private void LeavePages()
    {
        Flow?.Close();
        Compare?.Close();
        Pair = null;
        if (Removed is null) return;
        if (Plan is { IsRunning: false }) Plan = null;
        Removed = null;
    }

    private void ClearPage()
    {
        LeaveForm();
        LeavePages();
        Plan = null;
        Compose = null;
        Everywhere?.Close();
        Ask = null;
    }

    [RelayCommand]
    public void ShowDetails()
    {
        if (_bus is not { } bus || Messages.Entity is not { } entity || Plan is { IsRunning: true }) return;
        if (IsShowingDetails)
        {
            Details!.Close();
            return;
        }
        Plan = null;
        Details ??= new EntitySettingsViewModel(bus, () => Details = null);
        _ = Details.Follow(entity);
    }

    [RelayCommand]
    public void ComparePair()
    {
        if (!Messages.CanCompareTwo || Plan is { IsRunning: true }) return;
        var two = Messages.Chosen().OrderBy(m => m.Sequence).ToList();
        ClearPage();
        if (!Messages.CanCompareTwo) return;
        Pair = new MessagePairViewModel(two[0], Messages.EditOf(two[0].Key), two[1], Messages.EditOf(two[1].Key), () => Pair = null, Messages.PropertiesOf);
    }

    [RelayCommand]
    private void ShowCompare()
    {
        if (_bus is not { } bus || Connection is not { } connection || !CanCompare || Plan is { IsRunning: true }) return;
        if (Compare is not null)
        {
            LeaveForm();
            return;
        }
        ClearPage();
        Compare = new CompareViewModel(connection, bus, [.. OtherConnections.Where(c => c.IsRabbit == connection.IsRabbit)], _store.Open, () => Compare = null);
    }

    [RelayCommand]
    private async Task ShowRemoved()
    {
        if (_bus is null || Connection is not { } connection || Plan is { IsRunning: true }) return;
        if (Removed is not null)
        {
            LeaveForm();
            return;
        }
        ClearPage();
        var page = Removed = new RemovedViewModel(_store.CopiesOf(connection), () => _entities, _clock, SendAgain, AskDelete, LeavePages);
        await page.Read();
    }

    private void SendAgain(RemovedBatch batch)
    {
        if (batch.Target is not { } target || !batch.MaySend) return;
        Review(ActionPlan.SendAgain(target, batch.Batch.Left, Math.Min(batch.Batch.Unsure, batch.Batch.Left), _entities), [], batch: batch.Batch);
    }

    private async Task SendAgain(Connection connection, string id)
    {
        var copies = _store.CopiesOf(connection);
        var batch = await Task.Run(() => copies.Find(id));
        if (batch is null || Connection?.Id != connection.Id) return;
        SendAgain(RemovedBatch.From(batch, _entities, _clock.GetUtcNow()));
    }

    private void AskDelete(RemovedBatch batch)
    {
        if (Connection is not { } connection || Plan is { IsRunning: true }) return;
        var what = batch.Batch.Header is null ? "this copy" : $"the copy of {batch.What} from {batch.Place}";
        Question = new Question($"Delete {what}? After that nobody can send {(batch.Batch.Saved == 1 ? "it" : "them")} again.", "Delete the copy", () => _ = DeleteCopy(connection, batch.Batch.Id));
    }

    private async Task DeleteCopy(Connection connection, string id)
    {
        try
        {
            if (Plan is { IsRunning: false } open && open.Batch?.Id == id) Plan = null;
            var copies = _store.CopiesOf(connection);
            await Task.Run(() => copies.Delete(id));
            if (Connection?.Id != connection.Id) return;
            HasRemoved = copies.Any;
            if (Removed is { } page) await page.Read();
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Problem = $"Peekbus couldn’t delete the copy. {failure.Message}";
        }
    }

    [RelayCommand]
    private Task ShowAsk() => AskAi("");

    private async Task AskAi(string question)
    {
        if (_bus is not { } bus || Connection is not { } connection) return;
        LeaveForm();
        Compose = null;
        Everywhere?.Close();
        LeavePages();
        _conversation ??= new AskViewModel(connection, bus, _entities, _aiModels, _aiSettings, _clock, () => Messages.Entity, name =>
        {
            if (_entities.FirstOrDefault(e => e.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } entity) _ = OpenEntity(entity);
        }, ShowAiApps, () => Ask = null);
        var asked = Ask = _conversation;
        if (question.Length > 0) await asked.AskNow(question);
        else await asked.Look();
    }

    private async Task Review(BusEntity entity, MessageFilter filter, Action review)
    {
        if (!await Open(entity, Shelf.DeadLetters, filter)) return;
        if (Messages.AsksFirst) _afterReading = review;
        else await SelectAll(review);
    }

    private async Task Run(Intent intent)
    {
        switch (intent)
        {
            case Intent.Open open:
                await Open(open.Entity, open.Shelf, MessageFilter.None);
                break;
            case Intent.Find find:
                await Open(find.Entity, find.Shelf, new MessageFilter("", find.Text));
                break;
            case Intent.Resend resend:
                await Review(resend.Entity, resend.Filter, PlanResend);
                break;
            case Intent.Delete delete:
                await Review(delete.Entity, delete.Filter, PlanDelete);
                break;
            case Intent.Purge purge:
                if (await Open(purge.Entity, purge.Shelf, MessageFilter.None)) PlanPurge();
                break;
            case Intent.FindEverywhere find:
                await FindEverywhere(find.Text);
                break;
            case Intent.Switch other:
                await Use(other.Connection);
                break;
            case Intent.Compose compose:
                Write(compose.Entity);
                break;
            case Intent.Unlock when !_writeLock.IsOpen:
            case Intent.MakeReadOnly when _writeLock.IsOpen:
                ToggleLock();
                break;
            case Intent.Export:
                ExportAsked?.Invoke();
                break;
            case Intent.Import:
                ImportAsked?.Invoke();
                break;
            case Intent.Refresh:
                await Refresh();
                break;
            case Intent.Connect:
                ShowConnect();
                break;
            case Intent.Ask ask:
                await AskAi(ask.Question);
                break;
            case Intent.FlowMap:
                ShowFlow();
                break;
            case Intent.CompareConnections:
                ShowCompare();
                break;
            case Intent.RemovedMessages:
                await ShowRemoved();
                break;
            case Intent.Settings:
                ShowSettings();
                break;
            case Intent.AiApps:
                ShowAiApps();
                break;
        }
    }
}

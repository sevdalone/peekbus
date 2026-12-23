using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Commands;
using Peekbus.Features.Connections;
using Peekbus.Features.Entities;
using Peekbus.Features.Messages;
using Peekbus.Features.Plans;

namespace Peekbus.Features.Shell;

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly ConnectionStore _store;
    private readonly WriteLock _writeLock;
    private IReadOnlyList<BusEntity> _entities = [];
    private IBus? _bus;
    private DateTimeOffset _countsRead;
    private bool _isOpeningByIntent;
    private readonly TimeProvider _clock;

    public ShellViewModel(ConnectionStore store, TimeProvider clock)
    {
        _store = store;
        _clock = clock;
        _writeLock = new WriteLock(clock);
        Messages = new MessagesViewModel();
        Inspector = new InspectorViewModel(Messages);
        Tree = new EntityTreeViewModel();
        Tree.Opened += entity =>
        {
            if (!_isOpeningByIntent && Messages.Entity?.Key != entity.Key)
                _ = Open(entity, entity.DeadLetters > 0 ? Shelf.DeadLetters : Shelf.Active, MessageFilter.None);
        };
        Commands = new CommandBarViewModel(() => new CommandContext(_entities, Messages.Entity?.Key ?? "", _writeLock.IsOpen), intent => _ = Run(intent));
    }

    public MessagesViewModel Messages { get; }
    public InspectorViewModel Inspector { get; }
    public EntityTreeViewModel Tree { get; }
    public CommandBarViewModel Commands { get; }

    [ObservableProperty]
    private IReadOnlyList<Connection> _connections = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ConnectionName), nameof(IsConnected), nameof(CanRemove))]
    private Connection? _connection;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWorking), nameof(IsConnecting))]
    private ConnectViewModel? _connect;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPlanning), nameof(IsInspecting))]
    private PlanViewModel? _plan;

    [ObservableProperty]
    private string _problem = "";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _isRefreshing;

    public string ConnectionName => Connection?.Name ?? "No namespace";
    public bool IsConnected => Connection is not null;
    public bool CanRemove => Connection is { Kind: not ConnectionKind.Sample };
    public bool IsConnecting => Connect is not null;
    public bool IsWorking => Connect is null;
    public bool IsPlanning => Plan is not null;
    public bool IsInspecting => Plan is null;
    public bool IsUnlocked => _writeLock.IsOpen;
    public bool IsReadOnly => !IsUnlocked;
    public string LockText => IsUnlocked ? $"Unlocked, {Math.Ceiling(_writeLock.Remaining.TotalMinutes):F0} min left" : "Read-only";
    public string LockHint => IsUnlocked ? "Make read-only now" : "Allow resend, delete and purge for 10 minutes";

    public async Task Start()
    {
        Connections = _store.Load();
        if (Connections.Count == 0) ShowConnect();
        else await Use(Connections[0]);
    }

    [RelayCommand]
    private void ShowConnect() => Connect = new ConnectViewModel(_store, connection =>
    {
        Connect = null;
        Connections = _store.Load();
        _ = Use(connection);
    }, () => Connect = null, IsConnected);

    [RelayCommand]
    private async Task Use(Connection connection)
    {
        if (_bus is { } previous) _ = previous.DisposeAsync().AsTask();
        _writeLock.Close();
        ShowLock();
        Plan = null;
        Problem = "";
        Messages.Attach(null);
        Tree.Clear();
        Connection = connection;
        ShowEntities(_store.CachedEntities(connection));
        try
        {
            _bus = new GuardedBus(await Task.Run(() => _store.Open(connection)), _writeLock);
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            _bus = null;
            Problem = Friendly.Explain(failure);
            return;
        }
        Messages.Attach(_bus);
        await RefreshCounts();
        if (Messages.Entity is null && _entities.Where(e => e.HoldsMessages).MaxBy(e => e.DeadLetters) is { DeadLetters: > 0 } worst)
            await Open(worst, Shelf.DeadLetters, MessageFilter.None);
    }

    [RelayCommand]
    private async Task RemoveConnection()
    {
        if (Connection is not { } connection) return;
        _store.Remove(connection);
        Connections = _store.Load();
        if (Connections.Count > 0)
        {
            await Use(Connections[0]);
            return;
        }
        Messages.Attach(null);
        Tree.Clear();
        ShowEntities([]);
        Connection = null;
        ShowConnect();
    }

    [RelayCommand]
    public async Task Refresh()
    {
        await RefreshCounts();
        await Messages.Reload();
    }

    private async Task RefreshAfterChange()
    {
        await RefreshCounts();
        await Messages.Reload(true);
    }

    public async Task RefreshCounts()
    {
        if (_bus is not { } bus || Connection is not { } connection || IsRefreshing) return;
        IsRefreshing = true;
        Status = _entities.Count == 0 ? "Reading entities" : "Updating counts";
        try
        {
            var entities = await bus.ListEntities(CancellationToken.None);
            if (bus != _bus) return;
            Problem = "";
            _countsRead = _clock.GetUtcNow();
            ShowEntities(entities);
            _store.Cache(connection, entities);
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            if (bus == _bus) Problem = Friendly.Explain(failure);
        }
        finally
        {
            IsRefreshing = false;
            Tick();
        }
        if (bus != _bus) await RefreshCounts();
    }

    private void ShowEntities(IReadOnlyList<BusEntity> entities)
    {
        _entities = entities;
        Tree.Show(entities);
        if (Messages.Entity is { } open && entities.FirstOrDefault(e => e.Key == open.Key && e.Kind == open.Kind) is { } updated) Messages.Entity = updated;
    }

    public void Tick()
    {
        ShowLock();
        if (IsRefreshing) return;
        Status = Problem.Length > 0 ? "Counts may be out of date"
            : _countsRead == default ? ""
            : (_clock.GetUtcNow() - _countsRead).TotalSeconds is var age and >= 5 ? $"Counts read {age:F0} s ago" : "Counts are current";
    }

    [RelayCommand]
    private void ToggleLock()
    {
        if (_writeLock.IsOpen) _writeLock.Close();
        else _writeLock.Open();
        ShowLock();
    }

    private void ShowLock()
    {
        OnPropertyChanged(nameof(IsUnlocked));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(LockText));
        OnPropertyChanged(nameof(LockHint));
    }

    [RelayCommand]
    private Task ShowActive() => SwitchShelf(Shelf.Active);

    [RelayCommand]
    private Task ShowDeadLetters() => SwitchShelf(Shelf.DeadLetters);

    private Task SwitchShelf(Shelf shelf) =>
        Messages.Entity is { } entity && Messages.Shelf != shelf ? Open(entity, shelf, MessageFilter.None) : Task.CompletedTask;

    private async Task Open(BusEntity entity, Shelf shelf, MessageFilter filter)
    {
        if (Plan is { IsRunning: true }) return;
        Plan = null;
        _isOpeningByIntent = true;
        Tree.Select(entity);
        _isOpeningByIntent = false;
        await Messages.Open(entity, shelf, filter);
    }

    [RelayCommand]
    public void PlanResend()
    {
        if (Messages is { CanChange: true, Entity: { } entity } && Messages.Targets() is { Count: > 0 } targets)
            Review(ActionPlan.Resend(entity, targets.Count, _entities), targets);
    }

    [RelayCommand]
    public void PlanDelete()
    {
        if (Messages is { CanChange: true, Entity: { } entity } && Messages.Targets() is { Count: > 0 } targets)
            Review(ActionPlan.Delete(entity, targets.Count), targets);
    }

    [RelayCommand]
    private void PlanPurge()
    {
        if (Messages.Entity is { HoldsMessages: true } entity && entity.Count(Messages.Shelf) > 0)
            Review(ActionPlan.Purge(entity, Messages.Shelf), []);
    }

    private void Review(ActionPlan plan, IReadOnlyList<long> targets)
    {
        if (_bus is null || Plan is { IsRunning: true }) return;
        var review = new PlanViewModel(plan, targets, new Dictionary<long, string>(Messages.Edits), _bus, _writeLock, ShowLock);
        review.Closed += changed =>
        {
            Plan = null;
            if (changed) Messages.CheckAll(false);
        };
        review.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(PlanViewModel.ResultTitle)) _ = RefreshAfterChange();
        };
        Plan = review;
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
                await Open(resend.Entity, Shelf.DeadLetters, resend.Filter);
                if (Messages.Rows.Count == 0) break;
                Messages.CheckAll(true);
                PlanResend();
                break;
            case Intent.Delete delete:
                await Open(delete.Entity, Shelf.DeadLetters, delete.Filter);
                if (Messages.Rows.Count == 0) break;
                Messages.CheckAll(true);
                PlanDelete();
                break;
            case Intent.Purge purge:
                await Open(purge.Entity, purge.Shelf, MessageFilter.None);
                PlanPurge();
                break;
            case Intent.Unlock when !_writeLock.IsOpen:
            case Intent.MakeReadOnly when _writeLock.IsOpen:
                ToggleLock();
                break;
            case Intent.Refresh:
                await Refresh();
                break;
            case Intent.Connect:
                ShowConnect();
                break;
        }
    }
}

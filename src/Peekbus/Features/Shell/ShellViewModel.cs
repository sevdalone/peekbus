using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Commands;
using Peekbus.Features.Connections;
using Peekbus.Features.Entities;
using Peekbus.Features.Messages;
using Peekbus.Features.Plans;

namespace Peekbus.Features.Shell;

public sealed record Question(string Text, string Yes, Action Accept)
{
    public bool CanAccept => Yes.Length > 0;
}

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly ConnectionStore _store;
    private readonly INamespaceFinder _finder;
    private readonly WriteLock _writeLock;
    private IReadOnlyList<BusEntity> _entities = [];
    private IBus? _bus;
    private DateTimeOffset _countsRead;
    private int _entries;
    private bool _tickedByReview;
    private bool _isOpeningByIntent;
    private readonly TimeProvider _clock;

    public ShellViewModel(ConnectionStore store, INamespaceFinder finder, TimeProvider clock)
    {
        _store = store;
        _finder = finder;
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
        Commands = new CommandBarViewModel(() => new CommandContext(_entities, Messages.Entity?.Key ?? "", _writeLock.IsOpen)
            { OtherConnections = [.. Connections.Where(c => c.Id != Connection?.Id)] }, intent => _ = Run(intent));
        Messages.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MessagesViewModel.CheckedCount)) FollowSelection();
            if (change.PropertyName == nameof(MessagesViewModel.CanChange)) OnPropertyChanged(nameof(CanFix));
        };
    }

    public MessagesViewModel Messages { get; }
    public InspectorViewModel Inspector { get; }
    public EntityTreeViewModel Tree { get; }
    public CommandBarViewModel Commands { get; }

    [ObservableProperty]
    private IReadOnlyList<Connection> _connections = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ConnectionName), nameof(IsConnected), nameof(CanRemove), nameof(IsSample))]
    private Connection? _connection;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWorking), nameof(IsConnecting), nameof(IsSample))]
    private ConnectViewModel? _connect;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPlanning), nameof(IsInspecting))]
    private PlanViewModel? _plan;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSearchingEverywhere), nameof(CanFix), nameof(IsReadingEntity))]
    private EverywhereViewModel? _everywhere;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAsking))]
    private Question? _question;

    [ObservableProperty]
    private string _problem = "";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _isRefreshing;

    public string ConnectionName => Connection?.Name ?? "No namespace";
    public bool IsConnected => Connection is not null;
    public bool CanRemove => Connection is { Kind: not ConnectionKind.Sample };
    public bool IsSample => Connection is { Kind: ConnectionKind.Sample } && IsWorking;
    public bool IsConnecting => Connect is not null;
    public bool IsWorking => Connect is null;
    public bool IsPlanning => Plan is not null;
    public bool IsInspecting => Plan is null;
    public bool IsSearchingEverywhere => Everywhere is not null;
    public bool IsReadingEntity => Everywhere is null;
    public bool CanFix => Messages.CanChange && Everywhere is null;
    public bool IsAsking => Question is not null;
    public bool IsUnlocked => _writeLock.IsOpen;
    public bool IsReadOnly => !IsUnlocked;
    public string LockText => IsUnlocked ? $"Unlocked, {Math.Ceiling(_writeLock.Remaining.TotalMinutes):F0} min left" : "Read-only";
    public string LockHint => IsUnlocked ? "Make read-only now" : "Allow resend, delete and purge for 10 minutes";

    partial void OnEverywhereChanged(EverywhereViewModel? value)
    {
        if (value is null) Inspector.EndPreview();
    }

    public async Task Start()
    {
        Connections = _store.Load();
        if (Connections.Count == 0) ShowConnect();
        else await Enter(Connections[0]);
    }

    [RelayCommand]
    private void ShowConnect() => Connect = new ConnectViewModel(_store, _finder, connection =>
    {
        Connect = null;
        Connections = _store.Load();
        _ = Use(connection);
    }, () => Connect = null, IsConnected);

    private void LeaveForm()
    {
        Connect?.Abandon();
        Connect = null;
    }

    [RelayCommand]
    private Task Use(Connection connection) =>
        MayLeave($"Switch to {connection.Name}", () => _ = Enter(connection)) ? Enter(connection) : Task.CompletedTask;

    public bool MayLeave(string yes, Action leave)
    {
        if (Plan is { IsRunning: true } running)
        {
            Question = new Question($"“{running.Plan.Title}” is still running. Stop it or wait for it to finish first.", "", () => { });
            return false;
        }
        if (Messages.EditCount == 0) return true;
        Question = new Question(
            Messages.EditCount == 1 ? "1 edited message hasn’t been resent. Leaving drops the edit." : $"{Messages.EditCount} edited messages haven’t been resent. Leaving drops the edits.",
            yes, leave);
        return false;
    }

    [RelayCommand]
    private void AcceptQuestion()
    {
        var accept = Question?.Accept;
        Question = null;
        accept?.Invoke();
    }

    [RelayCommand]
    private void DismissQuestion() => Question = null;

    private async Task Enter(Connection connection)
    {
        var entry = ++_entries;
        LeaveForm();
        Everywhere?.Close();
        Question = null;
        if (_bus is { } previous) _ = previous.DisposeAsync().AsTask();
        _bus = null;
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
        Messages.Attach(_bus);
        await RefreshCounts();
        if (entry == _entries && Messages.Entity is null && _entities.Where(e => e.HoldsMessages).MaxBy(e => e.DeadLetters) is { DeadLetters: > 0 } worst)
            await Open(worst, Shelf.DeadLetters, MessageFilter.None);
    }

    [RelayCommand]
    private void RemoveConnection()
    {
        if (Connection is not { } connection || Plan is { IsRunning: true }) return;
        Question = new Question($"Forget {connection.Name}? This deletes its saved connection from this computer. Nothing changes in Azure.", "Forget it", () => _ = Forget(connection));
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
        Messages.Attach(null);
        Tree.Clear();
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
        await RefreshCounts();
        await Messages.Reload();
    }

    private async Task RefreshAfterChange(PlanViewModel done)
    {
        if (done.IsClean)
        {
            Messages.ForgetEdits(done.Plan.Entity, done.Sequences);
            if (Messages.Entity?.Key == done.Plan.Entity.Key && Messages.Shelf == done.Plan.Shelf)
                Messages.RemoveRows(done.Plan.Action == PlanAction.Purge ? [.. Messages.Rows.Select(r => r.Message.Sequence)] : done.Sequences);
        }
        await RefreshCounts();
        if (Messages.Entity?.Key == done.Plan.Entity.Key && await Messages.Reload(true)) Messages.ForgetMissingEdits();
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
        Plan?.LockChanged();
    }

    [RelayCommand]
    private Task ShowActive() => SwitchShelf(Shelf.Active);

    [RelayCommand]
    private Task ShowDeadLetters() => SwitchShelf(Shelf.DeadLetters);

    private Task SwitchShelf(Shelf shelf) =>
        Messages.Entity is { } entity && Messages.Shelf != shelf ? Open(entity, shelf, MessageFilter.None) : Task.CompletedTask;

    private async Task<bool> Open(BusEntity entity, Shelf shelf, MessageFilter filter)
    {
        if (Plan is { IsRunning: true })
        {
            if (Messages.Entity is { } busy) Tree.Select(busy);
            return false;
        }
        Plan = null;
        Everywhere?.Close();
        LeaveForm();
        _isOpeningByIntent = true;
        Tree.Select(entity);
        _isOpeningByIntent = false;
        return await Messages.Open(entity, shelf, filter);
    }

    [RelayCommand]
    public void PlanResend()
    {
        RememberTick();
        if (Messages is { CanChange: true, Entity: { } entity } && Messages.Targets() is { Count: > 0 } targets)
            Review(ActionPlan.Resend(entity, targets.Count, _entities).Including(NotLoaded()), targets);
    }

    [RelayCommand]
    public void PlanDelete()
    {
        RememberTick();
        if (Messages is { CanChange: true, Entity: { } entity } && Messages.Targets() is { Count: > 0 } targets)
            Review(ActionPlan.Delete(entity, targets.Count).Including(NotLoaded()), targets);
    }

    [RelayCommand]
    private void PlanPurge()
    {
        if (Messages is { CanPurge: true, Entity: { } entity })
            Review(ActionPlan.Purge(entity, Messages.Shelf).Including(Messages.HiddenCount > 0 ? $"This includes {ActionPlan.Messages(Messages.HiddenCount)} hidden by your filter." : ""), []);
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

    private string NotLoaded() => Messages is { HasMore: true, AllChecked: true }
        ? $"Only the {Messages.Rows.Count:N0} messages loaded so far are included. Use Load more at the bottom to add the rest." : "";

    private void FollowSelection()
    {
        if (Plan is not { IsReviewing: true, Plan.Action: not PlanAction.Purge } open) return;
        if (!Messages.HasChecked)
        {
            Plan = null;
            return;
        }
        if (open.Plan.Action == PlanAction.Resend) PlanResend();
        else PlanDelete();
    }

    private IReadOnlyList<Edit> EditsFor(ActionPlan plan, IReadOnlyList<long> targets)
    {
        if (plan.Action != PlanAction.Resend) return [];
        var edits = Messages.Edits;
        return [.. Messages.Rows.Where(r => r.IsChecked && edits.ContainsKey(r.Message.Sequence))
            .Select(r => new Edit(r.Message.Sequence, InspectorViewModel.Format(r.Message), edits[r.Message.Sequence]))];
    }

    private void Review(ActionPlan plan, IReadOnlyList<long> targets)
    {
        if (_bus is null || Plan is { IsRunning: true }) return;
        var review = new PlanViewModel(ConnectionName, plan, targets, EditsFor(plan, targets), _bus, _writeLock)
        {
            TakesFocus = Plan is null,
            KeepIds = Plan?.KeepIds ?? false,
        };
        review.Unlocked += ShowLock;
        review.Closed += changed =>
        {
            Plan = null;
            if (changed) Messages.CheckAll(false);
        };
        review.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(PlanViewModel.ResultTitle)) _ = RefreshAfterChange(review);
        };
        Plan = review;
    }

    private async Task FindEverywhere(string text)
    {
        if (_bus is null || Plan is { IsRunning: true }) return;
        Plan = null;
        LeaveForm();
        Everywhere?.Close();
        var search = new EverywhereViewModel(text, _bus,
            hit => _ = Open(hit.Entity, hit.Shelf, new MessageFilter("", text)), () => Everywhere = null);
        search.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(EverywhereViewModel.Selected) && search.Selected is { } hit) Inspector.Preview(hit.Row.Message, hit.Entity.Key);
        };
        Everywhere = search;
        await RefreshCounts();
        await search.Search(_entities);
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
                if (!await Open(resend.Entity, Shelf.DeadLetters, resend.Filter) || Messages.Rows.Count == 0) break;
                Messages.CheckAll(true);
                PlanResend();
                break;
            case Intent.Delete delete:
                if (!await Open(delete.Entity, Shelf.DeadLetters, delete.Filter) || Messages.Rows.Count == 0) break;
                Messages.CheckAll(true);
                PlanDelete();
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

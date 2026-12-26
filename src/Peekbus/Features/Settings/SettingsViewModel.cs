using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Ai;
using Peekbus.Features.Connections;

namespace Peekbus.Features.Settings;

public sealed partial class LookChoice(Look look, string name, bool isChosen, Action<Look> choose) : ObservableObject
{
    [ObservableProperty]
    private bool _isChosen = isChosen;

    public string Name => name;

    partial void OnIsChosenChanged(bool value)
    {
        if (value) choose(look);
    }
}

public sealed record UnlockTime(int Minutes)
{
    public string Name => $"{Minutes} minutes";
}

public sealed record AlertLevel(int Least)
{
    public string Name => Least switch { 0 => "Never", 1 => "From the first one", _ => $"From {Least} new ones" };
}

public sealed partial class Permission(string label, bool isAllowed, Action<bool> allow) : ObservableObject
{
    [ObservableProperty]
    private bool _isAllowed = isAllowed;

    public string Label => label;

    partial void OnIsAllowedChanged(bool value) => allow(value);
}

public sealed record ConnectionRules(string Name, string Place, Permission Production, Permission Changes, IReadOnlyList<Permission> Cloud, Permission AiApps, Permission? WebPort);

public sealed partial class SettingsViewModel : ObservableObject
{
    private const double Width = 720;
    private const double NameWidth = 240;
    private const double ColumnWidth = 80;
    private const int FixedColumns = 4;
    private const string MayBreak = "\u200B";

    private readonly PreferenceStore _preferences;
    private readonly ConnectionStore _store;
    private readonly AiSettings _ai;
    private readonly IAiModels _models;
    private readonly Action<Preferences> _preferred;
    private readonly Action<string> _ruled;
    private readonly Action _showAiApps;
    private readonly Action _close;
    private Task? _looking;

    public SettingsViewModel(PreferenceStore preferences, ConnectionStore store, AiSettings ai, IAiModels models,
        Action<Preferences> preferred, Action<string> ruled, Action showAiApps, Action close)
    {
        (_preferences, _store, _ai, _models, _preferred, _ruled, _showAiApps, _close) = (preferences, store, ai, models, preferred, ruled, showAiApps, close);
        var now = preferences.Read();
        _unlockTime = new UnlockTime(now.UnlockMinutes);
        _alertLevel = new AlertLevel(now.AlertLeast);
        _tellsAboutVersions = now.TellsAboutVersions;
        Looks = [new(Look.System, "Same as the system", now.Look == Look.System, Choose), new(Look.Light, "Light", now.Look == Look.Light, Choose), new(Look.Dark, "Dark", now.Look == Look.Dark, Choose)];
        Cloud = new CloudSetupViewModel(models, ai.Model is { IsLocal: false } last ? last.Provider : null, ServicesChanged);
        ShowRules();
    }

    public IReadOnlyList<LookChoice> Looks { get; }
    public IReadOnlyList<UnlockTime> UnlockTimes { get; } = [.. Preferences.UnlockChoices.Select(m => new UnlockTime(m))];
    public IReadOnlyList<AlertLevel> AlertLevels { get; } = [.. Preferences.AlertChoices.Select(n => new AlertLevel(n))];
    public CloudSetupViewModel Cloud { get; }
    public bool HasNewModels { get; private set; }

    [ObservableProperty]
    private UnlockTime _unlockTime;

    [ObservableProperty]
    private AlertLevel _alertLevel;

    [ObservableProperty]
    private bool _tellsAboutVersions;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasConnections), nameof(HasNoConnections), nameof(HasPorts))]
    private IReadOnlyList<ConnectionRules> _connections = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PageWidth), nameof(CloudColumns))]
    private IReadOnlyList<string> _recipients = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasModels), nameof(HasNoModels), nameof(Chosen))]
    private IReadOnlyList<AiModel> _found = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Chosen), nameof(ModelNote))]
    private AiModel? _model;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNoModels))]
    private bool _isLooking = true;

    [ObservableProperty]
    private string _problem = "";

    public IReadOnlyList<string> CloudColumns => [.. Recipients.Select(r => $"Ask AI with {r.Replace(".", $".{MayBreak}")}")];
    public bool HasConnections => Connections.Count > 0;
    public bool HasPorts => Connections.Any(c => c.WebPort is not null);
    public bool HasNoConnections => !HasConnections;
    public double PageWidth => Math.Max(Width, NameWidth + ColumnWidth * (Recipients.Count + FixedColumns));
    public bool HasModels => Found.Count > 0;
    public bool HasNoModels => !HasModels && !IsLooking;
    public string ModelNote => Model is null ? "" : Model.IsLocal ? "Runs on this computer. Nothing you ask or it reads leaves it." : $"Sends to {Model.SendsTo}, only for the connections you ticked above.";

    public AiModel? Chosen
    {
        get => Model;
        set
        {
            if (value is null || value == Model) return;
            if (!Keep(() => _ai.Model = value)) return;
            Model = value;
            HasNewModels = true;
            Cloud.Show(value.Provider);
        }
    }

    partial void OnUnlockTimeChanged(UnlockTime value) => Prefer(p => p with { UnlockMinutes = value.Minutes });

    partial void OnAlertLevelChanged(AlertLevel value) => Prefer(p => p with { AlertAt = value.Least });

    partial void OnTellsAboutVersionsChanged(bool value) => Prefer(p => p with { TellsAboutVersions = value });

    private void Choose(Look look) => Prefer(p => p with { Look = look });

    private void Prefer(Func<Preferences, Preferences> change)
    {
        var chosen = change(_preferences.Read());
        if (Keep(() => _preferences.Save(chosen))) _preferred(chosen);
    }

    private bool Keep(Action save)
    {
        try
        {
            save();
            Problem = "";
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Problem = $"Peekbus couldn’t save this, so it isn’t in effect. {failure.Message}";
            return false;
        }
    }

    public void ShowRules()
    {
        var connections = _store.Load();
        Recipients = [.. CloudService.All.Select(s => _models.Saved(s.Provider)).OfType<AiService>().Select(s => s.SendsTo)
            .Concat(Found.Where(m => !m.IsLocal).Select(m => m.SendsTo)).Concat(_ai.Recipients([.. connections.Select(c => c.Id)])).Distinct()];
        Connections = [.. connections.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(c => Describe(c, connections))];
    }

    private ConnectionRules Describe(Connection connection, List<Connection> all)
    {
        var place = !connection.IsRabbit ? connection.Host : $"RabbitMQ, {new Uri(connection.Host).Authority}{(connection.VirtualHost is "" or "/" ? "" : $", {connection.VirtualHost}")}";
        var isDouble = !connection.IsRabbit && all.Count(c => !c.IsRabbit && c.Host.Equals(connection.Host, StringComparison.OrdinalIgnoreCase)) > 1;
        return new ConnectionRules(connection.Name, isDouble ? $"{place}, {(connection.Kind == ConnectionKind.MicrosoftSignIn ? "Microsoft account" : "connection string")}" : place,
            new Permission($"Mark {connection.Name} as production", connection.IsProduction, isMarked => Rule(connection.Id, () => _store.Change(connection.Id, c => c with { IsProduction = isMarked }))),
            new Permission($"Allow changes in {connection.Name}", !connection.IsKeptReadOnly, isAllowed => Rule(connection.Id, () => _store.Change(connection.Id, c => c with { IsKeptReadOnly = !isAllowed }))),
            [.. Recipients.Select(r => new Permission($"Let Ask AI send what it reads in {connection.Name} to {r}", _ai.MaySend(connection.Id, r), isAllowed => Rule(connection.Id, () => _ai.LetSend(connection.Id, r, isAllowed))))],
            new Permission($"Let AI apps read {connection.Name}", connection.AiMayRead, isAllowed => Rule(connection.Id, () => _store.Change(connection.Id, c => c with { AiMayRead = isAllowed }))),
            !connection.MayUseWebSockets ? null : new Permission($"Connect to {connection.Name} over port 443", connection.UsesWebSockets, isOn => Rule(connection.Id, () => _store.Change(connection.Id, c => c with { UsesWebSockets = isOn }))));
    }

    private void Rule(string id, Action save)
    {
        if (Keep(save)) _ruled(id);
        else ShowRules();
    }

    public Task FindModels() => _looking is { IsCompleted: false } running ? running : _looking = LookForModels();

    private async Task LookForModels()
    {
        IsLooking = true;
        var found = await Task.Run(() => _models.Find(CancellationToken.None));
        if (!found.SequenceEqual(Found)) Found = found;
        Model = found.FirstOrDefault(m => m == (_ai.Model ?? Model)) ?? found.FirstOrDefault(m => m.IsLocal) ?? found.FirstOrDefault();
        IsLooking = false;
        var known = Recipients;
        if (found.Any(m => !m.IsLocal && !known.Contains(m.SendsTo))) ShowRules();
    }

    [RelayCommand]
    private Task LookAgain() => FindModels();

    private async Task ServicesChanged(AiProvider provider, bool isSaved)
    {
        HasNewModels = true;
        ShowRules();
        if (_looking is { IsCompleted: false } running) await running;
        await FindModels();
    }

    [RelayCommand]
    private void ShowAiApps() => _showAiApps();

    [RelayCommand]
    public void Close() => _close();
}

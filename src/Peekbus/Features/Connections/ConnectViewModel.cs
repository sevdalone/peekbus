using Azure;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Docker;
using Peekbus.Features.Projects;
using Peekbus.Features.Rabbit;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Connections;

public sealed record SignedIn(AzureAccount Account)
{
    public string Text => Account.UsesBrowser ? Account.User : $"{Account.User}, through Azure CLI";
    public bool MaySignOut => Account.UsesBrowser;
    public string SignOutName => $"Sign out {Account.User}";
}

public sealed partial class ConnectViewModel(ConnectionStore store, INamespaceFinder finder, IAzureAccounts accounts, IContainers containers, Action<Connection> connected, Action cancelled, bool canCancel) : ObservableObject
{
    private const string EverySubscription = "All subscriptions";
    private IReadOnlyList<FoundNamespace> _all = [];
    private IReadOnlyList<AzureAccount> _commandLine = [];
    private bool _usesCommandLine;
    private bool _isPrepared;
    private bool _signsIn;
    private bool _cameFromRabbit;
    private CancellationTokenSource _checking = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSignIn), nameof(IsWelcoming), nameof(InvitesSignIn), nameof(IsChoosing), nameof(IsNaming), nameof(ConnectLabel), nameof(ShowsPeople), nameof(ShowsMissing), nameof(HasNews), nameof(OffersCommandLine), nameof(IsEmpty), nameof(IsListing), nameof(MayConnect))]
    private bool _usesConnectionString = true;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWelcoming), nameof(InvitesSignIn), nameof(IsChoosing), nameof(IsNaming), nameof(ConnectLabel), nameof(ShowsPeople), nameof(ShowsMissing), nameof(HasNews), nameof(OffersCommandLine), nameof(IsEmpty), nameof(IsListing), nameof(MayConnect))]
    private bool _typesName;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWelcoming), nameof(InvitesSignIn), nameof(IsChoosing), nameof(ConnectLabel), nameof(ShowsPeople), nameof(ShowsMissing), nameof(HasNews), nameof(OffersCommandLine), nameof(IsEmpty), nameof(IsListing), nameof(MayConnect))]
    private bool _hasList;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSignIn), nameof(IsWelcoming), nameof(InvitesSignIn), nameof(IsChoosing), nameof(IsNaming), nameof(ConnectLabel), nameof(ShowsPeople), nameof(ShowsMissing), nameof(HasNews), nameof(OffersCommandLine), nameof(IsEmpty), nameof(IsListing), nameof(MayConnect), nameof(UsesServiceBus))]
    private bool _usesRabbit;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSignIn), nameof(IsWelcoming), nameof(InvitesSignIn), nameof(IsChoosing), nameof(IsNaming), nameof(ConnectLabel), nameof(ShowsPeople), nameof(ShowsMissing), nameof(HasNews), nameof(OffersCommandLine), nameof(IsEmpty), nameof(IsListing), nameof(MayConnect), nameof(UsesServiceBus), nameof(HasFindings))]
    private bool _usesProject;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasFindings), nameof(MayConnect))]
    private IReadOnlyList<Finding> _findings = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ConnectLabel))]
    private Finding? _picked;

    [ObservableProperty]
    private string _scanText = "";

    [ObservableProperty]
    private string _scanNote = "";

    [ObservableProperty]
    private string _filled = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SendsPasswordInClear))]
    private string _rabbitAddress = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SendsPasswordInClear))]
    private string _messagesAddress = "";

    [ObservableProperty]
    private string _rabbitUser = "";

    [ObservableProperty]
    private string _rabbitPassword = "";

    [ObservableProperty]
    private string _virtualHost = Rabbit.RabbitAddress.DefaultHost;

    [ObservableProperty]
    private string _connectionString = "";

    [ObservableProperty]
    private string _host = "";

    [ObservableProperty]
    private string _filter = "";

    [ObservableProperty]
    private IReadOnlyList<FoundNamespace> _namespaces = [];

    [ObservableProperty]
    private FoundNamespace? _chosen;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSubscriptions))]
    private IReadOnlyList<string> _subscriptions = [];

    [ObservableProperty]
    private string? _subscription = EverySubscription;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsPeople))]
    private IReadOnlyList<SignedIn> _people = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(OffersCommandLine))]
    private string _commandLineText = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsMissing), nameof(HasNews))]
    private string _missingText = "";

    [ObservableProperty]
    private string _renewLabel = "";

    private Unread? _missing;

    [ObservableProperty]
    private bool _foundNothing;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNews))]
    private string _problem = "";

    [ObservableProperty]
    private string _activity = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(UseCommandLineCommand), nameof(AddAccountCommand), nameof(RenewCommand), nameof(SignOutCommand), nameof(ScanCommand), nameof(LookInDockerCommand)), NotifyPropertyChangedFor(nameof(ConnectLabel), nameof(MayCancel), nameof(InvitesSignIn), nameof(HasNews))]
    private bool _isChecking;

    public bool MayCancel => canCancel && !IsChecking;
    public bool UsesServiceBus => !UsesRabbit && !UsesProject;
    public bool SendsPasswordInClear => Rabbit.RabbitAddress.SendsPasswordInClear(RabbitAddress, MessagesAddress);
    public bool IsSignIn => !UsesConnectionString && !UsesRabbit && !UsesProject;
    public bool IsNaming => IsSignIn && TypesName;
    public bool IsChoosing => IsSignIn && !TypesName && HasList;
    public bool IsWelcoming => IsSignIn && !TypesName && !HasList;
    public bool InvitesSignIn => IsWelcoming && !IsChecking;
    public bool HasNews => ShowsMissing || IsChecking || Problem.Length > 0;
    public bool HasNamespaces => _all.Count > 0;
    public bool IsListing => IsChoosing && HasNamespaces;
    public bool IsEmpty => IsChoosing && !HasNamespaces;
    public bool MayConnect => UsesProject ? HasFindings : !IsEmpty;
    public bool HasFindings => UsesProject && Findings.Count > 0;
    public bool HasSubscriptions => Subscriptions.Count > 2;
    public bool ShowsPeople => IsSignIn && !IsWelcoming && People.Count > 0;
    public bool ShowsMissing => IsChoosing && MissingText.Length > 0;
    public bool OffersCommandLine => IsWelcoming && CommandLineText.Length > 0;
    public string CountText => Namespaces.Count < _all.Count ? $"{Namespaces.Count:N0} of {_all.Count:N0} namespaces" : _all.Count == 1 ? "1 namespace" : $"{_all.Count:N0} namespaces";
    public string ConnectLabel => IsChecking ? IsWelcoming ? "Signing in" : "Connecting"
        : UsesProject && Picked is { IsReady: false } ? "Continue"
        : IsWelcoming ? "Sign in with your browser"
        : IsNaming ? "Sign in and connect"
        : "Connect";

    partial void OnConnectionStringChanged(string value) => Problem = "";
    partial void OnRabbitAddressChanged(string value) => Problem = "";
    partial void OnMessagesAddressChanged(string value) => Problem = "";
    partial void OnRabbitUserChanged(string value) => Problem = "";
    partial void OnRabbitPasswordChanged(string value) => Problem = "";
    partial void OnVirtualHostChanged(string value) => Problem = "";
    partial void OnHostChanged(string value) => Problem = "";
    partial void OnPickedChanged(Finding? value) => Problem = "";
    partial void OnChosenChanged(FoundNamespace? value) => Problem = "";
    partial void OnFilterChanged(string value) => ShowMatches();
    partial void OnSubscriptionChanged(string? value) => ShowMatches();

    private bool CanConnect => !IsChecking;

    [RelayCommand]
    private void UseConnectionString() => Turn(() => (_signsIn, UsesRabbit, UsesProject, UsesConnectionString) = (false, false, false, true));

    [RelayCommand]
    private void UseRabbit() => Turn(() => (UsesConnectionString, UsesProject, UsesRabbit) = (false, false, true));

    [RelayCommand]
    private void UseServiceBus()
    {
        if (UsesServiceBus) return;
        if (_signsIn) UseSignIn();
        else UseConnectionString();
    }

    [RelayCommand]
    private void LeaveProject()
    {
        if (_cameFromRabbit) UseRabbit();
        else UseServiceBus();
    }

    public void LookIn(string folder)
    {
        if (!UsesProject) UseProject();
        ScanCommand.Execute(folder);
    }

    [RelayCommand]
    private void UseProject() => Turn(() => (_cameFromRabbit, UsesConnectionString, UsesRabbit, UsesProject) = (UsesRabbit, false, false, true));

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task Scan(string folder) => Attempt(async cancel =>
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        Activity = $"Reading the settings files in {name}";
        (Findings, Picked, ScanText, ScanNote) = ([], null, "", "");
        var result = await Task.Run(() => ProjectScan.Read(folder, cancel), cancel);
        cancel.ThrowIfCancellationRequested();
        var saved = store.Load();
        Findings = [.. result.Findings.Select(f => f with { IsSaved = saved.Exists(c => IsSame(c, f)) })];
        Picked = Findings.FirstOrDefault(f => !f.IsSaved) ?? Findings.FirstOrDefault();
        var files = result.Files == 1 ? "1 settings file" : $"{result.Files:N0} settings files";
        ScanText = Findings.Count == 0 ? result.Files == 0 ? $"{name} has no settings files that Peekbus can read." : $"No Service Bus or RabbitMQ address in the {files} of {name}." : $"Found in {files} of {name}";
        ScanNote = result.IsPartial ? "This folder is very large, so Peekbus stopped early. Choose a folder deeper inside it to see the rest." : "";
    });

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task LookInDocker()
    {
        if (!UsesProject) UseProject();
        return Attempt(async cancel =>
        {
            Activity = "Looking in Docker";
            (Findings, Picked, ScanText, ScanNote) = ([], null, "", "");
            var (state, found, note) = await Task.Run(() => containers.Find(cancel), cancel);
            cancel.ThrowIfCancellationRequested();
            var saved = store.Load();
            Findings = [.. found.Select(f => f with { IsSaved = saved.Exists(c => IsSame(c, f)) })];
            Picked = Findings.FirstOrDefault(f => !f.IsSaved) ?? Findings.FirstOrDefault();
            ScanText = state switch
            {
                DockerState.Missing => "Peekbus can’t find Docker on this computer.",
                DockerState.Stopped => "Docker isn’t running. Start it, then look again.",
                _ when Findings.Count == 0 => "No RabbitMQ or Service Bus emulator that Peekbus can open is running in Docker.",
                _ => "Running in Docker on this computer",
            };
            ScanNote = note;
        });
    }

    private static bool IsSame(Connection saved, Finding found) => found.Address.Length > 0
        ? saved.IsRabbit && saved.VirtualHost == found.VirtualHost && new Uri(saved.Host) == new Uri(found.Address)
        : found.Kind != FindingKind.Rabbit
        ? !saved.IsRabbit && saved.Host.Equals(found.Host, StringComparison.OrdinalIgnoreCase)
        : saved.IsRabbit && saved.VirtualHost == found.VirtualHost && new Uri(saved.Host).Host.Trim('[', ']').Equals(found.Host, StringComparison.OrdinalIgnoreCase);

    private Task FillIn(Finding found)
    {
        if (found.Kind == FindingKind.ServiceBusName)
        {
            TypesName = true;
            UseSignIn();
            Host = found.Host;
            Filled = $"From {found.Place}.";
            return Task.CompletedTask;
        }
        UseRabbit();
        if (found.IsContainer)
        {
            (RabbitAddress, RabbitUser, RabbitPassword, VirtualHost, MessagesAddress) = (found.Address, found.User, "", found.VirtualHost, found.Messages);
            Filled = $"Filled in from the container {found.Label}. Type its password to connect.";
            return Task.CompletedTask;
        }
        var place = new AmqpPlace(found.Host, found.Port, found.IsEncrypted);
        var host = found.Host.Contains(':') ? $"[{found.Host}]" : found.Host;
        RabbitAddress = found.IsEncrypted ? $"https://{host}:15671" : $"http://{host}:15672";
        (RabbitUser, RabbitPassword, VirtualHost) = (found.User, found.Secret, found.VirtualHost);
        MessagesAddress = found.Port is AmqpPlace.UsualPort or AmqpPlace.EncryptedPort ? "" : place.ToString();
        Filled = $"Filled in from {found.Place}. That file has the address for messages, so check the management address: Peekbus used the usual port.";
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void UseSignIn()
    {
        if (IsSignIn) return;
        Turn(() => (_signsIn, UsesConnectionString, UsesRabbit, UsesProject) = (true, false, false, false));
        _ = Prepare();
    }

    private async Task Prepare()
    {
        if (_isPrepared) return;
        _isPrepared = true;
        var inCommandLine = Quietly(accounts.InCommandLine);
        People = [.. (await Quietly(accounts.InBrowser)).Select(a => new SignedIn(a))];
        var reading = People.Count > 0 && IsWelcoming && !IsChecking ? Attempt(Discover) : Task.CompletedTask;
        _commandLine = await inCommandLine;
        var users = _commandLine.Select(a => a.User).Distinct().ToList();
        CommandLineText = users.Count switch
        {
            0 => "",
            1 => $"Azure CLI is signed in as {users[0]}.",
            _ => $"Azure CLI is signed in with {users.Count} accounts.",
        };
        await reading;
    }

    private static async Task<IReadOnlyList<AzureAccount>> Quietly(Func<CancellationToken, Task<IReadOnlyList<AzureAccount>>> list)
    {
        try
        {
            return await list(CancellationToken.None);
        }
        catch (Exception unavailable) when (Friendly.Expected(unavailable))
        {
            return [];
        }
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task UseCommandLine()
    {
        _usesCommandLine = true;
        return Attempt(Discover);
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task AddAccount() => Attempt(cancel => SignIn(null, cancel));

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task Renew() => _missing is { NeedsSignIn: true, Account: { UsesBrowser: true } account } ? Attempt(cancel => SignIn(account, cancel)) : Attempt(Discover);

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task SignOut(SignedIn person) => Attempt(async cancel =>
    {
        Activity = $"Signing out {person.Account.User}";
        await accounts.SignOut(person.Account);
        People = [.. People.Where(p => p != person)];
        if (_missing?.Account.Home == person.Account.Home) ShowMissing([]);
        Show([.. _all.Where(n => n.Account.Home != person.Account.Home)]);
        if (People.Count == 0) (HasList, TypesName) = (false, false);
    });

    private async Task SignIn(AzureAccount? again, CancellationToken cancel)
    {
        Activity = "Finish signing in in your browser";
        var account = await accounts.SignIn(again, cancel);
        cancel.ThrowIfCancellationRequested();
        if (People.All(p => p.Account.Home != account.Home)) People = [.. People, new SignedIn(account)];
        await Discover(cancel);
    }

    [RelayCommand]
    private void TypeName() => Turn(() => TypesName = true);

    [RelayCommand]
    private void ShowList() => Turn(() => TypesName = false);

    private void Turn(Action change)
    {
        Stop();
        Problem = "";
        Filled = "";
        change();
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task Connect() => IsWelcoming ? Attempt(cancel => SignIn(null, cancel)) : Missing() is { Length: > 0 } missing ? Refuse(missing) : UsesProject && Picked is { IsReady: false } found ? FillIn(found) : Attempt(Check);

    private string Missing() =>
        UsesConnectionString ? ConnectionString.Trim().Length == 0 ? "Paste a connection string first." : ""
        : UsesRabbit ? RabbitAddress.Trim().Length == 0 ? "Type the server’s address first." : RabbitUser.Trim().Length == 0 ? "Type the user name first." : ""
        : UsesProject ? Picked is null ? "Choose a connection first." : ""
        : IsNaming ? Host.Trim().Length == 0 ? "Type the namespace name first." : ""
        : Chosen is null ? "Choose a namespace first." : "";

    private Task Refuse(string problem)
    {
        Problem = problem;
        return Task.CompletedTask;
    }

    private async Task Attempt(Func<CancellationToken, Task> step)
    {
        var attempt = _checking = new CancellationTokenSource();
        Problem = "";
        IsChecking = true;
        try
        {
            await step(attempt.Token);
        }
        catch (Exception) when (attempt.IsCancellationRequested)
        {
        }
        catch (Exception invalid) when (UsesConnectionString && invalid is FormatException or ArgumentException)
        {
            Problem = "This isn’t a Service Bus connection string. It starts with Endpoint=sb:// and is under Shared access policies in the Azure portal.";
        }
        catch (Exception failure) when (Friendly.Expected(failure) || failure is HttpRequestException or OperationCanceledException)
        {
            Problem = failure is HttpRequestException or OperationCanceledException ? "Can’t reach Azure. Check your network and VPN." : Friendly.Explain(failure);
        }
        finally
        {
            if (attempt == _checking) IsChecking = false;
        }
    }

    private async Task Discover(CancellationToken cancel)
    {
        Activity = "Reading your namespaces";
        IReadOnlyList<SignedIn> people = [.. People.Where(p => p.Account.UsesBrowser), .. _usesCommandLine ? _commandLine.DistinctBy(a => a.User).Select(a => new SignedIn(a)) : []];
        IReadOnlyList<AzureAccount> all = [.. people.Select(p => p.Account).Where(a => a.UsesBrowser), .. _usesCommandLine ? _commandLine : []];
        Discovery discovery;
        try
        {
            discovery = await Task.Run(() => finder.Find(all, cancel), cancel);
        }
        catch (RequestFailedException refused) when (refused.Status is 401 or 403)
        {
            People = people;
            AskForName("Azure doesn’t let this account list namespaces. If you know the name, type it here.");
            return;
        }
        cancel.ThrowIfCancellationRequested();
        People = people;
        ShowMissing(discovery.Unread);
        if (discovery.Namespaces.Count == 0 && discovery.Unread.Count == 0)
        {
            AskForName("Azure shows this account no Service Bus namespaces. If you know the name, type it here.");
            return;
        }
        Show(discovery.Namespaces);
        (HasList, TypesName) = (true, false);
    }

    private void Show(IReadOnlyList<FoundNamespace> found)
    {
        _all = found;
        OnPropertyChanged(nameof(HasNamespaces));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsListing));
        OnPropertyChanged(nameof(MayConnect));
        var kept = Subscription;
        Subscriptions = [EverySubscription, .. found.Select(n => n.Subscription).Where(n => n.Length > 0).Distinct().Order(StringComparer.CurrentCultureIgnoreCase)];
        Subscription = null;
        Subscription = kept is not null && Subscriptions.Contains(kept) ? kept : EverySubscription;
        ShowMatches();
    }

    private void ShowMissing(IReadOnlyList<Unread> unread)
    {
        _missing = unread.FirstOrDefault();
        if (_missing is null)
        {
            MissingText = "";
            return;
        }
        var (account, needsSignIn, status) = _missing;
        var name = account.TenantName.Length > 0 ? account.TenantName : account.User;
        var whose = unread.Count == 1 ? "its namespaces are missing" : "their namespaces are missing";
        var who = unread.Count == 1 ? name : $"{name} and {unread.Count - 1} more";
        MissingText = !needsSignIn ? $"Azure {(status > 0 ? $"answered with error {status}" : "didn’t answer")} for {who}, so {whose}."
            : $"{who} {(unread.Count == 1 ? "needs" : "need")} a new sign-in, so {whose}.{(account.UsesBrowser ? "" : $" Run az login --tenant {account.Tenant}, then read the list again.")}";
        RenewLabel = !needsSignIn || !account.UsesBrowser ? "Read again" : account.TenantName.Length > 0 ? $"Sign in to {name}" : "Sign in again";
    }

    private void AskForName(string why)
    {
        TypesName = true;
        Problem = why;
    }

    private void ShowMatches()
    {
        var text = Filter.Trim();
        var chosen = Chosen;
        var isEvery = Subscription is null or EverySubscription;
        Namespaces = text.Length == 0 && isEvery ? _all : [.. _all.Where(n => isEvery || n.Subscription == Subscription).Where(n =>
            n.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || n.Subscription.Contains(text, StringComparison.OrdinalIgnoreCase))];
        Chosen = chosen is not null && Namespaces.Contains(chosen) ? chosen : Namespaces.FirstOrDefault();
        FoundNothing = Namespaces.Count == 0;
        OnPropertyChanged(nameof(CountText));
    }

    public void Move(int step)
    {
        if (Namespaces.Count == 0) return;
        var at = Chosen is null ? -1 : Namespaces.ToList().IndexOf(Chosen);
        Chosen = Namespaces[Math.Clamp(at + step, 0, Namespaces.Count - 1)];
    }

    private Candidate FromFinding(Finding found)
    {
        var candidate = found.Address.Length > 0 ? store.FromRabbit(found.Address, found.User, found.Secret, found.VirtualHost, found.Messages) : store.FromConnectionString(found.Secret);
        return found.IsContainer ? candidate with { Connection = candidate.Connection with { Name = found.Label } } : candidate;
    }

    private async Task Check(CancellationToken cancel)
    {
        var candidate = UsesConnectionString ? store.FromConnectionString(ConnectionString.Trim())
            : UsesProject ? FromFinding(Picked!)
            : UsesRabbit ? store.FromRabbit(RabbitAddress, RabbitUser, RabbitPassword, VirtualHost, MessagesAddress)
            : IsNaming ? store.FromMicrosoftSignIn(Host.Trim(), People.FirstOrDefault()?.Account) : store.FromMicrosoftSignIn(Chosen!.Host, Chosen.Account);
        Activity = $"Connecting to {candidate.Connection.Host}";
        var isReached = true;
        await using (var bus = store.Open(candidate))
            isReached = await Task.Run(async () =>
            {
                await bus.Check(cancel);
                return await bus.ReachesMessages(cancel);
            }, cancel);
        cancel.ThrowIfCancellationRequested();
        if (!isReached) candidate = candidate with { Connection = candidate.Connection with { UsesWebSockets = true } };
        store.Keep(candidate);
        ConnectionString = "";
        RabbitPassword = "";
        Findings = [];
        connected(store.Load().Find(c => c.Id == candidate.Connection.Id) ?? candidate.Connection);
    }

    [RelayCommand]
    private void OpenSample()
    {
        Abandon();
        connected(Connection.Sample);
    }

    [RelayCommand]
    private void Cancel()
    {
        Abandon();
        cancelled();
    }

    [RelayCommand]
    private void Stop()
    {
        Abandon();
        IsChecking = false;
    }

    public void Abandon() => _checking.Cancel();
}

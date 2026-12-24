using Azure;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Rabbit;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Connections;

public sealed record SignedIn(AzureAccount Account)
{
    public string Text => Account.UsesBrowser ? Account.User : $"{Account.User}, through Azure CLI";
    public bool MaySignOut => Account.UsesBrowser;
    public string SignOutName => $"Sign out {Account.User}";
}

public sealed partial class ConnectViewModel(ConnectionStore store, INamespaceFinder finder, IAzureAccounts accounts, Action<Connection> connected, Action cancelled, bool canCancel) : ObservableObject
{
    private const string EverySubscription = "All subscriptions";
    private IReadOnlyList<FoundNamespace> _all = [];
    private IReadOnlyList<AzureAccount> _commandLine = [];
    private bool _usesCommandLine;
    private bool _isPrepared;
    private CancellationTokenSource _checking = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSignIn), nameof(IsWelcoming), nameof(IsChoosing), nameof(IsNaming), nameof(ConnectLabel), nameof(ShowsPeople), nameof(ShowsMissing), nameof(OffersCommandLine), nameof(IsEmpty), nameof(IsListing), nameof(MayConnect))]
    private bool _usesConnectionString = true;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWelcoming), nameof(IsChoosing), nameof(IsNaming), nameof(ConnectLabel), nameof(ShowsPeople), nameof(ShowsMissing), nameof(OffersCommandLine), nameof(IsEmpty), nameof(IsListing), nameof(MayConnect))]
    private bool _typesName;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWelcoming), nameof(IsChoosing), nameof(ConnectLabel), nameof(ShowsPeople), nameof(ShowsMissing), nameof(OffersCommandLine), nameof(IsEmpty), nameof(IsListing), nameof(MayConnect))]
    private bool _hasList;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSignIn), nameof(IsWelcoming), nameof(IsChoosing), nameof(IsNaming), nameof(ConnectLabel), nameof(ShowsPeople), nameof(ShowsMissing), nameof(OffersCommandLine), nameof(IsEmpty), nameof(IsListing), nameof(MayConnect), nameof(Title), nameof(Promise))]
    private bool _usesRabbit;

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

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsMissing))]
    private string _missingText = "";

    [ObservableProperty]
    private string _renewLabel = "";

    private Unread? _missing;

    [ObservableProperty]
    private bool _foundNothing;

    [ObservableProperty]
    private string _problem = "";

    [ObservableProperty]
    private string _activity = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(UseCommandLineCommand), nameof(AddAccountCommand), nameof(RenewCommand), nameof(SignOutCommand)), NotifyPropertyChangedFor(nameof(ConnectLabel), nameof(MayCancel))]
    private bool _isChecking;

    public bool MayCancel => canCancel && !IsChecking;
    public string Title => UsesRabbit ? "Connect to RabbitMQ" : "Connect to a namespace";
    public string Promise => UsesRabbit ? "Peekbus opens it read-only, and asks before it reads messages, because RabbitMQ marks them as redelivered." : "Peekbus opens it read-only. Nothing changes until you unlock it.";
    public bool SendsPasswordInClear => Rabbit.RabbitAddress.SendsPasswordInClear(RabbitAddress, MessagesAddress);
    public bool IsSignIn => !UsesConnectionString && !UsesRabbit;
    public bool IsNaming => IsSignIn && TypesName;
    public bool IsChoosing => IsSignIn && !TypesName && HasList;
    public bool IsWelcoming => IsSignIn && !TypesName && !HasList;
    public bool HasNamespaces => _all.Count > 0;
    public bool IsListing => IsChoosing && HasNamespaces;
    public bool IsEmpty => IsChoosing && !HasNamespaces;
    public bool MayConnect => !IsEmpty;
    public bool HasSubscriptions => Subscriptions.Count > 2;
    public bool ShowsPeople => IsSignIn && !IsWelcoming && People.Count > 0;
    public bool ShowsMissing => IsChoosing && MissingText.Length > 0;
    public bool OffersCommandLine => IsWelcoming && CommandLineText.Length > 0;
    public string CountText => Namespaces.Count < _all.Count ? $"{Namespaces.Count:N0} of {_all.Count:N0} namespaces" : _all.Count == 1 ? "1 namespace" : $"{_all.Count:N0} namespaces";
    public string ConnectLabel => IsChecking ? IsWelcoming ? "Signing in" : "Connecting"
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
    partial void OnChosenChanged(FoundNamespace? value) => Problem = "";
    partial void OnFilterChanged(string value) => ShowMatches();
    partial void OnSubscriptionChanged(string? value) => ShowMatches();

    private bool CanConnect => !IsChecking;

    [RelayCommand]
    private void UseConnectionString() => Turn(() => (UsesRabbit, UsesConnectionString) = (false, true));

    [RelayCommand]
    private void UseRabbit() => Turn(() => (UsesConnectionString, UsesRabbit) = (false, true));

    [RelayCommand]
    private void UseSignIn()
    {
        if (IsSignIn) return;
        Turn(() => (UsesConnectionString, UsesRabbit) = (false, false));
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
        change();
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task Connect() => IsWelcoming ? Attempt(cancel => SignIn(null, cancel)) : Missing() is { Length: > 0 } missing ? Refuse(missing) : Attempt(Check);

    private string Missing() =>
        UsesConnectionString ? ConnectionString.Trim().Length == 0 ? "Paste a connection string first." : ""
        : UsesRabbit ? RabbitAddress.Trim().Length == 0 ? "Type the server’s address first." : RabbitUser.Trim().Length == 0 ? "Type the user name first." : ""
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

    private async Task Check(CancellationToken cancel)
    {
        var candidate = UsesConnectionString ? store.FromConnectionString(ConnectionString.Trim())
            : UsesRabbit ? store.FromRabbit(RabbitAddress, RabbitUser, RabbitPassword, VirtualHost, MessagesAddress)
            : IsNaming ? store.FromMicrosoftSignIn(Host.Trim(), People.FirstOrDefault()?.Account) : store.FromMicrosoftSignIn(Chosen!.Host, Chosen.Account);
        Activity = $"Connecting to {candidate.Connection.Host}";
        await using (var bus = store.Open(candidate)) await Task.Run(() => bus.Check(cancel), cancel);
        cancel.ThrowIfCancellationRequested();
        store.Keep(candidate);
        ConnectionString = "";
        RabbitPassword = "";
        connected(candidate.Connection);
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

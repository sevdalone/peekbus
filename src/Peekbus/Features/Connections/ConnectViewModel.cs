using Azure;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Connections;

public sealed partial class ConnectViewModel(ConnectionStore store, INamespaceFinder finder, Action<Connection> connected, Action cancelled, bool canCancel) : ObservableObject
{
    private IReadOnlyList<FoundNamespace> _all = [];
    private CancellationTokenSource _checking = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSignIn), nameof(IsWelcoming), nameof(IsChoosing), nameof(IsNaming), nameof(ConnectLabel))]
    private bool _usesConnectionString = true;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWelcoming), nameof(IsChoosing), nameof(IsNaming), nameof(ConnectLabel))]
    private bool _typesName;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWelcoming), nameof(IsChoosing), nameof(ConnectLabel))]
    private bool _hasList;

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

    [ObservableProperty]
    private bool _foundNothing;

    [ObservableProperty]
    private string _problem = "";

    [ObservableProperty]
    private string _activity = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand)), NotifyPropertyChangedFor(nameof(ConnectLabel), nameof(MayCancel))]
    private bool _isChecking;

    public bool MayCancel => canCancel && !IsChecking;
    public bool IsSignIn => !UsesConnectionString;
    public bool IsNaming => IsSignIn && TypesName;
    public bool IsChoosing => IsSignIn && !TypesName && HasList;
    public bool IsWelcoming => IsSignIn && !TypesName && !HasList;
    public string CountText => _all.Count == 1 ? "1 namespace" : $"{_all.Count:N0} namespaces";
    public string ConnectLabel => IsChecking ? IsWelcoming ? "Signing in" : "Connecting"
        : IsWelcoming ? "Sign in"
        : IsNaming ? "Sign in and connect"
        : "Connect";

    partial void OnConnectionStringChanged(string value) => Problem = "";
    partial void OnHostChanged(string value) => Problem = "";
    partial void OnChosenChanged(FoundNamespace? value) => Problem = "";
    partial void OnFilterChanged(string value) => ShowMatches();

    private bool CanConnect => !IsChecking;

    [RelayCommand]
    private void UseConnectionString() => Turn(() => UsesConnectionString = true);

    [RelayCommand]
    private void UseSignIn() => Turn(() => (HasList, UsesConnectionString) = (HasList && UsesConnectionString, false));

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
    private Task Connect() => IsWelcoming ? Attempt(Discover) : Missing() is { Length: > 0 } missing ? Refuse(missing) : Attempt(Check);

    private string Missing() =>
        UsesConnectionString ? ConnectionString.Trim().Length == 0 ? "Paste a connection string first." : ""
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
        Activity = "Waiting for Azure CLI or your browser, then reading your namespaces";
        Discovery discovery;
        try
        {
            discovery = await Task.Run(() => finder.Find(cancel), cancel);
        }
        catch (RequestFailedException refused) when (refused.Status is 401 or 403)
        {
            AskForName("Azure doesn’t let this account list namespaces. If you know the name, type it here.");
            return;
        }
        cancel.ThrowIfCancellationRequested();
        var found = discovery.Namespaces;
        var expired = discovery.Unread is [var first, ..] ? $"Azure needs a new sign-in for {first.User}, so its namespaces are missing. Run az login --tenant {first.Tenant}, then choose Microsoft sign-in above again." : "";
        if (found.Count == 0)
        {
            AskForName(expired.Length > 0 ? expired : "Azure shows this account no Service Bus namespaces. If you know the name, type it here.");
            return;
        }
        _all = found;
        OnPropertyChanged(nameof(CountText));
        ShowMatches();
        HasList = true;
        Problem = expired;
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
        Namespaces = text.Length == 0 ? _all : [.. _all.Where(n =>
            n.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || n.Subscription.Contains(text, StringComparison.OrdinalIgnoreCase))];
        Chosen = chosen is not null && Namespaces.Contains(chosen) ? chosen : Namespaces.FirstOrDefault();
        FoundNothing = Namespaces.Count == 0;
    }

    public void Move(int step)
    {
        if (Namespaces.Count == 0) return;
        var at = Chosen is null ? -1 : Namespaces.ToList().IndexOf(Chosen);
        Chosen = Namespaces[Math.Clamp(at + step, 0, Namespaces.Count - 1)];
    }

    private async Task Check(CancellationToken cancel)
    {
        var candidate = UsesConnectionString ? store.FromConnectionString(ConnectionString.Trim()) : IsNaming ? store.FromMicrosoftSignIn(Host.Trim()) : store.FromMicrosoftSignIn(Chosen!.Host, Chosen.Account);
        Activity = $"Connecting to {candidate.Connection.Host}";
        await using (var bus = store.Open(candidate)) await Task.Run(() => bus.Check(cancel), cancel);
        cancel.ThrowIfCancellationRequested();
        store.Keep(candidate);
        ConnectionString = "";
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

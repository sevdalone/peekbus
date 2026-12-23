using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Connections;

public sealed partial class ConnectViewModel(ConnectionStore store, Action<Connection> connected, Action cancelled, bool canCancel) : ObservableObject
{
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand)), NotifyPropertyChangedFor(nameof(IsSignIn), nameof(ConnectLabel))]
    private bool _usesConnectionString = true;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private string _connectionString = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private string _host = "";

    private readonly CancellationTokenSource _checking = new();

    [ObservableProperty]
    private string _problem = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand)), NotifyPropertyChangedFor(nameof(ConnectLabel))]
    private bool _isChecking;

    public bool CanCancel => canCancel;
    public bool IsSignIn => !UsesConnectionString;
    public string ConnectLabel => IsChecking ? "Checking the connection" : UsesConnectionString ? "Connect" : "Sign in and connect";

    partial void OnConnectionStringChanged(string value) => Problem = "";
    partial void OnHostChanged(string value) => Problem = "";

    private bool CanConnect => !IsChecking && (UsesConnectionString ? ConnectionString : Host).Trim().Length > 0;

    [RelayCommand]
    private void UseConnectionString() => UsesConnectionString = true;

    [RelayCommand]
    private void UseSignIn() => UsesConnectionString = false;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task Connect()
    {
        Problem = "";
        IsChecking = true;
        try
        {
            var candidate = UsesConnectionString ? store.FromConnectionString(ConnectionString.Trim()) : store.FromMicrosoftSignIn(Host.Trim());
            IReadOnlyList<BusEntity> entities;
            await using (var bus = store.Open(candidate)) entities = await Task.Run(() => bus.ListEntities(_checking.Token), _checking.Token);
            store.Keep(candidate);
            store.Cache(candidate.Connection, entities);
            ConnectionString = "";
            connected(candidate.Connection);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception invalid) when (invalid is FormatException or ArgumentException)
        {
            Problem = "This isn’t a Service Bus connection string. It starts with Endpoint=sb:// and is under Shared access policies in the Azure portal.";
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            Problem = Friendly.Explain(failure);
        }
        finally
        {
            IsChecking = false;
        }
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

    public void Abandon() => _checking.Cancel();
}

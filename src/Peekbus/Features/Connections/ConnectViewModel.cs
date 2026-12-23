using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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

    [ObservableProperty]
    private string _problem = "";

    public bool CanCancel => canCancel;
    public bool IsSignIn => !UsesConnectionString;
    public string ConnectLabel => UsesConnectionString ? "Connect" : "Sign in and connect";

    partial void OnConnectionStringChanged(string value) => Problem = "";
    partial void OnHostChanged(string value) => Problem = "";

    private bool CanConnect => (UsesConnectionString ? ConnectionString : Host).Trim().Length > 0;

    [RelayCommand]
    private void UseConnectionString() => UsesConnectionString = true;

    [RelayCommand]
    private void UseSignIn() => UsesConnectionString = false;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private void Connect()
    {
        try
        {
            connected(UsesConnectionString ? store.AddConnectionString(ConnectionString.Trim()) : store.AddMicrosoftSignIn(Host.Trim()));
        }
        catch (Exception invalid) when (invalid is FormatException or ArgumentException)
        {
            Problem = "This isn’t a Service Bus connection string. It starts with Endpoint=sb:// and is under Shared access policies in the Azure portal.";
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            Problem = Friendly.Explain(failure);
        }
    }

    [RelayCommand]
    private void OpenSample() => connected(Connection.Sample);

    [RelayCommand]
    private void Cancel() => cancelled();
}

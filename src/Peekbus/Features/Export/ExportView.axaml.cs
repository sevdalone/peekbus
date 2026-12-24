using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Peekbus.Features.Export;

public sealed partial class ExportView : UserControl
{
    public ExportView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => JsonButton.Focus(NavigationMethod.Directional), DispatcherPriority.Loaded);
    }

    public event Action<ExportFormat>? Chosen;

    private void OnJson(object? sender, RoutedEventArgs click) => Chosen?.Invoke(ExportFormat.Json);

    private void OnCsv(object? sender, RoutedEventArgs click) => Chosen?.Invoke(ExportFormat.Csv);
}

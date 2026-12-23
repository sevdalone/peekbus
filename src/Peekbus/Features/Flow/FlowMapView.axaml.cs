using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Threading;

namespace Peekbus.Features.Flow;

public sealed partial class FlowMapView : UserControl
{
    public static readonly IValueConverter HalfWidth = new FuncValueConverter<double, double>(width => Math.Max(160, width * 0.45));

    public FlowMapView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => Map.Focus(), DispatcherPriority.Loaded);
        Map.OpenAsked += () => (DataContext as FlowMapViewModel)?.OpenSelected();
        TraceBox.KeyDown += (_, key) =>
        {
            if (key.Key != Key.Enter || DataContext is not FlowMapViewModel map) return;
            map.TraceCommand.Execute(null);
            Map.Focus();
            key.Handled = true;
        };
    }
}

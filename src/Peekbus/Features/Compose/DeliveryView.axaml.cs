using Avalonia.Controls;
using Avalonia.Threading;

namespace Peekbus.Features.Compose;

public sealed partial class DeliveryView : UserControl
{
    public DeliveryView()
    {
        InitializeComponent();
        LaterChoice.IsCheckedChanged += (_, _) =>
        {
            if (LaterChoice.IsKeyboardFocusWithin && LaterChoice.IsChecked == true) Dispatcher.UIThread.Post(() => WhenBox.Focus(), DispatcherPriority.Loaded);
        };
    }
}

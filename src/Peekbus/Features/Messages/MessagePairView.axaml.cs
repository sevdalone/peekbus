using Avalonia.Controls;
using Avalonia.Threading;

namespace Peekbus.Features.Messages;

public sealed partial class MessagePairView : UserControl
{
    public MessagePairView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => ShowAll.Focus(), DispatcherPriority.Loaded);
    }
}

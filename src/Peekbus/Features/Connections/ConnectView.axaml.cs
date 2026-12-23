using Avalonia.Controls;

namespace Peekbus.Features.Connections;

public sealed partial class ConnectView : UserControl
{
    public ConnectView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => ConnectionBox.Focus();
    }
}

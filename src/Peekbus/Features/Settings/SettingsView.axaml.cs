using Avalonia.Controls;

namespace Peekbus.Features.Settings;

public sealed partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => DoneButton.Focus();
    }
}

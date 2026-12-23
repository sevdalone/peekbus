using Avalonia;
using Avalonia.Input;

namespace Peekbus.Features.Shell;

internal static class Shortcuts
{
    public static KeyModifiers Command => Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
}

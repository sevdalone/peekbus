using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Peekbus.Features.About;

public sealed partial class AboutView : UserControl
{
    private const string Repository = "https://github.com/sevdalone/peekbus/";

    public AboutView()
    {
        InitializeComponent();
        VersionText.Text = $"Version {typeof(AboutView).Assembly.GetName().Version?.ToString(3)}";
    }

    public event Action? SettingsAsked;

    private void OnSettings(object? sender, RoutedEventArgs click) => SettingsAsked?.Invoke();

    private void OnLink(object? sender, RoutedEventArgs click)
    {
        if (sender is Button { Tag: string page } && TopLevel.GetTopLevel(this) is { } top) _ = top.Launcher.LaunchUriAsync(new Uri(Repository + page));
    }
}

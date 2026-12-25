using Avalonia.Controls;
using Avalonia.Interactivity;
using Peekbus.Features.Updates;

namespace Peekbus.Features.About;

public sealed partial class AboutView : UserControl
{
    private const string Repository = "https://github.com/sevdalone/peekbus/";

    private const string SponsorPage = "https://github.com/sponsors/sevdalone";

    public AboutView()
    {
        InitializeComponent();
        VersionText.Text = $"Version {typeof(AboutView).Assembly.GetName().Version?.ToString(3)}";
        ShowSponsor(SponsorPage);
    }

    public event Action? SettingsAsked;

    internal void ShowSponsor(string page)
    {
        SponsorButton.Tag = page;
        SponsorButton.IsVisible = page.Length > 0;
    }

    private void OnSponsor(object? sender, RoutedEventArgs click)
    {
        if (SponsorButton.Tag is string { Length: > 0 } page && TopLevel.GetTopLevel(this) is { } top) _ = top.Launcher.LaunchUriAsync(new Uri(page));
    }

    private void OnVersion(object? sender, RoutedEventArgs click)
    {
        if (DataContext is not UpdatesViewModel updates) return;
        if (updates.Page is { } page && TopLevel.GetTopLevel(this) is { } top) _ = top.Launcher.LaunchUriAsync(page);
        else updates.CheckCommand.Execute(null);
    }

    private void OnSettings(object? sender, RoutedEventArgs click) => SettingsAsked?.Invoke();

    private void OnLink(object? sender, RoutedEventArgs click)
    {
        if (sender is Button { Tag: string page } && TopLevel.GetTopLevel(this) is { } top) _ = top.Launcher.LaunchUriAsync(new Uri(Repository + page));
    }
}

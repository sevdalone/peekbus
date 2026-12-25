using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.About;
using Peekbus.Features.Settings;

namespace Peekbus.UiTests;

public sealed class UpdateScreenTests
{
    [AvaloniaTheory, InlineData("Light", 1440), InlineData("Dark", 980)]
    public async Task Ticking_the_setting_shows_a_new_version(string theme, int width)
    {
        using var stage = await Stage.Sample(theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light, width);
        stage.Releases.Out = new Version(0, 9, 0);
        Assert.Equal(0, stage.Releases.Asked);
        stage.Shell.ShowSettings();
        await stage.Settle();
        await stage.Click(stage.Window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "TellsAboutVersions"));
        await stage.Until(() => stage.Shell.Updates.ShowsNews);
        stage.Shoot($"update-settings-{theme}");
        stage.Shell.Settings!.Close();
        await stage.Settle();
        stage.Shoot($"update-note-{theme}");
        await stage.Click(stage.Find<Button>("DismissVersion"));
        Assert.False(stage.Find<Border>("VersionNote").IsVisible);
    }

    [AvaloniaFact]
    public async Task The_about_box_checks_once_when_asked()
    {
        using var stage = await Stage.Sample();
        stage.Window.ShowAbout();
        await stage.Settle();
        stage.Shoot("update-about-0");
        var about = stage.Find<AboutView>("About");
        var check = about.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "VersionCheck");
        Assert.Equal("Check for a new version", check.Content);
        await stage.Click(check);
        await stage.Until(() => stage.Shell.Updates.Answer.Length > 0);
        Assert.StartsWith("GitHub didn’t answer", stage.Shell.Updates.Answer);
        stage.Releases.Out = new Version(0, 9, 0);
        await stage.Click(check);
        await stage.Until(() => stage.Shell.Updates.HasNewer);
        Assert.Equal("Get Peekbus 0.9.0", check.Content);
        Assert.False(stage.Shell.Updates.ShowsNews);
        stage.Shoot("update-about-1");
    }
}

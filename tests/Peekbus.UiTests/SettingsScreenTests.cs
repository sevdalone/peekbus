using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.Ai;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Settings;

namespace Peekbus.UiTests;

public sealed class SettingsScreenTests
{
    private static async Task<Stage> Shop(ThemeVariant? theme = null, int width = 1440, int height = 900)
    {
        var stage = await Stage.Welcome(theme, width, height);
        stage.Secrets.Remembers = true;
        var store = stage.Store;
        store.Keep(store.FromMicrosoftSignIn("shop-prod"));
        store.Keep(store.FromMicrosoftSignIn("shop-dev"));
        store.Keep(store.FromRabbit("https://rabbit.shop.example", "guest", "pass", "/"));
        await stage.Shell.Start();
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        return stage;
    }

    private static CheckBox Box(Stage stage, string label) =>
        stage.Window.GetVisualDescendants().OfType<CheckBox>().Single(c => Avalonia.Automation.AutomationProperties.GetName(c) == label);

    [AvaloniaTheory, InlineData("light", 1440, 900), InlineData("dark", 1440, 900), InlineData("narrow", 980, 560)]
    public async Task Draws(string name, int width, int height)
    {
        using var stage = await Shop(name == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, width, height);
        stage.Ai.Models.Add(FakeAi.Local);
        stage.Ai.Services[AiProvider.Claude] = new AiService(AiProvider.Claude, "", []);
        await stage.Press(Key.OemComma, Stage.Command);
        await stage.Until(() => stage.Shell.Settings is { HasModels: true });
        await stage.Click(Box(stage, "Let AI apps read shop-dev"));
        await stage.Click(Box(stage, "Allow changes in shop-prod"));
        stage.Shoot($"settings-{name}");
        stage.Window.GetVisualDescendants().OfType<SettingsView>().Single().GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
        await stage.Settle();
        stage.Shoot($"settings-{name}-end");
    }

    [AvaloniaFact]
    public async Task ManyServicesStillFitTheSmallestWindow()
    {
        using var stage = await Shop(null, 980, 560);
        foreach (var provider in new[] { AiProvider.Claude, AiProvider.OpenAi, AiProvider.Gemini }) stage.Ai.Services[provider] = new AiService(provider, "", []);
        stage.Ai.Services[AiProvider.AzureOpenAi] = new AiService(AiProvider.AzureOpenAi, "https://shop-models.openai.azure.com/openai/v1/", ["gpt"]);
        stage.Ai.Services[AiProvider.Other] = new AiService(AiProvider.Other, "https://openrouter.ai/api/v1/", ["m"]);
        stage.Shell.ShowSettings();
        await stage.Settle();
        Assert.Equal(5, stage.Shell.Settings!.Recipients.Count);
        stage.Shoot("settings-many");
        var last = Box(stage, "Let AI apps read shop-prod");
        Assert.InRange(last.TranslatePoint(new(last.Bounds.Width, 0), stage.Window)!.Value.X, 0, 980);
    }

    [AvaloniaFact]
    public async Task SettingsOpenBeforeAnythingIsConnected()
    {
        using var stage = await Stage.Welcome();
        await stage.Press(Key.OemComma, Stage.Command);
        Assert.True(stage.Shell.IsChoosingSettings);
        Assert.False(stage.Shell.IsConnecting);
        stage.Shoot("settings-empty");
        stage.Shell.Settings!.ShowAiAppsCommand.Execute(null);
        await stage.Settle();
        Assert.False(stage.Shell.IsChoosingSettings);
        await stage.Press(Key.Escape);
        Assert.True(stage.Shell.IsChoosingSettings);
        await stage.Press(Key.Escape);
        Assert.True(stage.Shell.IsConnecting);
    }

    [AvaloniaFact]
    public async Task TurningChangesOffLocksAtOnceAndStaysOff()
    {
        using var stage = await Shop();
        var name = stage.Shell.ConnectionName;
        await stage.Click(stage.Find<Button>("LockButton"));
        Assert.True(stage.Shell.IsUnlocked);
        stage.Shell.ShowSettings();
        await stage.Settle();
        await stage.Click(Box(stage, $"Allow changes in {name}"));
        Assert.False(stage.Shell.IsUnlocked);
        Assert.Equal("Always read-only", stage.Shell.LockText);
        await stage.Press(Key.Escape);
        Assert.Null(stage.Shell.Settings);

        await stage.Click(stage.Find<Button>("LockButton"));
        Assert.True(stage.Shell.IsChoosingSettings);
        Assert.False(stage.Shell.IsUnlocked);
        await stage.Press(Key.Escape);

        stage.Shell.PlanResend();
        await stage.Settle();
        Assert.True(stage.Shell.Plan!.ShowsOff);
        stage.Shoot("settings-off-review");
        await stage.Click(stage.Find<Button>("RunButton"));
        Assert.True(stage.Shell.IsChoosingSettings);
        await stage.Click(Box(stage, $"Allow changes in {name}"));
        await stage.Press(Key.Escape);
        Assert.Equal("Unlock for 10 minutes", stage.Shell.Plan!.RunLabel);

        stage.Shell.Plan.Close();
        stage.Store.Change(stage.Shell.Connection!.Id, c => c with { IsKeptReadOnly = true });
        stage.Shell.NewMessage();
        await stage.Settle();
        stage.Shell.Tick();
        await stage.Settle();
        Assert.True(stage.Shell.Compose!.ShowsOff);
        stage.Shoot("settings-off-compose");
    }

    [AvaloniaFact]
    public async Task UnlockTimeAndThemeAreKept()
    {
        using var stage = await Shop();
        var looks = new List<Look>();
        stage.Shell.LookChosen += looks.Add;
        stage.Shell.ShowSettings();
        await stage.Settle();
        stage.Shell.Settings!.UnlockTime = new UnlockTime(30);
        await stage.Click(stage.Window.GetVisualDescendants().OfType<RadioButton>().Single(r => Equals(r.Content, "Dark")));
        Assert.Equal(Look.Dark, looks[^1]);
        await stage.Press(Key.Escape);
        Assert.Contains("30 minutes", stage.Shell.LockHint);
        stage.Shell.ShowSettings();
        await stage.Settle();
        Assert.Equal(new UnlockTime(30), stage.Shell.Settings!.UnlockTime);
        Assert.Equal("Dark", stage.Shell.Settings.Looks.Single(l => l.IsChosen).Name);
    }

    [AvaloniaFact]
    public async Task TakingPermissionBackStopsAnAnswer()
    {
        using var stage = await Shop();
        stage.Ai.Services[AiProvider.Claude] = new AiService(AiProvider.Claude, "", []);
        stage.Ai.Hold = new TaskCompletionSource();
        stage.Shell.ShowAskCommand.Execute(null);
        await stage.Until(() => stage.Shell.Ask is { NeedsPermission: true });
        stage.Shell.Ask!.AllowCommand.Execute(null);
        _ = stage.Shell.Ask.AskNow("Which queues need attention?");
        await stage.Until(() => stage.Shell.Ask.IsWorking);
        stage.Shell.ShowSettings();
        await stage.Settle();
        var box = Box(stage, $"Let Ask AI send what it reads in {stage.Shell.ConnectionName} to Anthropic");
        Assert.True(box.IsChecked);
        await stage.Click(box);
        await stage.Press(Key.Escape);
        await stage.Until(() => !stage.Shell.Ask.IsWorking);
        Assert.True(stage.Shell.Ask.NeedsPermission);
        Assert.Equal("Stopped.", stage.Shell.Ask.Exchanges[0].Problem);
    }

    [AvaloniaFact]
    public async Task AFailedSaveSaysSoAndChangesNothing()
    {
        using var stage = await Shop();
        stage.Shell.ShowSettings();
        await stage.Settle();
        var box = Box(stage, "Allow changes in shop-prod");
        stage.BreakSaving();
        await stage.Click(box);
        Assert.Contains("couldn’t save", stage.Shell.Settings!.Problem);
        Assert.True(Box(stage, "Allow changes in shop-prod").IsChecked);
        stage.Shoot("settings-failed");
    }

    [AvaloniaFact]
    public async Task TheSendShortcutDoesNothingBehindSettings()
    {
        using var stage = await Shop();
        stage.Shell.NewMessage();
        await stage.Settle();
        stage.Shell.ShowSettings();
        await stage.Settle();
        await stage.Press(Key.Enter, Stage.Command);
        Assert.False(stage.Shell.IsUnlocked);
    }
}

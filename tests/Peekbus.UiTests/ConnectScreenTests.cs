using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Peekbus.Features.Connections;

namespace Peekbus.UiTests;

public sealed class ConnectScreenTests
{
    private static double Top(Stage stage, string name) => stage.Find<Control>(name).TranslatePoint(default, stage.Window)!.Value.Y is var top ? Math.Round(top) : 0;

    [AvaloniaTheory, InlineData("light", 1440, 900), InlineData("dark", 1440, 900), InlineData("narrow", 980, 560)]
    public async Task NothingMovesBetweenTheChoices(string name, int width, int height)
    {
        using var stage = await Stage.Welcome(name == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, width, height);
        (double, double, double) Places() => (Top(stage, "RabbitTab"), Top(stage, "ConnectButton"), Top(stage, "SampleButton"));
        var start = Places();
        stage.Shoot($"connect-{name}-1-string");
        await stage.Click(stage.Find<RadioButton>("AccountWay"));
        await stage.Settle();
        Assert.True(stage.Shell.Connect!.IsSignIn);
        stage.Shoot($"connect-{name}-2-account");
        Assert.Equal(start, Places());
        await stage.Click(stage.Find<Button>("RabbitTab"));
        await stage.Settle();
        stage.Shoot($"connect-{name}-3-rabbit");
        Assert.Equal(start, Places());
        await stage.Click(stage.Find<Button>("ServiceBusTab"));
        Assert.True(stage.Shell.Connect.IsSignIn);
        Assert.Equal(start, Places());
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task NothingMovesWhenARememberedAccountListsItsNamespaces(string theme)
    {
        using var stage = await Stage.Welcome(theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light);
        var reading = new TaskCompletionSource<IReadOnlyList<FoundNamespace>>();
        stage.Azure.Browser.Add(FakeAzure.Sam);
        stage.Azure.Answer = _ => reading.Task;
        var form = stage.Shell.Connect!;
        (double, double, double) Places() => (Top(stage, "RabbitTab"), Top(stage, "ConnectButton"), Top(stage, "SampleButton"));
        var start = Places();
        await stage.Click(stage.Find<RadioButton>("AccountWay"));
        await stage.Until(() => form.IsChecking);
        await stage.Settle();
        stage.Shoot($"connect-{theme}-5-reading");
        Assert.Equal(start, Places());
        reading.SetResult([.. Enumerable.Range(1, 9).Select(n => new FoundNamespace($"shop-{n}", $"shop-{n}.servicebus.windows.net", "Shop", "westeurope", "Standard"))]);
        await stage.Until(() => form.IsChoosing && !form.IsChecking);
        await stage.Settle();
        stage.Shoot($"connect-{theme}-6-list");
        Assert.Equal(start, Places());
        await stage.Click(stage.Find<Button>("RabbitTab"));
        form.RabbitAddress = "http://rabbit.shop.example:15672";
        await stage.Click(stage.Find<Button>("ConnectButton"));
        await stage.Settle();
        stage.Shoot($"connect-{theme}-7-problem");
        Assert.NotEqual("", form.Problem);
        Assert.Equal(start, Places());
    }

    [AvaloniaFact]
    public async Task BackFromAProjectReturnsToTheSameForm()
    {
        using var stage = await Stage.Welcome();
        var form = stage.Shell.Connect!;
        await stage.Click(stage.Find<Button>("RabbitTab"));
        form.RabbitUser = "warehouse";
        form.UseProjectCommand.Execute(null);
        await stage.Settle();
        await stage.Click(stage.Find<Button>("BackButton"));
        Assert.True(form.UsesRabbit);
        Assert.Equal("warehouse", form.RabbitUser);
    }

    [AvaloniaFact]
    public async Task ASecretShowsOnlyWhenAsked()
    {
        using var stage = await Stage.Welcome();
        var box = stage.Find<TextBox>("ConnectionBox");
        var show = (Button)box.InnerRightContent!;
        Assert.False(box.RevealPassword);
        await stage.Click(show);
        Assert.True(box.RevealPassword);
        Assert.Equal("Hide", show.Content);
        await stage.Click(show);
        Assert.False(box.RevealPassword);
        await stage.Click(show);
        await stage.Click(stage.Find<Button>("RabbitTab"));
        Assert.False(box.RevealPassword);
        Assert.Equal("Show", show.Content);
    }

    [AvaloniaFact]
    public async Task ArrowKeysMoveBetweenTheWaysToConnect()
    {
        using var stage = await Stage.Welcome();
        stage.Find<RadioButton>("StringWay").Focus(NavigationMethod.Tab);
        await stage.Press(Key.Right);
        if (!stage.Shell.Connect!.IsSignIn) await stage.Press(Key.Space);
        Assert.True(stage.Shell.Connect!.IsSignIn);
        Assert.True(stage.Find<RadioButton>("AccountWay").IsFocused);
    }
}

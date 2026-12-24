using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Peekbus.Features.Bus;
using Peekbus.Features.Commands;
using Peekbus.UnitTests;

namespace Peekbus.UiTests;

public class RabbitScreenTests
{
    private static async Task<Stage> Form(FakeRabbit server, string theme, int width = 1440, int height = 900)
    {
        var stage = await Stage.Welcome(theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, width, height);
        stage.Connector = candidate => server.Bus(candidate.Secret);
        stage.Secrets.Remembers = true;
        await stage.Click(stage.Find<Button>("RabbitTab"));
        await stage.Settle();
        return stage;
    }

    private static async Task<Stage> Connected(FakeRabbit server, string theme = "light", int width = 1440, int height = 900)
    {
        var stage = await Form(server, theme, width, height);
        (stage.Shell.Connect!.RabbitAddress, stage.Shell.Connect.RabbitUser, stage.Shell.Connect.RabbitPassword) = ("localhost:15672", "shop", "right");
        await stage.Click(stage.Find<Button>("ConnectButton"));
        await stage.Until(() => stage.Shell.IsConnected && stage.Shell.Messages.Entity is not null);
        return stage;
    }

    private static async Task Open(Stage stage, string name, EntityKind kind = EntityKind.Queue)
    {
        await stage.Press(Avalonia.Input.Key.K, Stage.Command);
        await stage.Type($"open {name}");
        var commands = stage.Shell.Commands;
        await stage.Until(() => commands.Suggestions.Any(x => Matches(x, name, kind)));
        commands.Selected = commands.Suggestions.First(x => Matches(x, name, kind));
        await stage.Press(Avalonia.Input.Key.Enter);
        await stage.Until(() => stage.Shell.Messages.Entity?.Name == name && stage.Shell.Messages.Entity.Kind == kind);
        await stage.Settle();
    }

    private static bool Matches(Suggestion suggestion, string name, EntityKind kind) => suggestion.Intent is Intent.Open open && open.Entity.Name == name && open.Entity.Kind == kind;

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task The_form_warns_about_a_password_in_the_clear(string theme)
    {
        using var stage = await Form(new FakeRabbit(), theme);
        Assert.True(stage.Find<TextBox>("RabbitAddressBox").IsFocused);
        await stage.Type("http://rabbit.shop.example:15672");
        Assert.True(stage.Shell.Connect!.SendsPasswordInClear);
        stage.Shoot($"r1-form-{theme}");
    }

    [AvaloniaFact]
    public async Task A_wrong_password_is_explained_in_the_form()
    {
        using var stage = await Form(new FakeRabbit(), "light");
        (stage.Shell.Connect!.RabbitAddress, stage.Shell.Connect.RabbitUser, stage.Shell.Connect.RabbitPassword) = ("localhost:15672", "shop", "wrong");
        await stage.Click(stage.Find<Button>("ConnectButton"));
        await stage.Until(() => stage.Shell.Connect!.Problem.Length > 0);
        Assert.True(stage.Shell.IsConnecting);
        stage.Shoot("r2-refused");
    }

    [AvaloniaTheory, InlineData("light", 1440), InlineData("dark", 1440), InlineData("light", 980)]
    public async Task Nothing_is_read_until_the_person_says_so(string theme, int width)
    {
        var server = new FakeRabbit();
        using var stage = await Connected(server, theme, width, width < 1000 ? 560 : 900);
        Assert.Equal("billing.failed", stage.Shell.Messages.Entity!.Name);
        Assert.True(stage.Shell.Messages.AsksFirst);
        stage.Shoot($"r3-ask-{theme}-{width}");
        await stage.Shell.RefreshCounts();
        stage.Shell.RefreshCommand.Execute(null);
        await stage.Settle();
        Assert.Empty(server.Reads);
        await stage.Click(stage.Find<Button>("ReadButton"));
        await stage.Until(() => stage.Shell.Messages.Rows.Count == 9);
        Assert.Equal(["billing.failed"], server.Reads);
        Assert.False(stage.Shell.MayWrite);
        stage.Shoot($"r4-read-{theme}-{width}");
        await Open(stage, "billing");
        await stage.Until(() => stage.Shell.Messages.Rows.Count == 32);
        Assert.EndsWith("RabbitMQ hands out only the oldest 32", stage.Shell.Messages.SortText);
        stage.Shoot($"r5-active-{theme}-{width}");
    }

    [AvaloniaFact]
    public async Task An_older_quorum_queue_needs_the_unlock_and_asks_every_time()
    {
        var server = new FakeRabbit("4.2.9");
        using var stage = await Connected(server);
        await Open(stage, "billing");
        Assert.Equal("Unlock for 10 minutes", stage.Shell.ReadLabel);
        stage.Shoot("r6-guarded");
        await stage.Click(stage.Find<Button>("ReadButton"));
        Assert.Empty(server.Reads);
        Assert.Equal("Read once", stage.Shell.ReadLabel);
        await stage.Click(stage.Find<Button>("ReadButton"));
        await stage.Until(() => stage.Shell.Messages.Rows.Count == 42);
        stage.Shell.RefreshCommand.Execute(null);
        await stage.Until(() => stage.Shell.Messages.AsksFirst);
        Assert.Equal(["billing"], server.Reads);
    }

    [AvaloniaFact]
    public async Task Exchanges_streams_and_empty_queues_explain_themselves()
    {
        var server = new FakeRabbit();
        using var stage = await Connected(server);
        await Open(stage, "orders", EntityKind.Topic);
        Assert.False(stage.Shell.Messages.AsksFirst);
        stage.Shoot("r7-exchange");
        await Open(stage, "audit");
        Assert.False(stage.Shell.Messages.MayAsk);
        stage.Shoot("r8-stream");
        await Open(stage, "stock");
        Assert.True(stage.Shell.Messages.IsEmpty);
        stage.Shoot("r9-empty");
        server.Queues.Single(q => (string)q!["name"]! == "stock")!["messages_ready"] = 5;
        await stage.Shell.RefreshCounts();
        await stage.Settle();
        Assert.True(stage.Shell.Messages.AsksFirst);
        Assert.Empty(server.Reads);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task The_map_shows_exchanges_and_asks_before_a_trace(string theme)
    {
        var server = new FakeRabbit();
        using var stage = await Connected(server, theme);
        stage.Shell.ShowFlowCommand.Execute(null);
        await stage.Settle();
        stage.Shoot($"r10-map-{theme}");
        stage.Shell.Flow!.TraceText = "order-1";
        stage.Shell.Flow.TraceCommand.Execute(null);
        await stage.Settle();
        Assert.NotNull(stage.Shell.Question);
        Assert.Empty(server.Reads);
        stage.Shoot($"r11-trace-{theme}");
    }
}

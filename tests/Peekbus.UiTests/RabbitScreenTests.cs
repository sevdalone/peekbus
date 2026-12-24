using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
        Assert.True(stage.Shell.MayWrite);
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

    private static async Task<Stage> Reading(FakeRabbit server, string theme = "light", int width = 1440)
    {
        var stage = await Connected(server, theme, width, width < 1000 ? 560 : 900);
        await stage.Click(stage.Find<Button>("ReadButton"));
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        return stage;
    }

    private static async Task Confirm(Stage stage)
    {
        if (stage.Shell.Plan!.IsLocked)
        {
            stage.Shell.Plan.RunCommand.Execute(null);
            await Task.Delay(450);
        }
        stage.Shell.Plan.RunCommand.Execute(null);
        await stage.Until(() => stage.Shell.Plan is { IsDone: true });
    }

    [AvaloniaTheory, InlineData("light", 1440), InlineData("dark", 1440), InlineData("light", 980)]
    public async Task Dead_letters_go_back_after_a_review(string theme, int width)
    {
        var server = new FakeRabbit().WithFailures();
        using var stage = await Reading(server, theme, width);
        stage.Shell.Messages.CheckAll(true);
        stage.Shell.PlanResend();
        await stage.Settle();
        Assert.Equal("Resend 8 messages", stage.Shell.Plan!.Title);
        stage.Shoot($"r12-resend-{theme}-{width}");
        await Confirm(stage);
        Assert.Equal(("8 messages resent", "They went back to billing and stock.", true), (stage.Shell.Plan.ResultTitle, stage.Shell.Plan.ResultText, stage.Shell.Plan.IsClean));
        Assert.Equal((1, 6, 2), (server.Line.Queues["billing.failed"].Count, server.Line.Queues["billing"].Count, server.Line.Queues["stock"].Count));
        await stage.Until(() => stage.Shell.Messages.Rows.Count == 1);
        stage.Shoot($"r13-resent-{theme}-{width}");
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task An_edit_stays_with_its_message_when_the_queue_moves(string theme)
    {
        var server = new FakeRabbit().WithFailures();
        using var stage = await Reading(server, theme);
        var row = stage.Shell.Messages.Rows.Single(r => r.Message.MessageId == "order-5");
        stage.Shell.Messages.Selected = row;
        stage.Shell.Inspector.Document.Text = """{"orderId":5005}""";
        await stage.Settle();
        server.Line.Queues["billing.failed"].RemoveRange(0, 2);
        stage.Shell.RefreshCommand.Execute(null);
        await stage.Until(() => stage.Shell.Messages.Rows.Count == 7);
        Assert.Equal("order-5", Assert.Single(stage.Shell.Messages.Rows, r => r.IsEdited).Message.MessageId);
        stage.Shell.PlanResend();
        await stage.Settle();
        Assert.Equal(1, stage.Shell.Plan!.EditedCount);
        stage.Shoot($"r14-edited-{theme}");
        await Confirm(stage);
        Assert.Equal("It went back to billing.", stage.Shell.Plan.ResultText);
        Assert.Equal("""{"orderId":5005}""", System.Text.Encoding.UTF8.GetString(Assert.Single(server.Line.Queues["billing"]).Body));
    }

    [AvaloniaFact]
    public async Task Deleting_and_failures_are_told_as_they_are()
    {
        var server = new FakeRabbit().WithFailures();
        using var stage = await Reading(server);
        stage.Shell.Messages.Rows[0].IsChecked = stage.Shell.Messages.Rows[1].IsChecked = true;
        stage.Shell.PlanDelete();
        await stage.Settle();
        stage.Shoot("r15-delete");
        server.Line.IsReachable = false;
        await Confirm(stage);
        stage.Shoot("r16-blocked");
        Assert.Contains("Can’t reach", stage.Shell.Plan!.ResultText);
        Assert.Equal(9, server.Line.Queues["billing.failed"].Count);
    }

    [AvaloniaTheory, InlineData("light", 1440), InlineData("dark", 1440), InlineData("light", 980)]
    public async Task Purging_needs_the_typed_count_and_no_read(string theme, int width)
    {
        var server = new FakeRabbit().WithFailures();
        using var stage = await Connected(server, theme, width, width < 1000 ? 560 : 900);
        Assert.True(stage.Shell.Messages.AsksFirst && stage.Shell.Messages.CanPurge);
        stage.Shell.PlanPurgeCommand.Execute(null);
        await stage.Settle();
        Assert.True(stage.Shell.Plan!.RunCommand.CanExecute(null));
        await stage.Press(Key.Enter);
        Assert.True(stage.Shell.IsUnlocked);
        Assert.False(stage.Shell.Plan.RunCommand.CanExecute(null));
        stage.Shoot($"r17-purge-{theme}-{width}");
        await stage.Type("9");
        stage.Shoot($"r18-purge-typed-{theme}-{width}");
        await Task.Delay(450);
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Plan.IsDone);
        Assert.Equal("9 messages purged", stage.Shell.Plan.ResultTitle);
        Assert.Empty(server.Reads);
    }

    [AvaloniaFact]
    public async Task A_command_waits_for_the_read_it_needs()
    {
        var server = new FakeRabbit().WithFailures();
        using var stage = await Connected(server);
        stage.Shell.Commands.Open();
        stage.Shell.Commands.Text = "resend billing.failed";
        await stage.Settle();
        stage.Shell.Commands.RunSelected();
        await stage.Settle();
        Assert.True(stage.Shell.Messages.AsksFirst);
        Assert.Null(stage.Shell.Plan);
        await stage.Click(stage.Find<Button>("ReadButton"));
        await stage.Until(() => stage.Shell.Plan is not null);
        Assert.Equal("Resend 8 messages", stage.Shell.Plan!.Title);
    }

    [AvaloniaTheory, InlineData("light", 1440), InlineData("dark", 1440), InlineData("light", 980)]
    public async Task Writing_to_an_exchange_shows_who_gets_it(string theme, int width)
    {
        var server = new FakeRabbit();
        using var stage = await Connected(server, theme, width, width < 1000 ? 560 : 900);
        await Open(stage, "orders", EntityKind.Topic);
        await stage.Click(stage.Find<Button>("NewMessageButton"));
        var draft = stage.Shell.Compose!;
        await stage.Settle();
        Assert.True(stage.Find<TextBox>("RoutingKeyBox").IsFocused);
        draft.RoutingKey = "order.placed";
        draft.Subject = "OrderPlaced";
        draft.Document.Text = """{ "orderId": 1001 }""";
        draft.AddPropertyCommand.Execute(null);
        (draft.Properties[0].Name, draft.Properties[0].Text) = ("tenant", "north");
        await stage.Settle();
        Assert.Contains(draft.Steps, s => s.Title.Contains("billing") && s.Title.Contains("stock"));
        stage.Shoot($"r18-compose-{theme}-{width}");
        draft.RunCommand.Execute(null);
        await Task.Delay(450);
        server.Drops = true;
        draft.RunCommand.Execute(null);
        await stage.Until(() => draft.IsDone);
        Assert.Equal("Nothing was sent", draft.ResultTitle);
        stage.Shoot($"r19-dropped-{theme}-{width}");
        draft.Properties[0].Name = "x-death";
        await stage.Settle();
        Assert.True(draft.NeedsFixing);
    }

    [AvaloniaFact]
    public async Task Older_quorum_dead_letters_say_why_only_purge_works()
    {
        var server = new FakeRabbit("4.2.9");
        server.Queues.Single(q => (string)q!["name"]! == "billing.failed")!["type"] = "quorum";
        using var stage = await Connected(server);
        Assert.False(stage.Shell.Messages.CanChange);
        Assert.True(stage.Shell.Messages.CanPurge);
        Assert.Contains("Purge still works", stage.Shell.Messages.FixNote);
        stage.Shoot("r20-off");
    }
}

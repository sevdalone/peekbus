using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Peekbus.Features.Ai;
using Peekbus.Features.Bus;
using Peekbus.Features.Commands;
using Peekbus.Features.Connections;
using Peekbus.UnitTests;

namespace Peekbus.UiTests;

public class SafetyScreenTests
{
    private static JsonNode Queue(string name, string type, int ready) => new JsonObject { ["name"] = name, ["type"] = type, ["messages_ready"] = ready, ["arguments"] = new JsonObject() };

    private static async Task<Stage> Rabbit(FakeRabbit server)
    {
        var stage = await Stage.Welcome();
        stage.Connector = c => server.Bus(c.Secret);
        stage.Secrets.Remembers = true;
        stage.Shell.Connect!.UseRabbitCommand.Execute(null);
        (stage.Shell.Connect.RabbitAddress, stage.Shell.Connect.RabbitUser, stage.Shell.Connect.RabbitPassword) = ("localhost:15672", "shop", "right");
        await stage.Shell.Connect.ConnectCommand.ExecuteAsync(null);
        await stage.Until(() => stage.Shell.IsConnected && stage.Shell.Tree.Rows.Count > 0);
        return stage;
    }

    private static BusEntity Entity(Stage stage, string name) => stage.Shell.Tree.Rows.First(r => r.Entity?.Name == name && r.Entity.Kind == EntityKind.Queue).Entity!;

    [AvaloniaFact]
    public async Task Searching_everywhere_asks_even_when_the_known_counts_were_empty()
    {
        var server = new FakeRabbit();
        foreach (var queue in server.Queues) queue!["messages_ready"] = 0;
        using var stage = await Rabbit(server);
        foreach (var queue in server.Queues) if ((string)queue!["type"]! == "classic") queue["messages_ready"] = 5;
        stage.Shell.Commands.Run(new Suggestion("", "", "", new Intent.FindEverywhere("order")));
        await stage.Until(() => stage.Shell.IsAsking);
        Assert.Empty(server.Reads);
        stage.Shell.AcceptQuestionCommand.Execute(null);
        await stage.Until(() => stage.Shell.Everywhere is { IsSearching: false });
        Assert.NotEmpty(server.Reads);
    }

    [AvaloniaFact]
    public async Task Read_once_never_carries_over_to_another_queue()
    {
        var server = new FakeRabbit("4.2.0");
        server.Queues.Add(Queue("drained", "quorum", 3));
        server.Queues.Add(Queue("precious", "quorum", 3));
        using var stage = await Rabbit(server);
        await stage.Shell.OpenEntityCommand.ExecuteAsync(Entity(stage, "drained"));
        stage.Shell.ToggleLockCommand.Execute(null);
        server.Queues.Single(q => (string)q!["name"]! == "drained")!["messages_ready"] = 0;
        await stage.Shell.RefreshCounts();
        await stage.Shell.ReadMessagesCommand.ExecuteAsync(null);
        await stage.Shell.OpenEntityCommand.ExecuteAsync(Entity(stage, "precious"));
        await stage.Settle();
        Assert.True(stage.Shell.Messages.AsksFirst);
        Assert.Empty(server.Reads);
    }

    [AvaloniaTheory, InlineData(249), InlineData(250), InlineData(251), InlineData(1000)]
    public async Task One_confirmation_is_one_read(int waiting)
    {
        var server = new FakeRabbit("4.2.0");
        server.Queues.Add(Queue("precious", "quorum", waiting));
        using var stage = await Rabbit(server);
        await stage.Shell.OpenEntityCommand.ExecuteAsync(Entity(stage, "precious"));
        stage.Shell.ToggleLockCommand.Execute(null);
        await stage.Shell.ReadMessagesCommand.ExecuteAsync(null);
        await stage.Until(() => stage.Shell.Messages.Rows.Count == waiting && !stage.Shell.Messages.IsLoading);
        Assert.Single(server.Reads);
    }

    [AvaloniaFact]
    public async Task A_waiting_question_is_dropped_when_the_namespace_changes()
    {
        using var stage = await Stage.Sample();
        stage.Ai.Models.Add(FakeAi.Local);
        stage.Ai.HoldFind = new TaskCompletionSource();
        stage.Shell.Commands.Run(new Suggestion("", "", "", new Intent.Ask("why is billing failing?")));
        await stage.Settle();
        stage.Shell.UseCommand.Execute(new Connection("other", "other", ConnectionKind.Sample, "other"));
        await stage.Until(() => stage.Shell.ConnectionName == "other" && stage.Shell.Messages.Rows.Count > 0);
        stage.Ai.HoldFind.SetResult();
        for (var i = 0; i < 10; i++) await stage.Settle();
        Assert.Empty(stage.Ai.Sent);
    }

    [AvaloniaFact]
    public async Task A_broken_answer_from_a_model_is_explained()
    {
        using var stage = await Stage.Sample();
        stage.Ai.Models.Add(FakeAi.Local);
        stage.Ai.Breaks = new NullReferenceException();
        stage.Shell.ShowAskCommand.Execute(null);
        await stage.Until(() => stage.Shell.Ask is { CanAsk: true });
        stage.Shell.Ask!.Question = "why?";
        await stage.Shell.Ask.AskCommand.ExecuteAsync(null);
        Assert.False(stage.Shell.Ask.IsWorking);
        Assert.Contains("stopped answering", stage.Shell.Ask.Exchanges[0].Problem);
    }

    [AvaloniaFact]
    public async Task Forgetting_the_last_namespace_closes_its_connection()
    {
        using var stage = await Rabbit(new FakeRabbit());
        stage.Shell.RemoveConnectionCommand.Execute(null);
        stage.Shell.AcceptQuestionCommand.Execute(null);
        await stage.Until(() => stage.Shell.Connection is null);
        await stage.Shell.RefreshCounts();
        Assert.Empty(stage.Shell.Tree.Rows);
    }

    [AvaloniaTheory, InlineData(false), InlineData(true)]
    public async Task The_row_with_keyboard_focus_has_a_visible_ring(bool isDark)
    {
        using var stage = await Stage.Sample();
        Avalonia.Application.Current!.RequestedThemeVariant = isDark ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
        var row = stage.Find<ListBox>("Table").ContainerFromIndex(2)!;
        row.Focus(NavigationMethod.Tab);
        await stage.Settle();
        var shown = row.GetVisualDescendants().OfType<ContentPresenter>().First();
        Assert.True(shown.BoxShadow is { Count: 1 } ring && ring[0] is { IsInset: true, Spread: 2 });
        Assert.True(shown.BorderThickness.IsUniform);
        stage.Shoot($"focus-ring-{(isDark ? "dark" : "light")}");
        Avalonia.Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Default;
    }
}

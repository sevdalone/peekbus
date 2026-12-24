using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Docker;
using Peekbus.Features.Projects;
using Peekbus.Features.Terminal;
using Peekbus.Features.Trends;

namespace Peekbus.UiTests;

public class SecondLookTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 14, 20, 0, TimeSpan.Zero);
    private const string TestString = "Endpoint=sb://shop-test.servicebus.windows.net/;SharedAccessKeyName=read;SharedAccessKey=c2FtcGxl";

    public static TheoryData<string, bool, int, int> Looks => new() { { "light", false, 1440, 900 }, { "dark", true, 1440, 900 }, { "narrow", false, 980, 560 } };

    private static Trend Rising() => new([.. Enumerable.Range(0, 60).Select(i => new Reading(Now.AddSeconds(-20 * (59 - i)), 168 + (i < 22 ? i / 6 : i < 40 ? 4 + (i - 22) * 2 : 40 + (i - 40) / 3), Math.Max(38, 828 - i * 14 + i % 5 * 9)))], 60);

    private static ThemeVariant Theme(bool isDark) => isDark ? ThemeVariant.Dark : ThemeVariant.Light;

    private static async Task<Stage> Saved(ThemeVariant? theme = null, int width = 1440, int height = 900, params Func<Candidate, IBus>[] connect)
    {
        var stage = await Stage.Welcome(theme, width, height);
        stage.Secrets.Remembers = true;
        if (connect.Length > 0) stage.Connector = connect[0];
        foreach (var name in new[] { "shop-test", "shop-production", "warehouse-test" }) stage.Store.Keep(stage.Store.FromConnectionString(TestString.Replace("shop-test", name)));
        await stage.Shell.Follow(new OpenRequest("shop-test", ""));
        return stage;
    }

    [AvaloniaTheory, MemberData(nameof(Looks))]
    public async Task Deleting_with_a_copy_lets_you_send_the_messages_again(string look, bool isDark, int width, int height)
    {
        using var stage = await Stage.Sample(Theme(isDark), width, height);
        stage.Secrets.Remembers = true;
        var shell = stage.Shell;
        Assert.False(shell.HasRemoved);
        shell.ToggleLockCommand.Execute(null);
        shell.Messages.CheckAll(true);
        shell.PlanDeleteCommand.Execute(null);
        var count = shell.Plan!.Plan.Count;
        Assert.False(shell.Plan.KeepsCopy);
        shell.Plan.KeepsCopy = true;
        await stage.Settle();
        stage.Shoot($"undo-1-review-{look}");
        await shell.Plan.RunCommand.ExecuteAsync(null);
        await stage.Until(() => shell.HasRemoved);
        Assert.True(shell.Plan.IsClean, shell.Plan.ResultTitle);
        stage.Shoot($"undo-2-done-{look}");
        await stage.Click(stage.Find<Button>("SendAgainButton"));
        await stage.Until(() => shell.Plan is { IsReviewing: true });
        Assert.Contains("again", shell.Plan!.Plan.Title);
        await stage.Press(Key.Escape);
        Assert.Null(shell.Plan);
        await shell.ShowRemovedCommand.ExecuteAsync(null);
        await stage.Settle();
        stage.Shoot($"undo-3-removed-{look}");
        var row = Assert.Single(shell.Removed!.Batches!);
        Assert.Equal(count, row.Batch.Left);
        shell.Removed.SendCommand.Execute(row);
        await stage.Settle();
        stage.Shoot($"undo-4-send-{look}");
        await shell.Plan!.RunCommand.ExecuteAsync(null);
        await stage.Until(() => shell.Removed.Batches is [{ MaySend: false }]);
        stage.Shoot($"undo-5-sent-{look}");
        shell.Plan.Close();
        shell.Removed.DeleteCommand.Execute(shell.Removed.Batches![0]);
        await stage.Settle();
        stage.Shoot($"undo-6-delete-{look}");
        shell.AcceptQuestionCommand.Execute(null);
        await stage.Until(() => shell.Removed.IsEmpty);
        Assert.False(shell.HasRemoved);
        stage.Shoot($"undo-7-empty-{look}");
        await stage.Press(Key.Escape);
        Assert.Null(shell.Removed);
    }

    [AvaloniaFact]
    public async Task Nothing_is_deleted_when_the_keychain_is_locked()
    {
        using var stage = await Stage.Sample();
        var shell = stage.Shell;
        shell.ToggleLockCommand.Execute(null);
        shell.Messages.CheckAll(true);
        var rows = shell.Messages.Rows.Count;
        shell.PlanDeleteCommand.Execute(null);
        shell.Plan!.KeepsCopy = true;
        await shell.Plan.RunCommand.ExecuteAsync(null);
        await stage.Settle();
        Assert.False(shell.Plan.IsClean);
        Assert.Equal(rows, shell.Messages.Rows.Count);
        Assert.False(shell.HasRemoved);
        stage.Shoot("undo-locked");
    }

    [AvaloniaTheory, MemberData(nameof(Looks))]
    public async Task Counts_draw_a_line_and_two_charts(string look, bool isDark, int width, int height)
    {
        using var stage = await Stage.Sample(Theme(isDark), width, height);
        for (var i = 0; i < 4; i++) await stage.Shell.RefreshCounts();
        await stage.Settle();
        Assert.True(stage.Shell.Trend!.HasEnough);
        var search = stage.Find<TextBox>("SearchBox");
        var messages = stage.Window.GetVisualDescendants().OfType<Peekbus.Features.Messages.MessagesView>().Single();
        Assert.InRange(search.TranslatePoint(new Point(search.Bounds.Width, 0), messages)!.Value.X, 0, messages.Bounds.Width - 17);
        stage.Shoot($"trend-0-steady-{look}");
        Assert.Equal(look != "narrow", stage.Find<Button>("TrendButton").IsEffectivelyVisible);
        stage.Shell.Trend = Rising();
        await stage.Settle();
        stage.Shoot($"trend-1-line-{look}");
        var button = stage.Find<Button>("TrendButton");
        button.Flyout!.ShowAt(button);
        await stage.Settle();
        stage.Shoot($"trend-2-open-{look}");
        button.Flyout.Hide();
        await stage.Shell.Follow(new OpenRequest("", Path.GetTempPath()));
        Assert.NotNull(stage.Shell.Connect);
    }

    private static Described[] Test =>
    [
        new("Queue", "inbox", "payments", [new("Messages expire after", "1 day")]), new("Queue", "inbox", "returns", []), new("Queue", "inbox", "stock-updates", [new("Forwards to", "Nowhere")]), new("Topic", "waypoints", "orders", []),
        new("Subscription", "git-branch", "orders/billing", [new("Tries before dead letter", "3"), new("Lock lasts", "30 seconds")]), new("Subscription", "git-branch", "orders/fraud-check", []),
        new("Subscription", "git-branch", "orders/shipping", [new("Rule paid-only", "Amount > 0")]),
    ];

    private static Described[] Production =>
    [
        new("Queue", "inbox", "payments", [new("Messages expire after", "14 days")]), new("Queue", "inbox", "legacy-invoices", []), new("Queue", "inbox", "stock-updates", [new("Forwards to", "warehouse-in")]), new("Topic", "waypoints", "orders", []),
        new("Subscription", "git-branch", "orders/billing", [new("Tries before dead letter", "10"), new("Lock lasts", "5 minutes")]),
        new("Subscription", "git-branch", "orders/shipping", [new("Rule paid-only", "Status = 'Paid'")]),
    ];

    private static SlowBus Answering(Func<Task<IReadOnlyList<Described>>> settings)
    {
        var bus = new SlowBus { Settings = settings };
        bus.Listed.SetResult();
        return bus;
    }

    [AvaloniaTheory, MemberData(nameof(Looks))]
    public async Task Two_connections_are_compared(string look, bool isDark, int width, int height)
    {
        var opened = new List<SlowBus>();
        var fails = false;
        var hold = new TaskCompletionSource();
        using var stage = await Saved(Theme(isDark), width, height, candidate =>
        {
            var bus = Answering(async () =>
            {
                if (candidate.Connection.Name == "warehouse-test") return Test;
                if (candidate.Connection.Name == "shop-production") await hold.Task;
                return fails ? throw new InvalidOperationException("The server closed the connection.") : candidate.Connection.Name == "shop-test" ? Test : Production;
            });
            opened.Add(bus);
            return bus;
        });
        var shell = stage.Shell;
        await stage.Until(() => shell.Messages.Rows.Count > 0);
        shell.ShowCompareCommand.Execute(null);
        await stage.Settle();
        stage.Shoot($"compare-1-choose-{look}");
        var page = shell.Compare!;
        Assert.Equal(["shop-production", "warehouse-test"], page.Others.Select(c => c.Name));
        page.Other = page.Others[0];
        await stage.Settle();
        Assert.True(page.IsReading);
        stage.Shoot($"compare-2-reading-{look}");
        hold.SetResult();
        await stage.Until(() => page.HasAnswer);
        Assert.Equal("8 differences, 1 the same", page.Summary);
        Assert.True(opened[^1].IsClosed);
        Assert.False(opened[0].IsClosed);
        stage.Shoot($"compare-3-found-{look}");
        page.Filter = "nothing-like-it";
        await stage.Settle();
        stage.Shoot($"compare-4-filter-{look}");
        page.Filter = "";
        fails = true;
        await page.ReadCommand.ExecuteAsync(null);
        await stage.Settle();
        Assert.Contains("The server closed the connection.", page.Problem);
        stage.Shoot($"compare-5-problem-{look}");
        fails = false;
        page.Other = page.Others[1];
        await stage.Until(() => page.IsSame);
        stage.Shoot($"compare-6-same-{look}");
        await stage.Press(Key.Escape);
        Assert.Null(shell.Compare);
    }

    [AvaloniaTheory, MemberData(nameof(Looks))]
    public async Task Docker_is_asked_only_on_a_click_and_connects(string look, bool isDark, int width, int height)
    {
        using var stage = await Stage.Welcome(Theme(isDark), width, height);
        Assert.Equal(0, stage.Docker.Looks);
        stage.Docker.Answer = new DockerAnswer(DockerState.Running,
        [
            new(FindingKind.ServiceBusString, "localhost", "Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;") { Label = "shop-emulator", Broker = "Service Bus emulator", Files = ["localhost:5672"] },
            new(FindingKind.Rabbit, "localhost", "hidden-password") { Label = "shop-rabbitmq", User = "shop", VirtualHost = "/", Address = "http://localhost:15672", Files = ["localhost:15672"] },
        ], "stock-rabbit doesn’t publish its management port, 15672, so Peekbus can’t reach it.");
        await stage.Click(stage.Find<Button>("DockerButton"));
        var connect = stage.Shell.Connect!;
        await stage.Until(() => connect.Findings.Count == 2);
        Assert.Equal((1, "Connect"), (stage.Docker.Looks, connect.ConnectLabel));
        stage.Shoot($"docker-1-found-{look}");
        connect.Picked = connect.Findings[1];
        Assert.Equal("Connect", connect.ConnectLabel);
        await connect.ConnectCommand.ExecuteAsync(null);
        await stage.Until(() => stage.Shell.Connect is null);
        Assert.Equal("shop-rabbitmq", stage.Shell.ConnectionName);
    }

    [AvaloniaTheory]
    [InlineData(DockerState.Missing, "can’t find Docker"), InlineData(DockerState.Stopped, "isn’t running"), InlineData(DockerState.Running, "No RabbitMQ")]
    public async Task Docker_says_why_it_found_nothing(DockerState state, string text)
    {
        using var stage = await Stage.Welcome();
        stage.Docker.Answer = new DockerAnswer(state, [], "");
        await stage.Shell.Connect!.LookInDockerCommand.ExecuteAsync(null);
        await stage.Settle();
        Assert.Contains(text, stage.Shell.Connect.ScanText);
        stage.Shoot($"docker-2-{state}");
    }

    [AvaloniaFact]
    public async Task Selecting_and_reviewing_many_messages_is_quick()
    {
        const int many = 50_000;
        var bus = new SlowBus { Entities = [new BusEntity(EntityKind.Queue, "payment-capture") { DeadLetters = many }], Dead = many };
        bus.Listed.SetResult();
        bus.Checked.SetResult();
        using var stage = await Saved(connect: _ => bus);
        var messages = stage.Shell.Messages;
        await stage.Until(() => messages.Rows.Count == many && !messages.IsLoading);
        messages.Selected = messages.Rows[0];
        Assert.InRange(Milliseconds(() => messages.CheckThrough(messages.Rows[^1])), 0, 100);
        Assert.Equal(many, messages.CheckedCount);
        messages.Edit(messages.Rows[5].Message.Key, "{}");
        Assert.InRange(Milliseconds(stage.Shell.PlanResend), 0, 100);
        Assert.Equal(1, stage.Shell.Plan!.EditedCount);
        Assert.InRange(Milliseconds(() => messages.Rows[7].IsChecked = false), 0, 100);
        Assert.Equal(many - 1, stage.Shell.Plan!.Sequences.Count);

        static double Milliseconds(Action act)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            act();
            var spent = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            TestContext.Current.TestOutputHelper!.WriteLine($"{spent:F1} ms");
            return spent;
        }
    }

    [AvaloniaFact]
    public async Task The_terminal_opens_connections_and_folders()
    {
        using var stage = await Saved();
        var shell = stage.Shell;
        await stage.Until(() => shell.Messages.Rows.Count > 0);
        Assert.Equal("shop-test", shell.ConnectionName);
        await shell.Follow(new OpenRequest("warehouse-test", ""));
        Assert.Equal("warehouse-test", shell.ConnectionName);
        await shell.Follow(new OpenRequest("", Path.GetTempPath()));
        Assert.True(shell.Connect is { UsesProject: true, MayCancel: false } or { UsesProject: true });
        await shell.Follow(new OpenRequest("warehouse-test", ""));
        Assert.Null(shell.Connect);
    }
}

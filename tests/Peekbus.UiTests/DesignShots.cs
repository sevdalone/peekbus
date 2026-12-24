using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Peekbus.Features.Compare;
using Peekbus.Features.Projects;
using Peekbus.Features.Removed;
using Peekbus.Features.Trends;

namespace Peekbus.UiTests;

public class DesignShots
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 14, 20, 0, TimeSpan.Zero);

    private static Trend Rising() => new([.. Enumerable.Range(0, 60).Select(i => new Reading(Now.AddSeconds(-20 * (59 - i)), 168 + (i < 22 ? i / 6 : i < 40 ? 4 + (i - 22) * 2 : 40 + (i - 40) / 3), Math.Max(38, 828 - i * 14 + i % 5 * 9)))]);

    private static CompareViewModel Differences(bool chosen) => new("shop-test", ["shop-production", "warehouse-test"], !chosen ? [] :
    [
        Difference.Heading("Only in one of them", 3),
        new("orders/fraud-check", "git-branch", "Subscription", "Exists", "Missing", IsMissingRight: true),
        new("returns", "inbox", "Queue", "Exists", "Missing", IsMissingRight: true),
        new("legacy-invoices", "inbox", "Queue", "Missing", "Exists", IsMissingLeft: true),
        Difference.Heading("Set differently", 5),
        new("orders/billing", "git-branch", "Tries before dead letter", "3", "10"),
        new("orders/billing", "git-branch", "Lock lasts", "30 seconds", "5 minutes"),
        new("orders/shipping", "git-branch", "Rule paid-only", "Amount > 0", "Status = 'Paid'"),
        new("payments", "inbox", "Messages expire after", "1 day", "14 days"),
        new("stock-updates", "inbox", "Forwards to", "Nowhere", "warehouse-in"),
    ], chosen ? "8 differences, 21 the same" : "", () => { });

    private static RemovedViewModel Copies(bool any) => new(!any ? [] :
    [
        new("orders / billing", "38 dead letters deleted", "Today, 14:06", "Kept until 31 December", "Goes to the topic orders. Its 4 subscriptions get a copy if their rules match."),
        new("payments", "1,204 active messages purged", "Yesterday, 17:42", "Kept until 30 December", "Goes to the queue payments, where your app gets them."),
        new("stock-updates", "2 dead letters deleted", "Monday, 09:15", "Kept until 28 December", "Sent again today, 10:31.", true),
    ], () => { });

    public static TheoryData<string, bool, int, int> Looks => new() { { "light", false, 1440, 900 }, { "dark", true, 1440, 900 }, { "narrow", false, 980, 560 } };

    [AvaloniaTheory, MemberData(nameof(Looks))]
    public async Task Draw(string look, bool isDark, int width, int height)
    {
        var theme = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
        using (var welcome = await Stage.Welcome(theme, width, height))
        {
            welcome.Shoot($"docker-1-connect-{look}");
            var connect = welcome.Shell.Connect!;
            connect.UseProjectCommand.Execute(null);
            connect.ScanText = "Running in Docker on this computer";
            connect.Findings = [new(FindingKind.ServiceBusString, "localhost", "x") { Label = "shop-rabbitmq", Broker = "RabbitMQ, user shop", Files = ["localhost:15672"] }, new(FindingKind.ServiceBusString, "localhost", "y") { Label = "shop-emulator", Broker = "Service Bus emulator", Files = ["localhost:5672"] }];
            connect.Picked = connect.Findings[0];
            await welcome.Settle();
            welcome.Shoot($"docker-2-found-{look}");
        }
        using var stage = await Stage.Sample(theme, width, height);
        var shell = stage.Shell;
        shell.Trend = Rising();
        shell.HasRemoved = true;
        shell.Connection = new Peekbus.Features.Connections.Connection("test", "shop-test", Peekbus.Features.Connections.ConnectionKind.ConnectionString, "shop-test.servicebus.windows.net");
        await stage.Settle();
        stage.Shoot($"trend-1-header-{look}");
        var button = stage.Find<Button>("TrendButton");
        button.Flyout!.ShowAt(button);
        await stage.Settle();
        stage.Shoot($"trend-2-open-{look}");
        button.Flyout.Hide();
        shell.ToggleLockCommand.Execute(null);
        shell.Messages.CheckAll(true);
        shell.PlanDeleteCommand.Execute(null);
        shell.Plan!.KeepsCopy = true;
        await stage.Settle();
        stage.Shoot($"undo-1-review-{look}");
        await shell.Plan.RunCommand.ExecuteAsync(null);
        await stage.Settle();
        stage.Shoot($"undo-2-done-{look}");
        shell.Plan.Close();
        shell.Removed = Copies(true);
        await stage.Settle();
        stage.Shoot($"undo-3-removed-{look}");
        shell.Removed = Copies(false);
        await stage.Settle();
        stage.Shoot($"undo-4-empty-{look}");
        shell.Removed = null;
        shell.Compare = Differences(true);
        await stage.Settle();
        stage.Shoot($"compare-1-{look}");
        shell.Compare = Differences(false);
        await stage.Settle();
        stage.Shoot($"compare-2-choose-{look}");
    }
}

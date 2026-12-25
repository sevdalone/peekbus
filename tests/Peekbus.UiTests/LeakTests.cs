using System.Runtime.CompilerServices;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Messages;

namespace Peekbus.UiTests;

public class LeakTests
{
    private static async Task Collect(Stage stage)
    {
        for (var i = 0; i < 4; i++)
        {
            await stage.Settle();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.SystemIdle);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect(2, GCCollectionMode.Forced, true, true);
    }

    private static async Task<long> Heap(Stage stage)
    {
        await Collect(stage);
        var heap = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        return heap.HeapSizeBytes - heap.FragmentedBytes;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<Dictionary<string, WeakReference>> UseEverything(Stage stage)
    {
        var shell = stage.Shell;
        var seen = new Dictionary<string, WeakReference>();
        await stage.Until(() => shell.Messages.Rows.Count > 0);
        seen["message row"] = new(shell.Messages.Rows[0]);
        seen["message"] = new(shell.Messages.Rows[0].Message);
        shell.ShowFlowCommand.Execute(null);
        await stage.Settle();
        seen["flow map"] = new(shell.Flow!);
        shell.Flow!.TraceText = "ORD";
        shell.Flow.TraceCommand.Execute(null);
        await stage.Until(() => !shell.Flow.IsTracing);
        shell.Flow.Close();
        await stage.Settle();
        shell.NewMessageCommand.Execute(null);
        await stage.Settle();
        seen["new message"] = new(shell.Compose!);
        shell.Compose!.Close();
        await stage.Settle();
        shell.Commands.Run(Peekbus.Features.Commands.IntentParser.Suggest("find ORD everywhere", new([], "", false))[0]);
        await stage.Until(() => shell.Everywhere is { IsSearching: false });
        seen["search"] = new(shell.Everywhere!);
        shell.Everywhere!.Close();
        await stage.Settle();
        shell.ShowAskCommand.Execute(null);
        await stage.Settle();
        seen["conversation"] = new(shell.Ask!);
        shell.Ask!.Close();
        await stage.Settle();
        shell.Messages.CheckAll(true);
        shell.PlanResend();
        await stage.Settle();
        seen["review"] = new(shell.Plan!);
        shell.Plan!.Close();
        await stage.Settle();
        return seen;
    }

    [AvaloniaFact]
    public async Task Leaving_a_namespace_frees_everything_it_used()
    {
        var buses = new List<WeakReference>();
        using var stage = await Stage.Welcome();
        stage.Connector = _ =>
        {
            var bus = new SampleBus(TimeProvider.System);
            buses.Add(new WeakReference(bus));
            return bus;
        };
        stage.Shell.Connect!.OpenSampleCommand.Execute(null);
        var seen = await UseEverything(stage);
        seen["bus"] = buses[^1];
        await Switch(stage);
        await UseEverything(stage);
        await Collect(stage);
        Assert.Empty(seen.Where(s => s.Value.IsAlive).Select(s => s.Key));
    }

    private static async Task Switch(Stage stage)
    {
        stage.Shell.UseCommand.Execute(stage.Shell.Connection! with { });
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
    }

    [AvaloniaFact]
    public async Task Memory_stays_level_over_many_rounds()
    {
        using var stage = await Stage.Sample();
        for (var i = 0; i < 14; i++) await Round(stage);
        var perRound = new List<long>();
        var before = await Heap(stage);
        for (var stretch = 0; stretch < 4; stretch++)
        {
            for (var i = 0; i < 7; i++) await Round(stage);
            var now = await Heap(stage);
            perRound.Add((now - before) / 7);
            before = now;
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"Bytes per round in each stretch: {string.Join(", ", perRound)}. {before:N0} at rest");
        Assert.InRange(perRound.Min(), long.MinValue, 5_000);
        Assert.InRange(perRound.Order().ElementAt(1), long.MinValue, 5_000);
    }

    private static async Task Round(Stage stage)
    {
        await UseEverything(stage);
        await Switch(stage);
        await stage.Shell.RefreshCounts();
        foreach (var row in stage.Shell.Messages.Rows.Take(20))
        {
            stage.Shell.Messages.Selected = row;
            await stage.Settle();
        }
    }
}

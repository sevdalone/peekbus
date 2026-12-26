using System.Runtime.CompilerServices;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Messages;

namespace Peekbus.UiTests;

public class LeakTests
{
    private const int Stretches = 14;
    private const int RoundsInStretch = 7;
    private const int FewestStretchesApart = 3;
    private const int MostGrowth = 7_500;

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
        var heaps = new List<long> { await Heap(stage) };
        while (heaps.Count <= Stretches)
        {
            for (var i = 0; i < RoundsInStretch; i++) await Round(stage);
            heaps.Add(await Heap(stage));
        }
        var growth = Trend(heaps) / RoundsInStretch;
        var measured = $"{growth:N0} bytes per round. Heap after each stretch: {string.Join(", ", heaps)}";
        TestContext.Current.TestOutputHelper?.WriteLine(measured);
        Assert.True(growth <= MostGrowth, measured);
    }

    private static double Trend(List<long> heaps)
    {
        var slopes = (from first in Enumerable.Range(0, heaps.Count)
                      from last in Enumerable.Range(0, heaps.Count)
                      where last - first >= FewestStretchesApart
                      select (double)(heaps[last] - heaps[first]) / (last - first)).Order().ToList();
        return slopes[slopes.Count / 2];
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

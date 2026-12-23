using System.Diagnostics;
using Peekbus.Features.Bus;

namespace Peekbus.UnitTests;

public class PaceTests
{
    [Fact]
    public async Task Waits_only_after_the_budget_is_spent()
    {
        var pace = new Pace(1_000, 1_000, TimeProvider.System);
        await pace.Take(500, default);
        Assert.True(pace.Take(700, default).IsCompletedSuccessfully);
        var clock = Stopwatch.StartNew();
        await pace.Take(1, default);
        Assert.InRange(clock.ElapsedMilliseconds, 150, 2_000);
    }

    [Fact]
    public async Task Leaves_room_for_other_apps_on_the_standard_tier()
    {
        var pace = Pace.ForStandardTier();
        var clock = Stopwatch.StartNew();
        var spent = 0;
        while (true)
        {
            await pace.Take(250, default);
            if (clock.ElapsedMilliseconds >= 1_000) break;
            spent += 250;
        }
        Assert.InRange(spent, 750, 1_250);
    }

    [Fact]
    public async Task Counts_give_way_to_messages()
    {
        var pace = new Pace(100, 1_000, TimeProvider.System);
        await pace.Take(600, default);
        var order = new List<string>();
        var counts = Enumerable.Range(0, 5).Select(async _ =>
        {
            await pace.TakeLast(100, default);
            lock (order) order.Add("counts");
        }).ToList();
        await pace.Take(500, default);
        lock (order) order.Add("messages");
        await Task.WhenAll(counts);
        Assert.Equal("messages", order[0]);
    }

    [Fact]
    public async Task Unused_credits_come_back()
    {
        var pace = new Pace(100, 100, TimeProvider.System);
        await pace.Take(100, default);
        pace.Settle(100, 0);
        Assert.True(pace.Take(1, default).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Premium_is_not_paced()
    {
        var pace = new Pace(1, 1, TimeProvider.System);
        pace.Lift();
        for (var i = 0; i < 100; i++) Assert.True(pace.Take(1_000, default).IsCompletedSuccessfully);
        await pace.Take(1, default);
    }
}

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

    private sealed class HandClock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerHour;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(double seconds) => Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }

    [Fact]
    public void Says_so_when_a_read_has_to_wait_and_stops_soon_after()
    {
        var clock = new HandClock();
        var pace = new Pace(100, 100, clock);
        using var stop = new CancellationTokenSource();
        Assert.False(pace.IsSlowed(true));
        pace.Spend(400);
        Assert.False(pace.IsSlowed(true));
        _ = pace.Take(1, stop.Token);
        Assert.True(pace.IsSlowed(false));
        stop.Cancel();
        clock.Advance(4);
        Assert.True(pace.IsSlowed(false));
        clock.Advance(1);
        Assert.False(pace.IsSlowed(false));
    }

    [Fact]
    public void A_short_wait_is_not_worth_saying()
    {
        var pace = new Pace(100, 100, new HandClock());
        using var stop = new CancellationTokenSource();
        pace.Spend(150);
        _ = pace.Take(1, stop.Token);
        Assert.False(pace.IsSlowed(true));
        stop.Cancel();
    }

    [Fact]
    public void Many_short_waits_in_a_row_are_said_once_they_add_up()
    {
        var clock = new HandClock();
        var pace = new Pace(100, 100, clock);
        for (var i = 0; i < 6; i++)
        {
            using var stop = new CancellationTokenSource();
            pace.Spend(i == 0 ? 130 : 30);
            _ = pace.Take(1, stop.Token);
            stop.Cancel();
            Assert.Equal(i >= 3, pace.IsSlowed(false));
            clock.Advance(0.3);
        }
    }

    [Fact]
    public void Waiting_counts_are_told_apart_and_premium_never_slows()
    {
        var pace = new Pace(100, 100, new HandClock());
        using var stop = new CancellationTokenSource();
        pace.Spend(400);
        _ = pace.TakeLast(1, stop.Token);
        Assert.False(pace.IsSlowed(false));
        Assert.True(pace.IsSlowed(true));
        pace.Lift();
        Assert.False(pace.IsSlowed(true));
        stop.Cancel();
    }
}

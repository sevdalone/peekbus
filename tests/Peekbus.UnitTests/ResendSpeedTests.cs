using System.Diagnostics;
using Peekbus.Features.Bus;
using Peekbus.Features.Plans;

namespace Peekbus.UnitTests;

public sealed class ResendSpeedTests
{
    private static readonly BusEntity Capture = new(EntityKind.Queue, "payment-capture") { DeadLetters = 41 };

    private sealed class Seen : IProgress<int>
    {
        public List<int> Counts { get; } = [];
        public void Report(int count) => Counts.Add(count);
    }

    [Fact]
    public async Task A_drip_keeps_its_speed_and_does_not_catch_up()
    {
        var drip = new Drip(20, TimeProvider.System);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < 5; i++) await drip.Take(4, default);
        Assert.InRange(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 780, 2_500);
    }

    [Fact]
    public void Speeds_say_how_long_they_take()
    {
        Assert.Empty(ResendSpeed.For(10));
        Assert.Equal([0, 10, 5, 1], ResendSpeed.For(41).Select(s => s.PerSecond));
        Assert.Equal(["", "takes about 2 minutes", "takes about 8 minutes", "takes about 17 minutes", "takes about 83 minutes"], ResendSpeed.For(5_000).Select(s => s.Note));
        Assert.Equal("about 14 hours", ResendSpeed.About(50_000));
    }

    [Fact]
    public async Task Stopping_a_slow_resend_leaves_the_rest()
    {
        var bus = new SampleBus(TimeProvider.System);
        var all = (await bus.Peek(Capture, Shelf.DeadLetters, 0, 100, default)).Select(m => m.Sequence).ToList();
        using var stop = new CancellationTokenSource(700);
        var seen = new Seen();
        var outcome = await bus.Resend(Capture, Shelf.DeadLetters, all, ResendOptions.Default with { PerSecond = 10 }, seen, stop.Token);
        Assert.InRange(outcome.Done, 2, 10);
        Assert.Equal(("Stopped before finishing.", outcome.Done), (outcome.Problem, seen.Counts[^1]));
        Assert.Equal(all.Skip(outcome.Done), (await bus.Peek(Capture, Shelf.DeadLetters, 0, 100, default)).Select(m => m.Sequence));
    }

    [Fact]
    public async Task RabbitMQ_resends_slowly_and_stops()
    {
        var server = new FakeRabbit().WithFailures(0);
        for (var i = 1; i <= 30; i++) server.Line.Queues["billing.failed"].Add(FakeLine.Dead(i, "billing"));
        var bus = server.Bus();
        var failed = (await bus.ListEntities(null, default)).Single(e => e is { Name: "billing.failed", Kind: EntityKind.Queue });
        var keys = (await bus.Peek(failed, Shelf.DeadLetters, 0, 100, default)).Select(m => m.Key).ToList();
        using var stop = new CancellationTokenSource(700);
        var outcome = await bus.Resend(failed, Shelf.DeadLetters, keys, ResendOptions.Default with { PerSecond = 10 }, new Seen(), stop.Token);
        Assert.InRange(outcome.Done, 2, 10);
        Assert.Equal(("Stopped.", 0, 30 - outcome.Done), (outcome.Problem, outcome.Unsure, server.Line.Queues["billing.failed"].Count));
    }
}

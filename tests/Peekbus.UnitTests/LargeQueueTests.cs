using Peekbus.Features.Bus;
using Peekbus.Features.Messages;

namespace Peekbus.UnitTests;

public class LargeQueueTests
{
    private sealed class LargeBus(long[] sequences) : IBus
    {
        public int Reads { get; private set; }
        public TaskCompletionSource? Gate { get; init; }
        public Task Check(CancellationToken cancel) => Task.CompletedTask;
        public Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel) => Task.FromResult(entity);
        public Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel) => throw new NotSupportedException();
        public async Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel)
        {
            if (Gate is not null && count > IBus.QuickRead) await Gate.Task.WaitAsync(cancel);
            return Read(fromSequence, count);
        }
        public async Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long beforeSequence, int count, CancellationToken cancel)
        {
            if (Gate is not null && count > IBus.QuickRead) await Gate.Task.WaitAsync(cancel);
            return await new BackwardReader((from, most, _) => Task.FromResult(Read(from, most))).Read(beforeSequence, count, cancel);
        }
        private IReadOnlyList<BusMessage> Read(long from, int count)
        {
            Reads++;
            var start = Array.BinarySearch(sequences, from);
            return [.. sequences.Skip(start < 0 ? ~start : start).Take(count).Select(s => new BusMessage { Sequence = s, Enqueued = default, Body = "{}"u8.ToArray(), DeadLetterReason = s % 5 == 0 ? "Late" : "Broken" })];
        }
        public Task<BatchOutcome> Resend(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException();
        public Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException();
        public Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException();
        public Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel) => throw new NotSupportedException();
        public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static long[] Shape(string shape)
    {
        var random = new Random(7);
        return shape switch
        {
            "dense" => [.. Enumerable.Range(1, 6_000).Select(i => (long)i)],
            "sparse" => [.. Enumerable.Range(1, 6_000).Select(i => 5_000_000L + i * 997L)],
            "clustered" => [.. Enumerable.Range(0, 6_000).Select(i => i / 1_500 * 40_000_000L + i + 1)],
            "random" => [.. Enumerable.Range(0, 6_000).Select(_ => random.NextInt64(1, 1L << 40)).Distinct().Order()],
            "single" => [123_456_789L],
            _ => [],
        };
    }

    private static (MessagesViewModel, BusEntity) Open(LargeBus bus, long count)
    {
        var messages = new MessagesViewModel();
        messages.Attach(bus);
        return (messages, new BusEntity(EntityKind.Queue, "orders") { DeadLetters = count });
    }

    [Theory, InlineData("dense"), InlineData("sparse"), InlineData("clustered"), InlineData("random"), InlineData("single"), InlineData("empty")]
    public async Task Reading_back_from_the_end_finds_every_message_once(string shape)
    {
        var all = Shape(shape);
        var bus = new LargeBus(all);
        var queue = new BusEntity(EntityKind.Queue, "orders");
        var found = new List<long>();
        var before = long.MaxValue;
        var first = await bus.PeekBack(queue, Shelf.DeadLetters, before, 50, default);
        Assert.InRange(bus.Reads, 1, 400);
        Assert.Equal(all.TakeLast(first!.Count), first.Select(m => m.Sequence));
        for (var page = first; page!.Count > 0; page = await bus.PeekBack(queue, Shelf.DeadLetters, before, 250, default))
        {
            found.InsertRange(0, page.Select(m => m.Sequence));
            before = page[0].Sequence;
        }
        Assert.Equal(all, found);
    }

    [Theory, InlineData("dense"), InlineData("sparse"), InlineData("random")]
    public async Task Opening_again_goes_straight_to_the_end(string shape)
    {
        var all = Shape(shape);
        var shown = all[..^20];
        var reads = 0;
        var reader = new BackwardReader((from, most, _) =>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<BusMessage>>([.. shown.Where(s => s >= from).Take(most).Select(s => new BusMessage { Sequence = s, Enqueued = default, Body = default })]);
        });
        await reader.Read(long.MaxValue, 50, default);
        shown = all;
        reads = 0;
        var newest = await reader.Read(long.MaxValue, 50, default);
        Assert.Equal(all.TakeLast(newest!.Count), newest.Select(m => m.Sequence));
        Assert.True(newest.Count >= 50);
        if (shape == "dense") Assert.Equal(1, reads);
        shown = all[..^200];
        newest = await reader.Read(long.MaxValue, 50, default);
        Assert.Equal(shown.TakeLast(newest!.Count), newest.Select(m => m.Sequence));
    }

    [Fact]
    public async Task Partitioned_queues_are_read_from_the_start()
    {
        long[] all = [.. Enumerable.Range(0, 3).SelectMany(p => Enumerable.Range(1, 400).Select(i => ((long)p + 1 << 48) + i))];
        var (messages, queue) = Open(new LargeBus(all), all.Length);
        await messages.Open(queue, Shelf.DeadLetters, MessageFilter.None);
        Assert.True(await messages.Whole);
        Assert.Equal(all.Reverse(), messages.Rows.Select(r => r.Message.Sequence));
    }

    [Fact]
    public async Task The_newest_messages_show_first_and_the_rest_arrives_below_them()
    {
        var gate = new TaskCompletionSource();
        var (messages, queue) = Open(new LargeBus(Shape("dense")) { Gate = gate }, 6_000);
        Assert.True(await messages.Open(queue, Shelf.DeadLetters, MessageFilter.None));
        Assert.InRange(messages.Rows.Count, 50, 100);
        Assert.Equal(6_000, messages.Rows[0].Message.Sequence);
        Assert.True(messages.IsLoadingRest);
        Assert.False(messages.CanLoadMore);
        var chosen = messages.Selected = messages.Rows[7];
        chosen.IsChecked = true;
        var rows = messages.Rows;
        gate.SetResult();
        Assert.True(await messages.Whole);
        Assert.Same(rows, messages.Rows);
        Assert.Same(chosen, messages.Selected);
        Assert.Equal(1, messages.CheckedCount);
        Assert.Equal(Shape("dense").Reverse(), messages.Rows.Select(r => r.Message.Sequence));
        Assert.Equal(6_000, messages.Chips.Sum(c => c.Count));
        Assert.False(messages.HasMore);
        Assert.False(messages.IsLoading);
    }

    [Fact]
    public async Task Stopping_keeps_what_is_loaded_and_load_more_carries_on()
    {
        var gate = new TaskCompletionSource();
        var (messages, queue) = Open(new LargeBus(Shape("sparse")) { Gate = gate }, 6_000);
        await messages.Open(queue, Shelf.DeadLetters, MessageFilter.None);
        messages.StopLoadingCommand.Execute(null);
        Assert.False(await messages.Whole);
        Assert.InRange(messages.Rows.Count, 50, 100);
        Assert.True(messages.CanLoadMore);
        gate.SetResult();
        await messages.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(Shape("sparse").Reverse(), messages.Rows.Select(r => r.Message.Sequence));
    }

    [Fact]
    public async Task A_filter_applies_to_messages_that_arrive_later()
    {
        var gate = new TaskCompletionSource();
        var (messages, queue) = Open(new LargeBus(Shape("dense")) { Gate = gate }, 6_000);
        await messages.Open(queue, Shelf.DeadLetters, new MessageFilter("Late", ""));
        Assert.InRange(messages.Rows.Count, 10, 20);
        gate.SetResult();
        await messages.Whole;
        Assert.Equal(1_200, messages.Rows.Count);
        Assert.Equal("Late", messages.ActiveError);
    }

    [Fact]
    public async Task Oldest_first_starts_at_the_other_end()
    {
        var gate = new TaskCompletionSource();
        var (messages, queue) = Open(new LargeBus(Shape("dense")) { Gate = gate }, 6_000);
        await messages.Open(queue, Shelf.DeadLetters, MessageFilter.None);
        await messages.ToggleSortCommand.ExecuteAsync(null);
        Assert.Equal(1, messages.Rows[0].Message.Sequence);
        Assert.InRange(messages.Rows.Count, 50, 100);
        gate.SetResult();
        await messages.Whole;
        Assert.Equal(Shape("dense"), messages.Rows.Select(r => r.Message.Sequence));
    }

    [Fact]
    public async Task Counts_that_are_too_low_do_not_hide_messages()
    {
        var (messages, queue) = Open(new LargeBus(Shape("dense")), 3);
        await messages.Open(queue, Shelf.DeadLetters, MessageFilter.None);
        await messages.Whole;
        Assert.Equal(6_000, messages.Rows.Count);
    }
}

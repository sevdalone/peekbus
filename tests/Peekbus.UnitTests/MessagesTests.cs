using System.Text;
using Peekbus.Features.Bus;
using Peekbus.Features.Messages;
using Peekbus.Features.Plans;

namespace Peekbus.UnitTests;

public class MessagesTests
{
    private static readonly BusEntity Orders = new(EntityKind.Queue, "orders") { DeadLetters = 3 };
    private static readonly BusEntity Refunds = new(EntityKind.Queue, "refunds") { DeadLetters = 3 };

    internal sealed class ScriptedBus(Func<BusEntity, CancellationToken, Task<IReadOnlyList<BusMessage>>> peek) : IBus
    {
        public int Resends { get; private set; }
        public Task Check(CancellationToken cancel) => Task.CompletedTask;
        public Func<int>? Count { get; init; }
        public Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel) => Task.FromResult(Count is null ? entity : entity with { Active = Count(), DeadLetters = Count() });
        public Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel) => Task.FromResult<IReadOnlyList<BusEntity>>([Orders, Refunds]);
        public async Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel) => [.. (await peek(entity, cancel)).Where(m => m.Sequence >= fromSequence).Take(count)];
        public Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long beforeSequence, int count, CancellationToken cancel) => throw new NotSupportedException();
        public Task<BatchOutcome> Resend(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel)
        {
            Resends++;
            return Task.FromResult(new BatchOutcome(sequences.Count, 0, 0, ""));
        }
        public Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException();
        public Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException();
        public Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel) => throw new NotSupportedException();
        public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static IReadOnlyList<BusMessage> Three(params string[] errors) =>
        [.. Enumerable.Range(1, 3).Select(i => new BusMessage { Sequence = i, Enqueued = default, Body = Encoding.UTF8.GetBytes("{}"), DeadLetterReason = errors.Length == 0 ? "Broken" : errors[i - 1] })];

    private static MessagesViewModel On(IBus bus)
    {
        var messages = new MessagesViewModel();
        messages.Attach(bus);
        return messages;
    }

    [Fact]
    public async Task Another_entity_never_shows_the_previous_rows_or_ticks()
    {
        var refunds = new TaskCompletionSource<IReadOnlyList<BusMessage>>();
        var messages = On(new ScriptedBus((entity, _) => entity == Refunds ? refunds.Task : Task.FromResult(Three())));
        await messages.Open(Orders, Shelf.DeadLetters, MessageFilter.None);
        messages.CheckAll(true);
        var opening = messages.Open(Refunds, Shelf.DeadLetters, MessageFilter.None);
        Assert.Empty(messages.Rows);
        Assert.Empty(messages.Targets());
        refunds.SetResult(Three());
        Assert.True(await opening);
        Assert.Equal(0, messages.CheckedCount);
    }

    [Fact]
    public async Task Finished_messages_leave_the_list_without_waiting_for_a_reload()
    {
        var messages = On(new ScriptedBus((_, _) => Task.FromResult(Three("Late", "Broken", "Late"))));
        await messages.Open(Orders, Shelf.DeadLetters, new MessageFilter("Broken", ""));
        messages.CheckAll(true);
        messages.RemoveRows([.. messages.Targets()]);
        Assert.Equal([3L, 1L], messages.Rows.Select(r => r.Message.Sequence));
        Assert.Equal(0, messages.CheckedCount);
        Assert.Equal("", messages.ActiveError);
    }

    [Fact]
    public async Task A_failed_read_leaves_nothing_to_act_on()
    {
        var messages = On(new ScriptedBus((entity, _) => entity == Refunds ? throw new TimeoutException() : Task.FromResult(Three())));
        await messages.Open(Orders, Shelf.DeadLetters, MessageFilter.None);
        Assert.False(await messages.Open(Refunds, Shelf.DeadLetters, MessageFilter.None));
        Assert.NotEqual("", messages.Problem);
        Assert.Empty(messages.Targets());
    }

    [Fact]
    public async Task Edits_survive_leaving_and_coming_back_and_stay_with_their_entity()
    {
        var messages = On(new ScriptedBus((_, _) => Task.FromResult(Three())));
        await messages.Open(Orders, Shelf.DeadLetters, MessageFilter.None);
        messages.Edit(2, "fixed");
        await messages.Open(Refunds, Shelf.DeadLetters, MessageFilter.None);
        Assert.Empty(messages.Edits);
        await messages.Open(Orders, Shelf.DeadLetters, MessageFilter.None);
        Assert.Equal("fixed", messages.Edits[2].Body);
        Assert.True(messages.Rows.Single(r => r.Message.Sequence == 2).IsEdited);
    }

    [Fact]
    public async Task An_error_chip_matches_only_that_error()
    {
        var messages = On(new ScriptedBus((_, _) => Task.FromResult(Three("Timeout", "SqlTimeout", "Timeout"))));
        await messages.Open(Orders, Shelf.DeadLetters, MessageFilter.None);
        messages.ToggleChipCommand.Execute(messages.Chips.Single(c => c.Error == "Timeout"));
        Assert.Equal(2, messages.Rows.Count);
        await messages.Open(Orders, Shelf.DeadLetters, new MessageFilter("time", ""));
        Assert.Equal(3, messages.Rows.Count);
    }

    [Fact]
    public async Task Unlocking_never_also_runs_the_action()
    {
        var bus = new ScriptedBus((_, _) => Task.FromResult(Three()));
        var plan = new PlanViewModel("shop", ActionPlan.Resend(Orders, 1, []), [1], [], bus, new WriteLock(TimeProvider.System));
        await plan.RunCommand.ExecuteAsync(null);
        Assert.False(plan.IsLocked);
        await plan.RunCommand.ExecuteAsync(null);
        Assert.Equal(0, bus.Resends);
        await Task.Delay(450, TestContext.Current.CancellationToken);
        await plan.RunCommand.ExecuteAsync(null);
        Assert.Equal(1, bus.Resends);
        Assert.True(plan.IsDone);
    }

    [Fact]
    public void Breaking_the_json_is_noticed()
    {
        Assert.True(new Edit(1, "{\"a\":1}", "{\"a\":}").IsBroken);
        Assert.False(new Edit(1, "plain", "other").IsBroken);
    }
}

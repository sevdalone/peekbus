using Peekbus.Features.Bus;
using Peekbus.Features.Messages;

namespace Peekbus.UnitTests;

public class LiveTests
{
    private readonly List<BusMessage> _held = [];
    private Func<Task> _before = () => Task.CompletedTask;
    private int _reads;

    private static BusMessage Message(long sequence, string error = "") =>
        new() { Sequence = sequence, Enqueued = default, Body = "{}"u8.ToArray(), Subject = $"s{sequence % 2}", DeadLetterReason = error };

    private void Hold(params long[] sequences)
    {
        _held.AddRange(sequences.Select(s => Message(s, "Late")));
        _held.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
    }

    private async Task<MessagesViewModel> Open(Shelf shelf, bool isPartitioned = false)
    {
        var bus = new MessagesTests.ScriptedBus(async (_, _) =>
        {
            _reads++;
            await _before();
            return _held.ToList();
        }) { Count = () => _held.Count };
        var messages = new MessagesViewModel();
        messages.Attach(bus);
        await messages.Open(new BusEntity(EntityKind.Queue, "orders") { Active = _held.Count, DeadLetters = _held.Count, IsPartitioned = isPartitioned }, shelf, MessageFilter.None);
        await messages.Whole;
        messages.ToggleLive();
        return messages;
    }

    private static long[] Shown(MessagesViewModel messages) => [.. messages.Rows.Select(r => r.Message.Sequence)];

    private static async Task Count(MessagesViewModel messages)
    {
        for (var i = 0; i < 5; i++) await messages.CatchUp();
    }

    [Fact]
    public async Task New_messages_go_on_top_and_nothing_else_moves()
    {
        Hold(1, 2);
        var messages = await Open(Shelf.Active);
        var (first, selected) = (messages.Rows[0], messages.Selected);
        messages.Rows[1].IsChecked = true;
        Hold(3, 4);
        await messages.CatchUp();
        await messages.CatchUp();
        Assert.Equal([4, 3, 2, 1], Shown(messages));
        Assert.Same(first, messages.Rows[2]);
        Assert.Same(selected, messages.Selected);
        Assert.Equal(1, messages.CheckedCount);
    }

    [Fact]
    public async Task Oldest_first_puts_new_messages_at_the_end()
    {
        Hold(1, 2);
        var messages = await Open(Shelf.Active);
        messages.ToggleSortCommand.Execute(null);
        Hold(3);
        await messages.CatchUp();
        Assert.Equal([1, 2, 3], Shown(messages));
    }

    [Fact]
    public async Task An_empty_queue_fills_by_itself()
    {
        var messages = await Open(Shelf.Active);
        Assert.True(messages.IsEmpty);
        Assert.Equal("New messages show up here as they arrive.", messages.EmptyText);
        Hold(7);
        await messages.CatchUp();
        Assert.False(messages.IsEmpty);
        Assert.Equal(7, messages.Selected!.Message.Sequence);
    }

    [Fact]
    public async Task A_dead_letter_with_an_old_number_lands_in_its_place()
    {
        Hold(1, 5, 9);
        var messages = await Open(Shelf.DeadLetters);
        Hold(3, 7, 12);
        await Count(messages);
        Assert.Equal([12, 9, 7, 5, 3, 1], Shown(messages));
        Assert.Equal([12, 7, 3], messages.Rows.Where(r => r.IsNew).Select(r => r.Message.Sequence));
        messages.Selected = messages.Rows[0];
        Assert.False(messages.Rows[0].IsNew);
        Assert.Equal(6, messages.Chips.Single().Count);
    }

    [Fact]
    public async Task Dead_letters_are_only_read_again_when_their_count_changes()
    {
        Hold(1, 2);
        var messages = await Open(Shelf.DeadLetters);
        var before = _reads;
        await Count(messages);
        await Count(messages);
        Assert.Equal(before, _reads);
    }

    [Fact]
    public async Task The_search_and_group_also_apply_to_arrivals()
    {
        Hold(1, 2);
        var messages = await Open(Shelf.Active);
        await messages.GroupBy(new MessageField(FieldSource.Detail, "subject"));
        messages.ToggleChipCommand.Execute(messages.Chips.Single(c => c.Error == "s1"));
        Hold(3, 4);
        await messages.CatchUp();
        Assert.Equal([3, 1], Shown(messages));
        Assert.Equal(2, messages.HiddenCount);
    }

    [Fact]
    public async Task Rows_removed_during_a_read_do_not_come_back()
    {
        Hold(1, 2);
        var messages = await Open(Shelf.DeadLetters);
        Hold(3);
        var gate = new TaskCompletionSource();
        _before = () => gate.Task;
        var reading = messages.CatchUp();
        messages.RemoveRows([1, 2]);
        gate.SetResult();
        await reading;
        Assert.Empty(messages.Rows);
        _held.RemoveAll(m => m.Sequence < 3);
        await Count(messages);
        Assert.Equal([3], Shown(messages));
    }

    [Fact]
    public async Task Three_failures_in_a_row_stop_it_and_say_so()
    {
        Hold(1);
        var messages = await Open(Shelf.Active);
        _before = () => throw new TimeoutException();
        await messages.CatchUp();
        await messages.CatchUp();
        Assert.True(messages.IsLive);
        Assert.Equal("", messages.Problem);
        await messages.CatchUp();
        Assert.False(messages.IsLive);
        Assert.StartsWith("Live stopped.", messages.Problem);
        Assert.Single(messages.Rows);
    }

    [Fact]
    public async Task Partitioned_queues_have_no_live()
    {
        Hold(1);
        Assert.False((await Open(Shelf.Active, true)).IsLive);
        _held.Clear();
        Hold((1L << 48) + 5);
        var messages = await Open(Shelf.Active);
        Assert.False(messages.MayFollow);
        Assert.False(messages.IsLive);
    }
}

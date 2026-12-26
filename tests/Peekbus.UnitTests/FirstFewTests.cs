using Peekbus.Features.Bus;
using Peekbus.Features.Plans;

namespace Peekbus.UnitTests;

public sealed class FirstFewTests
{
    private static readonly BusEntity Capture = new(EntityKind.Queue, "payment-capture") { DeadLetters = 41 };
    private readonly SampleBus _bus = new(TimeProvider.System);
    private readonly WriteLock _lock = new(TimeProvider.System);

    private async Task<PlanViewModel> Paused(bool keepsIds = false, BusEntity? arrival = null)
    {
        var dead = await _bus.Peek(Capture, Shelf.DeadLetters, 0, 100, default);
        _lock.Open();
        var plan = new PlanViewModel("shop", ActionPlan.Resend(Capture, dead.Count, []), [.. dead.Select(m => m.Sequence)], [], _bus, _lock)
        {
            StartsWithFew = true, KeepIds = keepsIds, Arrival = arrival ?? Capture, LooksEvery = TimeSpan.FromMilliseconds(30), IdOf = key => dead.Single(m => m.Sequence == key).MessageId,
        };
        _ = plan.RunCommand.ExecuteAsync(null);
        await Until(() => plan.IsPaused && !plan.FewText.StartsWith("Looking"));
        return plan;
    }

    private static async Task Until(Func<bool> ready)
    {
        for (var i = 0; i < 300 && !ready(); i++) await Task.Delay(20);
        Assert.True(ready());
    }

    private async Task<int> Dead() => (await _bus.Peek(Capture, Shelf.DeadLetters, 0, 100, default)).Count;

    [Theory, InlineData(true), InlineData(false)]
    public async Task Five_go_out_and_the_rest_waits_for_you(bool keepsIds)
    {
        var plan = await Paused(keepsIds);
        Assert.Equal((36, "5 of 5 are still waiting in payment-capture. None came back so far.", "Resend the other 36"), (await Dead(), plan.FewText, plan.ContinueLabel));
        Assert.False(plan.IsMoving || plan.IsReviewing);
        plan.ContinueCommand.Execute(null);
        await Until(() => plan.IsDone);
        Assert.Equal((0, "41 messages resent", true, 41), (await Dead(), plan.Title, plan.IsClean, plan.DoneCount));
    }

    [Fact]
    public async Task Stopping_leaves_the_rest()
    {
        var plan = await Paused();
        plan.StopCommand.Execute(null);
        await Until(() => plan.IsDone);
        Assert.Equal((36, "5 messages resent", "Stopped after the first 5. The rest are still in dead letters."), (await Dead(), plan.Title, plan.ResultText));
    }

    [Fact]
    public async Task It_says_when_they_are_gone()
    {
        var plan = await Paused();
        await _bus.Purge(Capture, Shelf.Active, new Progress<int>(), default);
        await Until(() => plan.FewAreFine);
        Assert.Contains("none came back", plan.FewText);
        plan.StopCommand.Execute(null);
    }

    [Fact]
    public async Task Going_on_needs_an_open_lock()
    {
        var plan = await Paused();
        _lock.Close();
        plan.LockChanged();
        Assert.Equal("Unlock for 10 minutes", plan.ContinueLabel);
        plan.ContinueCommand.Execute(null);
        Assert.True(plan.IsPaused && _lock.IsOpen);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        plan.ContinueCommand.Execute(null);
        await Until(() => plan.IsDone);
        Assert.Equal(0, await Dead());
    }

    [Fact]
    public async Task Without_a_place_to_look_you_check_yourself()
    {
        var few = new FirstFew(_bus, null, ["a"]);
        await few.Prepare(default);
        await few.Look(default);
        Assert.Equal((true, false, true), (few.IsOver, few.IsFine, few.Text.StartsWith("Peekbus can’t follow")));
        Assert.True(new FirstFew(_bus, Capture, ["", "a"]).IsOver);
    }

    [Fact]
    public async Task Newer_messages_do_not_hide_the_ones_still_waiting()
    {
        var plan = await Paused();
        await _bus.SendAll(Capture, [.. Enumerable.Range(0, 600).Select(i => new Outgoing("{}"u8.ToArray()))], false, new Progress<int>(), default);
        Assert.True((await _bus.Peek(Capture, Shelf.Active, 0, 5_000, default)).Count > 600);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.StartsWith("5 of 5 are still waiting", plan.FewText);
        plan.StopCommand.Execute(null);
    }

    [Fact]
    public void It_looks_where_the_messages_end_up()
    {
        var to = new BusEntity(EntityKind.Queue, "to");
        var source = new BusEntity(EntityKind.Queue, "from") { ForwardsTo = "TO" };
        var sub = new BusEntity(EntityKind.Subscription, "sub", "topic");
        var topic = new BusEntity(EntityKind.Topic, "topic");
        BusEntity? Of(BusEntity entity, BusEntity? target = null) => (ActionPlan.Resend(entity, 20, []) with { Target = target }).Arrival([to, source, sub, topic]);
        Assert.Equal<IEnumerable<BusEntity?>>([to, sub, to, null, null, null], new[] { Of(source), Of(sub), Of(sub, to), Of(to, topic), Of(to with { IsPartitioned = true }), Of(source with { ForwardsTo = "gone" }) });
    }
}

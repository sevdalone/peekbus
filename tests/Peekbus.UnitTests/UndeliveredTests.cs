using Peekbus.Features.Bus;
using Peekbus.Features.Plans;

namespace Peekbus.UnitTests;

public sealed class UndeliveredTests
{
    private static readonly BusEntity Work = new(EntityKind.Queue, "work") { NotDelivered = 2 };
    private static readonly BusEntity Result = new(EntityKind.Queue, "Result");
    private static readonly BusEntity Other = new(EntityKind.Queue, "other");
    private static readonly IReadOnlyList<BusEntity> All = [Work, Result, Other];

    private static IReadOnlyList<BusMessage> Going(params string[] places) => [.. places.Select((p, i) => new BusMessage { Sequence = i, Enqueued = default, Body = default, GoingTo = p })];

    [Fact]
    public void They_go_where_they_were_going()
    {
        var plan = ActionPlan.ResendUndelivered(Work, Going("result", "RESULT"), null, All);
        Assert.Equal((Result, true, "", ""), (plan.Target, plan.IsWhereTheyWereGoing, plan.HoldReason, plan.Caution));
        Assert.False(ActionPlan.Purge(Work, Shelf.NotDelivered).MayKeepCopy);
    }

    [Theory]
    [InlineData("result and other", "result", "other"), InlineData("isn’t here any more", "gone", "gone"), InlineData("can’t tell", "", "")]
    [InlineData("can’t tell", "result", "")]
    public void Without_one_known_destination_nothing_runs_until_you_choose(string reason, params string[] places)
    {
        var plan = ActionPlan.ResendUndelivered(Work, Going(places), null, All);
        Assert.Null(plan.Target);
        Assert.Contains(reason, plan.HoldReason);
        var chosen = ActionPlan.ResendUndelivered(Work, Going(places), Other, All);
        Assert.Equal((Other, "", false), (chosen.Target, chosen.HoldReason, chosen.IsWhereTheyWereGoing));
        Assert.Contains("written for", chosen.Caution);
    }

    [Theory]
    [InlineData("BR0012Messaging entity 'shop:Queue:to' is currently disabled for Send operations. TrackingId:5efe-1_B7, SystemTracker:x, Timestamp:2026", "Messaging entity 'shop:Queue:to' is currently disabled for Send operations")]
    [InlineData("Maximum transfer hop count is exceeded.", "Maximum transfer hop count is exceeded."), InlineData("BROKEN thing TrackingId:1", "BROKEN thing")]
    public void Errors_group_without_their_tracking_id(string reason, string label) =>
        Assert.Equal(label, new BusMessage { Sequence = 1, Enqueued = default, Body = default, DeadLetterReason = reason }.Error);
}

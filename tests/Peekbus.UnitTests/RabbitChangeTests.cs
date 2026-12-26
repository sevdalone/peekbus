using System.Text;
using System.Text.Json.Nodes;
using Peekbus.Features.Bus;
using Peekbus.Features.Plans;
using Peekbus.Features.Rabbit;

namespace Peekbus.UnitTests;

public sealed class RabbitChangeTests
{
    private static readonly IProgress<int> Quiet = new Progress<int>();

    private static async Task<(RabbitBus Bus, BusEntity Failed, IReadOnlyList<BusMessage> Shown)> Open(FakeRabbit server)
    {
        var bus = server.Bus();
        var failed = (await bus.ListEntities(null, default)).Single(e => e.Name == "billing.failed" && e.Kind == EntityKind.Queue);
        return (bus, failed, await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default));
    }

    [Fact]
    public async Task Resent_messages_leave_the_broker_notes_behind()
    {
        var server = new FakeRabbit().WithFailures();
        server.Line.Queues["billing.failed"][0].Properties.Headers!["CC"] = new List<object?> { "stock"u8.ToArray() };
        var (bus, failed, shown) = await Open(server);
        Assert.Equal(new BatchOutcome(2, 0, 0, ""), await bus.Resend(failed, Shelf.DeadLetters, [shown[0].Key, shown[3].Key], new ResendOptions(false, new Dictionary<long, string> { [shown[0].Key] = "fixed" }), Quiet, default));
        var back = Assert.Single(server.Line.Queues["billing"]);
        Assert.Equal(("fixed", "order-1", true), (Encoding.UTF8.GetString(back.Body), back.Properties.MessageId, back.Properties.Persistent));
        Assert.Equal(["tenant"], back.Properties.Headers!.Keys);
        Assert.False(back.Properties.IsUserIdPresent());
        Assert.Equal("order-4", Assert.Single(server.Line.Queues["stock"]).Properties.MessageId);
        Assert.Equal(7, server.Line.Queues["billing.failed"].Count);
    }

    [Fact]
    public async Task A_message_is_recognised_after_the_queue_moved_on()
    {
        var server = new FakeRabbit().WithFailures();
        var (bus, failed, shown) = await Open(server);
        server.Line.Queues["billing.failed"].RemoveRange(0, 3);
        server.Line.Queues["billing.failed"].Reverse();
        Assert.Equal(new BatchOutcome(1, 1, 0, ""), await bus.Delete(failed, Shelf.DeadLetters, [shown[1].Key, shown[5].Key], Quiet, default));
        Assert.DoesNotContain(server.Line.Queues["billing.failed"], m => m.Properties.MessageId == "order-6");
        Assert.Equal(5, server.Line.Queues["billing.failed"].Count);
    }

    [Fact]
    public async Task Identical_messages_are_counted_one_by_one()
    {
        var server = new FakeRabbit().WithFailures(0);
        for (var i = 0; i < 3; i++) server.Line.Queues["billing.failed"].Add(FakeLine.Dead(1, "billing"));
        var (bus, failed, shown) = await Open(server);
        Assert.Equal(3, shown.Select(m => m.Key).Distinct().Count());
        Assert.Equal(new BatchOutcome(1, 0, 0, ""), await bus.Delete(failed, Shelf.DeadLetters, [shown[1].Key], Quiet, default));
        Assert.Equal(2, server.Line.Queues["billing.failed"].Count);
    }

    [Fact]
    public async Task Large_messages_that_look_alike_are_left_alone()
    {
        var server = new FakeRabbit().WithFailures(0);
        byte[] Large(char end) => Encoding.UTF8.GetBytes(new string('x', 40_000) + end);
        server.Line.Queues["billing.failed"].AddRange([FakeLine.Dead(1, "billing", Large('a')), FakeLine.Dead(1, "billing", Large('b')), FakeLine.Dead(2, "billing", Large('c'))]);
        var (bus, failed, shown) = await Open(server);
        var outcome = await bus.Delete(failed, Shelf.DeadLetters, [.. shown.Select(m => m.Key)], Quiet, default);
        Assert.Equal((1, 0), (outcome.Done, outcome.NotFound));
        Assert.Contains("2 messages over 32 KB can’t be told apart", outcome.Problem);
        Assert.Equal(2, server.Line.Queues["billing.failed"].Count);
    }

    [Fact]
    public async Task Nothing_is_removed_before_its_copy_is_safe()
    {
        var server = new FakeRabbit().WithFailures(120);
        server.Line.Queues["retired"] = [];
        var (bus, failed, shown) = await Open(server);
        server.Line.BreaksAfter = 60;
        var outcome = await bus.Resend(failed, Shelf.DeadLetters, [.. shown.Select(m => m.Key)], ResendOptions.Default, Quiet, default);
        Assert.Equal(50, outcome.Done);
        Assert.Contains("may not have finished the last 50 messages", outcome.Problem);
        Assert.Equal(70, server.Line.Queues["billing.failed"].Count);
        server.Line.BreaksAfter = int.MaxValue;
        server.Line.Full.Add("billing");
        server.Line.Queues.Remove("stock");
        var stuck = await bus.Resend(failed, Shelf.DeadLetters, [.. (await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default)).Select(m => m.Key)], ResendOptions.Default, Quiet, default);
        Assert.Equal((0, 70), (stuck.Done, server.Line.Queues["billing.failed"].Count));
        Assert.Contains("found no queue", stuck.Problem);
        Assert.Contains("refused", stuck.Problem);
    }

    [Fact]
    public async Task Changes_need_the_unlock_and_a_way_in()
    {
        var server = new FakeRabbit().WithFailures();
        var (bus, failed, shown) = await Open(server);
        var guarded = new GuardedBus(bus, new WriteLock(TimeProvider.System));
        await Assert.ThrowsAsync<NamespaceIsReadOnlyException>(() => guarded.Delete(failed, Shelf.DeadLetters, [shown[0].Key], Quiet, default));
        await Assert.ThrowsAsync<NamespaceIsReadOnlyException>(() => guarded.Purge(failed, Shelf.DeadLetters, Quiet, default));
        server.Line.IsReachable = false;
        Assert.Contains("Can’t reach", (await Assert.ThrowsAsync<RabbitUnreachable>(() => bus.Delete(failed, Shelf.DeadLetters, [shown[0].Key], Quiet, default))).Message);
        Assert.Equal(9, (await bus.Purge(failed, Shelf.DeadLetters, Quiet, default)).Done);
        await Assert.ThrowsAsync<NotSupportedException>(() => bus.Resend(failed with { ReadCost = ReadCost.UsesDelivery }, Shelf.DeadLetters, [1], ResendOptions.Default, Quiet, default));
    }

    [Fact]
    public async Task The_review_says_where_each_message_goes()
    {
        var (bus, failed, shown) = await Open(new FakeRabbit().WithFailures());
        var all = await bus.ListEntities(null, default);
        var plan = ActionPlan.SendBack(failed, shown, all);
        Assert.Equal((8, "billing and stock", false), (plan.Count, plan.Destination, plan.CanKeepIds));
        Assert.Equal(["billing.failed", "billing", "stock", "1 message can’t go back"], plan.Steps.Select(s => s.Title));
        Assert.Contains("can’t get the other message here", plan.Caution);
        Assert.Equal(8, ActionPlan.MayGoBack(shown, all).Count);
    }

    [Fact]
    public async Task A_new_message_keeps_its_types_and_says_when_nobody_takes_it()
    {
        var server = new FakeRabbit();
        var bus = server.Bus();
        var orders = new BusEntity(EntityKind.Topic, "orders") { Broker = Broker.RabbitMq, QueueType = "topic" };
        var message = new Outgoing("{}"u8.ToArray()) { RoutingKey = "order.placed", Subject = "OrderPlaced", Properties = new Dictionary<string, object> { ["n"] = 4L, ["yes"] = true, ["half"] = 1.5 }, Carried = new Dictionary<string, string> { ["priority"] = "3" } };
        Assert.Equal(new SendOutcome(1, [], "").Sent, (await bus.Send(orders, message, [null], Quiet, default)).Sent);
        var (exchange, sent) = Assert.Single(server.Sent);
        Assert.Equal(("orders", "order.placed", "{}"), (exchange, (string)sent["routing_key"]!, Encoding.UTF8.GetString(Convert.FromBase64String((string)sent["payload"]!))));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"n":4,"yes":true,"half":1.5}"""), sent["properties"]!["headers"]));
        Assert.Equal((2, 3, 32), ((int)sent["properties"]!["delivery_mode"]!, (int)sent["properties"]!["priority"]!, ((string)sent["properties"]!["message_id"]!).Length));
        server.Drops = true;
        var lost = await bus.Send(orders, message, [null], Quiet, default);
        Assert.Equal(0, lost.Done);
        Assert.Contains("No queue takes", lost.Problem);
    }

    [Theory]
    [InlineData("topic", "order.*", "order.placed", true)]
    [InlineData("topic", "order.*", "order.placed.eu", false)]
    [InlineData("topic", "order.#", "order", true)]
    [InlineData("topic", "#.eu", "order.placed.eu", true)]
    [InlineData("topic", "#", "", true)]
    [InlineData("topic", "*.*", "order", false)]
    [InlineData("topic", "#.a.#", "b.a.a.c", true)]
    [InlineData("direct", "billing", "billing", true)]
    [InlineData("direct", "billing", "stock", false)]
    [InlineData("fanout", "", "anything", true)]
    [InlineData("headers", "", "anything", null)]
    public void Routes_are_worked_out_before_sending(string type, string binding, string key, bool? takes) =>
        Assert.Equal(takes, RabbitRoutes.Takes(type, new BusEntity(EntityKind.Subscription, "billing", "orders") { BindingKey = binding }, key));

    [Theory]
    [InlineData("", true, null)]
    [InlineData("rabbit.example", true, "amqps://rabbit.example:5671")]
    [InlineData("rabbit.example:5999", false, "amqp://rabbit.example:5999")]
    [InlineData("amqps://rabbit.example/", false, "amqps://rabbit.example:5671")]
    [InlineData("amqp://[::1]", false, "amqp://[::1]:5672")]
    public void Messages_addresses_are_completed(string typed, bool isEncrypted, string? expected) => Assert.Equal(expected, AmqpPlace.Parse(typed, isEncrypted)?.ToString());

    [Theory, InlineData("https://rabbit.example"), InlineData("amqp://shop:secret@rabbit.example")]
    public void Wrong_messages_addresses_are_refused(string typed) => Assert.DoesNotContain("secret", Assert.Throws<FormatException>(() => AmqpPlace.Parse(typed, true)).Message);
}

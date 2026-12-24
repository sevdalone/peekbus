using Peekbus.Features.Bus;
using Peekbus.Features.Commands;
using Peekbus.Features.Flow;
using Peekbus.Features.Rabbit;

namespace Peekbus.UnitTests;

public class RabbitTests
{
    private static readonly CancellationToken Never = CancellationToken.None;
    private static async Task<IReadOnlyList<BusEntity>> List(FakeRabbit server) => await server.Bus().ListEntities(null, Never);
    private static BusEntity Queue(IReadOnlyList<BusEntity> entities, string name) => entities.Single(e => e.Kind == EntityKind.Queue && e.Name == name);

    [Fact]
    public async Task Listing_reads_no_message()
    {
        var server = new FakeRabbit();
        var entities = await List(server);
        Assert.Empty(server.Reads);
        Assert.Equal(6, entities.Count(e => e.Kind == EntityKind.Queue));
        Assert.Equal(["everything", "failed", "orders", "unused"], entities.Where(e => e.Kind == EntityKind.Topic).Select(e => e.Name).Order());
        Assert.Equal(entities.Count, entities.Select(e => e.Key).Distinct().Count());
    }

    [Fact]
    public async Task Dead_letter_queues_count_as_dead_letters()
    {
        var entities = await List(new FakeRabbit());
        Assert.Equal((0, 9), (Queue(entities, "billing.failed").Active, Queue(entities, "billing.failed").DeadLetters));
        Assert.Equal(3, Queue(entities, "emails_error").DeadLetters);
        Assert.Equal((42, 0), (Queue(entities, "billing").Active, Queue(entities, "billing").DeadLetters));
        Assert.Equal("failed", Queue(entities, "billing").DeadLettersTo);
    }

    [Theory, InlineData("4.4.2", ReadCost.MarksRedelivered), InlineData("4.3.0", ReadCost.MarksRedelivered), InlineData("4.2.9", ReadCost.UsesDelivery), InlineData("3.13.7", ReadCost.UsesDelivery)]
    public async Task Reading_a_quorum_queue_is_guarded_where_it_costs_a_delivery(string version, ReadCost cost)
    {
        var entities = await List(new FakeRabbit(version));
        Assert.Equal(cost, Queue(entities, "billing").ReadCost);
        Assert.Equal(ReadCost.MarksRedelivered, Queue(entities, "stock").ReadCost);
        Assert.Equal(ReadCost.Unreadable, Queue(entities, "audit").ReadCost);
    }

    [Fact]
    public async Task The_lock_blocks_reads_that_can_remove_messages()
    {
        var server = new FakeRabbit("4.2.9");
        var gate = new WriteLock(TimeProvider.System);
        var bus = new GuardedBus(server.Bus(), gate);
        var billing = Queue(await bus.ListEntities(null, Never), "billing");
        await Assert.ThrowsAsync<NamespaceIsReadOnlyException>(() => bus.Peek(billing, Shelf.Active, 0, 10, Never));
        Assert.Empty(server.Reads);
    }

    [Fact]
    public async Task Pages_come_from_one_read()
    {
        var server = new FakeRabbit();
        var bus = server.Bus();
        var billing = Queue(await bus.ListEntities(null, Never), "billing");
        var first = await bus.Peek(billing, Shelf.Active, 0, 30, Never);
        var rest = await bus.Peek(billing, Shelf.Active, first[^1].Sequence + 1, 30, Never);
        var none = await bus.Peek(billing, Shelf.Active, rest[^1].Sequence + 1, 30, Never);
        Assert.Equal((30, 2, 0), (first.Count, rest.Count, none.Count));
        Assert.Equal(["billing"], server.Reads);
    }

    [Fact]
    public async Task Dead_letters_tell_why_and_where_from()
    {
        var bus = new FakeRabbit().Bus();
        var failed = Queue(await bus.ListEntities(null, Never), "billing.failed");
        var message = (await bus.Peek(failed, Shelf.DeadLetters, 0, 1, Never))[0];
        Assert.Equal(("Rejected by the app", "Came from billing", "order.placed", "order-1"), (message.DeadLetterReason, message.DeadLetterDescription, message.Subject, message.MessageId));
        Assert.Contains("\"orderId\":1001", message.Text);
        Assert.True(message.IsEditable);
        Assert.Equal("billing", message.Origin);
    }

    [Fact]
    public async Task Failures_say_what_to_do()
    {
        async Task<string> Fails(FakeRabbit server, string password = "right") => (await Assert.ThrowsAsync<RabbitException>(() => server.Bus(password).Check(Never))).Message;
        Assert.Contains("user name and password", await Fails(new FakeRabbit(), "wrong"));
        Assert.Contains("final address", await Fails(new FakeRabbit { MovesTo = "http://elsewhere.example/" }));
        Assert.Contains("isn’t RabbitMQ", await Fails(new FakeRabbit { Raw = "<html></html>" }));
        await new FakeRabbit().Bus().Check(Never);
    }

    [Theory]
    [InlineData("localhost:15672", "http://localhost:15672/")]
    [InlineData("rabbit.example", "https://rabbit.example/")]
    [InlineData("https://rabbit.example/manage/", "https://rabbit.example/manage/")]
    public void Addresses_are_completed(string typed, string expected) => Assert.Equal(expected, RabbitAddress.Parse(typed, "shop", "").Management.ToString());

    [Theory, InlineData("amqp://localhost"), InlineData("http://shop:secret@localhost:15672"), InlineData("ftp://localhost")]
    public void Wrong_addresses_are_refused_without_repeating_them(string typed) => Assert.DoesNotContain("secret", Assert.Throws<FormatException>(() => RabbitAddress.Parse(typed, "shop", "")).Message);

    [Theory, InlineData("http://rabbit.example:15672", true), InlineData("https://rabbit.example", false), InlineData("http://localhost:15672", false), InlineData("http://127.0.0.1:15672", false), InlineData("", false)]
    public void A_password_in_the_clear_is_noticed(string typed, bool warns) => Assert.Equal(warns, RabbitAddress.SendsPasswordInClear(typed));

    [Fact]
    public async Task The_map_follows_bindings()
    {
        var plan = FlowLayout.Arrange(await List(new FakeRabbit()), "", false, new(StringComparer.OrdinalIgnoreCase));
        FlowNode Node(string label, FlowColumn column) => plan.Nodes.Single(n => n.Label == label && n.Column == column);
        Assert.Equal(["order.changed", "order.placed"], Node("billing", FlowColumn.Targets).Before.Select(b => b.Label).Order());
        Assert.Contains("order.#", Node("stock", FlowColumn.Targets).Before.Select(b => b.Label));
        Assert.Contains("every message", Node("everything", FlowColumn.Targets).Before.Select(b => b.Label));
    }

    [Fact]
    public async Task Commands_offer_only_what_a_queue_allows()
    {
        var context = new CommandContext(await List(new FakeRabbit()), "billing.failed", false);
        Assert.Equal("billing.failed", Assert.IsType<Intent.Resend>(IntentParser.Suggest("resend billing", context)[0].Intent).Entity.Name);
        Assert.Equal(["billing.failed"], IntentParser.Suggest("delete billing", context).Select(s => s.Intent).OfType<Intent.Delete>().Select(d => d.Entity.Name));
        Assert.Equal(["billing", "billing.failed"], IntentParser.Suggest("purge billing", context).Select(s => s.Intent).OfType<Intent.Purge>().Select(p => p.Entity.Name).Order());
        Assert.Contains(IntentParser.Suggest("new orders", context), s => s.Intent is Intent.Compose { Entity: { Kind: EntityKind.Topic, Name: "orders" } });
        Assert.DoesNotContain(IntentParser.Suggest("purge audit", context), s => s.Intent is Intent.Purge);
        var older = new CommandContext((await List(new FakeRabbit("4.2.9"))).Select(e => e.Name == "billing" ? e with { DeadLetters = 1 } : e).ToList(), "", false);
        Assert.DoesNotContain(IntentParser.Suggest("resend billing", older), s => s.Intent is Intent.Resend { Entity.Name: "billing" });
        Assert.Contains(IntentParser.Suggest("open billing", context), s => s.Intent is Intent.Open);
    }
}

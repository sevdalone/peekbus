using System.Diagnostics;
using System.Text;
using Peekbus.Features.Bus;
using Peekbus.Features.Messages;
using Peekbus.Features.Plans;
using Peekbus.Features.Rabbit;

namespace Peekbus.UnitTests;

public sealed class BulkEditTests
{
    private static readonly BusEntity Billing = new(EntityKind.Subscription, "billing", "orders") { DeadLetters = 3, Active = 5 };
    private static readonly BusEntity Orders = new(EntityKind.Topic, "orders");

    private static BusMessage Message(long key, string body, string session = "") => new() { Sequence = key, Enqueued = default, Body = Encoding.UTF8.GetBytes(body), IsEditable = true, SessionId = session };

    private static BulkResult Change(string body, params (string Label, string Value)[] wanted)
    {
        var json = Encoding.UTF8.GetBytes(body);
        var fields = BulkEditViewModel.FieldsOf([json]);
        return BulkEditViewModel.Change(new BulkSource(1, Message(1, body), null), json, wanted.ToDictionary(w => fields.Single(f => f.Label == w.Label).Key,
            w => (w.Label, (byte[]?)Encoding.UTF8.GetBytes(JsonFields.Literal(fields.Single(f => f.Label == w.Label).Kind, w.Value)!))));
    }

    [Theory]
    [InlineData("""{"a":1,"b":{"c":"x"}}""", "b.c", "y", """{"a":1,"b":{"c":"y"}}""")]
    [InlineData("""{ "a" : 1.50, "big":12345678901234567890.10 }""", "a", "2", """{ "a" : 2, "big":12345678901234567890.10 }""")]
    [InlineData("""{"a.b":true,"a":{"b":false}}""", "[\"a.b\"]", "false", """{"a.b":false,"a":{"b":false}}""")]
    [InlineData("""{"a":"x","list":[{"a":"x"}]}""", "a", "say \"hé\"\n", """{"a":"say \"hé\"\n","list":[{"a":"x"}]}""")]
    [InlineData("""{"a":null}""", "a", "", """{"a":""}""")]
    [InlineData("""{"é":"€","a":"x"}""", "a", "y", """{"é":"€","a":"y"}""")]
    public void Only_the_chosen_field_changes(string body, string label, string value, string expected) => Assert.Equal(expected, Change(body, (label, value)).Body);

    [Fact]
    public void Two_fields_change_together() =>
        Assert.Equal("""{"z":9,"m":1,"a":"long enough"}""", Change("""{"z":10,"m":1,"a":"b"}""", ("a", "long enough"), ("z", "9")).Body);

    [Theory, InlineData("[1,2]", BulkState.NoField), InlineData("plain", BulkState.NoJson), InlineData("{\"a\":", BulkState.NoJson), InlineData("{\"b\":1}", BulkState.NoField), InlineData("{\"a\":\"y\"}", BulkState.Matches)]
    public void Other_messages_stay_as_they_are(string body, BulkState state)
    {
        var result = BulkEditViewModel.Change(new BulkSource(1, Message(1, body), null), Encoding.UTF8.GetBytes(body), new Dictionary<string, (string, byte[]?)> { ["a"] = ("a", "\"y\""u8.ToArray()) });
        Assert.Equal((state, null), (result.Row.State, result.Body));
    }

    [Theory]
    [InlineData(FieldKind.Number, "12", "12"), InlineData(FieldKind.Number, " -1.5e3 ", "-1.5e3"), InlineData(FieldKind.Number, "1,5", null), InlineData(FieldKind.Number, "01", null), InlineData(FieldKind.Number, "", null), InlineData(FieldKind.Number, "1 2", null), InlineData(FieldKind.Number, "NaN", null)]
    [InlineData(FieldKind.YesNo, "True", "true"), InlineData(FieldKind.YesNo, "yes", null), InlineData(FieldKind.Text, "12", "\"12\"")]
    public void A_value_keeps_the_type_of_its_field(FieldKind kind, string typed, string? literal) => Assert.Equal(literal, JsonFields.Literal(kind, typed));

    private static async Task<MessagesViewModel> Open(IBus bus, BusEntity entity)
    {
        var messages = new MessagesViewModel();
        messages.Attach(bus);
        await messages.Open(entity, Shelf.DeadLetters, MessageFilter.None);
        await messages.Whole;
        messages.CheckAll(true);
        return messages;
    }

    [Fact]
    public async Task Discarding_brings_back_the_edits_made_before()
    {
        var messages = await Open(new SampleBus(TimeProvider.System), Billing);
        var key = messages.Rows[0].Message.Key;
        var mine = messages.Rows[0].Message.Text.Replace("EUR", "USD");
        messages.Edit(key, mine);
        var bulk = messages.StartBulk()!;
        bulk.Changes[0].Field = bulk.Fields.Single(f => f.Label == "payment.gateway");
        bulk.Changes[0].Value = "backup";
        await bulk.Working;
        Assert.Equal(messages.Rows.Count, messages.EditCount);
        Assert.Contains("USD", messages.EditOf(key));
        Assert.Contains("backup", messages.EditOf(key));
        bulk.DiscardCommand.Execute(null);
        Assert.Equal((1, mine), (messages.EditCount, messages.EditOf(key)));
        Assert.All(messages.Rows, r => Assert.Null(r.Bulk));
    }

    [Fact]
    public async Task Opening_another_queue_drops_the_edit()
    {
        var bus = new SampleBus(TimeProvider.System);
        var messages = await Open(bus, Billing);
        var bulk = messages.StartBulk()!;
        bulk.Changes[0].Field = bulk.Fields.Single(f => f.Label == "currency");
        bulk.Changes[0].Value = "USD";
        await bulk.Working;
        await messages.Open(new BusEntity(EntityKind.Queue, "webhook-out") { DeadLetters = 7 }, Shelf.DeadLetters, MessageFilter.None);
        Assert.Equal((null, 0), (messages.Bulk, messages.EditCount));
    }

    [Fact]
    public void Working_out_50_000_messages_is_fast()
    {
        var body = Encoding.UTF8.GetBytes("""{"orderId":"ORD-1","total":18.50,"payment":{"gateway":"primary","timeoutSeconds":30},"lines":[{"sku":"TEA-114","qty":2},{"sku":"MUG-020","qty":1}],"channel":"web"}""");
        var source = new BulkSource(1, Message(1, ""), null);
        var wanted = new Dictionary<string, (string, byte[]?)> { ["payment\u001fgateway"] = ("payment.gateway", "\"backup\""u8.ToArray()) };
        var best = Enumerable.Range(0, 5).Min(_ =>
        {
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < 50_000; i++) Assert.NotNull(BulkEditViewModel.Change(source, body, wanted).Body);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        });
        Assert.InRange(best, 0, 1_500);
    }

    [Fact]
    public async Task Showing_50_000_changes_does_not_hold_up_the_window()
    {
        var messages = new MessagesViewModel();
        messages.Attach(new SampleBus(TimeProvider.System));
        var rows = Enumerable.Range(0, 50_000).Select(i => new BulkResult(i, new BulkRow(BulkState.Changes, "\"primary\"", "\"backup\""), "{}")).ToList();
        await messages.Open(Billing, Shelf.DeadLetters, MessageFilter.None);
        var best = Enumerable.Range(0, 5).Min(_ =>
        {
            var start = Stopwatch.GetTimestamp();
            messages.ApplyBulk(rows);
            Assert.Equal(50_000, messages.Edits.Count);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        });
        Assert.InRange(best, 0, 250);
        var edits = Enumerable.Range(0, 50_000).Select(i => new Edit(i, "", "{}")).ToList();
        var began = Stopwatch.GetTimestamp();
        var plan = new PlanViewModel("shop", ActionPlan.Resend(Billing, 50_000, []).Editing(50_000, "a becomes 1"), [], edits, new SampleBus(TimeProvider.System), new WriteLock(TimeProvider.System));
        Assert.False(plan.HasEdits || plan.HasBrokenEdits);
        Assert.InRange(Stopwatch.GetElapsedTime(began).TotalMilliseconds, 0, 250);
    }

    [Fact]
    public void Another_queue_shows_what_arrives_there()
    {
        var target = new BusEntity(EntityKind.Queue, "payment-capture") { Active = 12 };
        var plan = ActionPlan.ResendTo(Billing, [Message(1, "{}"), Message(2, "{}")], target, [Orders, Billing, target]);
        Assert.Equal(("payment-capture", 2L, "12 to 14"), (plan.Destination, plan.Count, plan.Steps[^1].Change));
        Assert.Equal("These messages were written for orders. Check that the app reading payment-capture understands them.", plan.Caution);
    }

    [Fact]
    public void A_queue_with_sessions_takes_only_messages_that_have_one()
    {
        var target = new BusEntity(EntityKind.Queue, "sessions") { RequiresSession = true };
        var plan = ActionPlan.ResendTo(Billing, [Message(1, "{}", "s"), Message(2, "{}")], target, [Orders, Billing, target]);
        Assert.Equal(1, plan.Count);
        Assert.Equal(("1 message can’t go there", true), (plan.Steps[^1].Title, plan.Steps[^1].IsWarning));
        Assert.Equal("Nothing to resend", ActionPlan.ResendTo(Billing, [Message(2, "{}")], target, [target]).Title);
    }

    [Fact]
    public void Only_places_that_keep_messages_are_offered()
    {
        BusEntity[] all = [Orders, Billing, new(EntityKind.Topic, "empty"), new(EntityKind.Topic, "payments"), new(EntityKind.Subscription, "ledger", "payments") { IsPartitioned = true, DetectsDuplicates = true }, new(EntityKind.Queue, "refunds")];
        var offered = ActionPlan.OtherTargets(Billing, all);
        Assert.Equal(["payments", "refunds"], offered.Select(o => o.Name));
        Assert.True(offered[0] is { IsPartitioned: true, DetectsDuplicates: true });
        Assert.False(ActionPlan.ResendTo(Billing, [Message(1, "{}")], offered[0], all).CanKeepIds);
    }

    [Fact]
    public async Task RabbitMQ_sends_to_the_chosen_queue_instead_of_back()
    {
        var server = new FakeRabbit().WithFailures();
        var bus = server.Bus();
        var all = await bus.ListEntities(null, default);
        var failed = all.Single(e => e is { Name: "billing.failed", Kind: EntityKind.Queue });
        var shown = await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default);
        var stock = ActionPlan.OtherTargets(failed, all).Single(t => t.Name == "stock");
        Assert.DoesNotContain(ActionPlan.OtherTargets(failed, all), t => t.Name == "billing.failed" || t.Kind == EntityKind.Topic);
        var outcome = await bus.Resend(failed, Shelf.DeadLetters, [shown[0].Key], ResendOptions.Default with { Target = stock }, new Progress<int>(), default);
        Assert.Equal(new BatchOutcome(1, 0, 0, ""), outcome);
        Assert.Equal("order-1", Assert.Single(server.Line.Queues["stock"]).Properties.MessageId);
    }
}

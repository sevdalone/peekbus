using System.Text;
using System.Text.Json;
using Peekbus.Features.Bus;
using Peekbus.Features.Messages;

namespace Peekbus.UnitTests;

public sealed class BulkMoreTests
{
    private static readonly IProgress<int> Quiet = new Progress<int>();

    private static BusMessage Message(string body, params MessageProperty[] properties) => new() { Sequence = 1, Enqueued = default, Body = Encoding.UTF8.GetBytes(body), Properties = properties };

    private static BulkResult Change(BusMessage message, MessageEdit? before, (string Label, string Value)[] fields, params (string Name, string? Value)[] properties)
    {
        var json = Encoding.UTF8.GetBytes(before?.Body ?? message.Text);
        var known = BulkEditViewModel.FieldsOf([json]);
        return BulkEditViewModel.Change(new BulkSource(1, message, before), json, fields.ToDictionary(w => known.Single(f => f.Label == w.Label).Key,
            w => (w.Label, (byte[]?)Encoding.UTF8.GetBytes(JsonFields.Literal(known.Single(f => f.Label == w.Label).Kind, w.Value)!))), properties.ToDictionary(p => p.Name, p => p.Value));
    }

    [Theory]
    [InlineData("""{"lines":[{"sku":"a","qty":1},{"sku":"b","qty":2}],"qty":3}""", "lines[].qty", "9", """{"lines":[{"sku":"a","qty":9},{"sku":"b","qty":9}],"qty":3}""", "[1, 2]", "[9, 9]")]
    [InlineData("""{"tags":["a","b"],"x":[]}""", "tags[]", "c", """{"tags":["c","c"],"x":[]}""", "[\"a\", \"b\"]", "[\"c\", \"c\"]")]
    [InlineData("""[{"id":1},{"id":2,"in":[[5],[6,7]]}]""", "[].in[][]", "0", """[{"id":1},{"id":2,"in":[[0],[0,0]]}]""", "[5, 6, 7]", "[0, 0, 0]")]
    [InlineData("""[1,2,3,4,5,6,7]""", "[]", "1", """[1,1,1,1,1,1,1]""", "[1, 2, 3, 4, 5, 2 more]", "[1, 1, 1, 1, 1, 2 more]")]
    [InlineData("""{"a":[1,{"b":2},3],"b":4}""", "a[].b", "5", """{"a":[1,{"b":5},3],"b":4}""", "[2]", "[5]")]
    public void A_field_changes_in_every_item(string body, string label, string value, string expected, string now, string after)
    {
        var result = Change(Message(body), null, [(label, value)]);
        Assert.Equal((expected, now, after), (result.Body, result.Row.Now, result.Row.After));
    }

    [Fact]
    public void Lists_are_offered_only_for_editing()
    {
        var message = Message("""{"lines":[{"qty":1}],"total":2}""");
        Assert.Equal(["lines[].qty", "total"], BulkEditViewModel.FieldsOf([message.Body.ToArray()]).Select(f => f.Label));
        Assert.Equal(["total"], MessageField.In([message]).Where(f => f.Source == FieldSource.Body).Select(f => f.Label));
    }

    [Fact]
    public void Properties_and_fields_change_together()
    {
        var message = Message("""{"qty":1}""", new MessageProperty("tenant", "a"), new MessageProperty("tries", "3", 3), new MessageProperty("vip", "False", false));
        var result = Change(message, null, [("qty", "2")], ("tenant", "b"), ("tries", " 4 "), ("vip", "TRUE"));
        Assert.Equal(("""{"qty":2}""", "qty: 1, tenant: \"a\", tries: 3, vip: false", "qty: 2, tenant: \"b\", tries: 4, vip: true"), (result.Body, result.Row.Now, result.Row.After));
        Assert.Equal([("tenant", "b"), ("tries", "4"), ("vip", "TRUE")], result.Properties.Select(p => (p.Key, p.Value)));
    }

    [Theory]
    [InlineData("tries", "3000000000", BulkState.NoFit), InlineData("tries", "1.5", BulkState.NoFit), InlineData("tries", "3", BulkState.Matches), InlineData("tries", "4", BulkState.Changes)]
    [InlineData("other", "4", BulkState.NoField), InlineData("when", "4", BulkState.NoField), InlineData("broker", "4", BulkState.NoField), InlineData("tries", null, BulkState.Waiting)]
    public void A_property_keeps_its_type(string name, string? value, BulkState state)
    {
        var message = Message("not json", new MessageProperty("tries", "3", 3), new MessageProperty("when", "2027", DateTime.UnixEpoch), new MessageProperty("broker", "3") { IsOwn = false });
        var result = Change(message, null, [], (name, value));
        Assert.Equal((state, null, state == BulkState.Changes ? 1 : 0), (result.Row.State, result.Body, result.Properties.Count));
    }

    [Fact]
    public void An_earlier_edit_stays()
    {
        var message = Message("""{"qty":1}""", new MessageProperty("tenant", "a"), new MessageProperty("region", "x"));
        var before = new MessageEdit("""{"qty":5}""", new Dictionary<string, string> { ["region"] = "y" });
        var result = Change(message, before, [], ("tenant", "b"));
        Assert.Equal((before.Body, "y", "b"), (result.Body, result.Properties["region"], result.Properties["tenant"]));
        result = Change(message, before, [("qty", "6")]);
        Assert.Equal(("""{"qty":6}""", "y"), (result.Body, Assert.Single(result.Properties).Value));
        Assert.Equal(BulkState.Matches, Change(message, before, [], ("region", "y")).Row.State);
    }

    [Theory, InlineData((byte)1), InlineData((sbyte)1), InlineData((short)1), InlineData((ushort)1), InlineData(1), InlineData(1u), InlineData(1L), InlineData(1ul), InlineData(1f), InlineData(1d), InlineData(true), InlineData("x")]
    public void Every_type_comes_back_as_itself(object original)
    {
        Assert.Same(original.GetType(), PropertyValue.Fit(original, original is bool ? "false" : "7")!.GetType());
        Assert.Equal(original is string ? "seven" : null, PropertyValue.Fit(original, "seven"));
    }

    [Fact]
    public async Task Editing_a_property_marks_the_message_and_resends_it()
    {
        var bus = new SampleBus(TimeProvider.System);
        var queue = new BusEntity(EntityKind.Queue, "payment-capture") { DeadLetters = 41 };
        var messages = new MessagesViewModel();
        messages.Attach(bus);
        await messages.Open(queue, Shelf.DeadLetters, MessageFilter.None);
        await messages.Whole;
        messages.CheckAll(true);
        var bulk = messages.StartBulk()!;
        bulk.Changes[0].Field = bulk.Fields.Single(f => f is { IsProperty: true, Label: "Source" });
        bulk.Changes[0].Value = "importer";
        await bulk.Working;
        Assert.Equal(("41 will change", 41), (bulk.Summary, messages.EditCount));
        var edit = messages.Edits.First();
        Assert.Null(edit.Value.Body);
        await bus.Resend(queue, Shelf.DeadLetters, [edit.Key], new ResendOptions(false, new Dictionary<long, string>()) { EditedProperties = new Dictionary<long, IReadOnlyDictionary<string, string>> { [edit.Key] = edit.Value.Properties } }, Quiet, default);
        Assert.Contains((await bus.Peek(queue, Shelf.Active, 0, 100, default))[^1].Properties, p => p is { Name: "Source", Value: "importer" });
    }

    [Fact]
    public async Task RabbitMQ_headers_keep_their_type()
    {
        var server = new FakeRabbit().WithFailures(0);
        server.Line.Queues["billing.failed"].Add(FakeLine.Dead(1, "billing", headers: new() { ["region"] = "eu"u8.ToArray(), ["part"] = 5, ["vip"] = false }));
        var bus = server.Bus();
        var failed = (await bus.ListEntities(null, default)).Single(e => e is { Name: "billing.failed", Kind: EntityKind.Queue });
        var shown = Assert.Single(await bus.Peek(failed, Shelf.DeadLetters, 0, 10, default));
        var options = ResendOptions.Default with { EditedProperties = new Dictionary<long, IReadOnlyDictionary<string, string>> { [shown.Key] = new Dictionary<string, string> { ["region"] = "us", ["part"] = "6", ["vip"] = "true" } } };
        Assert.Equal(new BatchOutcome(1, 0, 0, ""), await bus.Resend(failed, Shelf.DeadLetters, [shown.Key], options, Quiet, default));
        var headers = Assert.Single(server.Line.Queues["billing"]).Properties.Headers!;
        Assert.Equal(("us", 6, true), ((string)headers["region"]!, (int)headers["part"]!, (bool)headers["vip"]!));
        Assert.Equal("north"u8.ToArray(), headers["tenant"]);
    }
}

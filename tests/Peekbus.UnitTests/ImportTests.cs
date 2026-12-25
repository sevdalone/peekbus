using System.Text;
using System.Text.Json;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Export;
using Peekbus.Features.Import;
using Peekbus.Features.Plans;

namespace Peekbus.UnitTests;

public sealed class ImportTests
{
    private static readonly IProgress<int> Quiet = new Progress<int>();

    private static BusMessage Message(string body, params MessageProperty[] properties) => new()
    {
        Sequence = 7, Enqueued = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero), Body = Encoding.UTF8.GetBytes(body), Subject = "OrderPlaced", MessageId = "order-7", CorrelationId = "c7", SessionId = "s7",
        ContentType = "application/json", ReplyTo = "answers", ReplyToSessionId = "r7", To = "somewhere", Properties = properties,
    };

    private static MessageFile Again(params BusMessage[] messages)
    {
        using var file = new MemoryStream();
        MessageExport.Write(file, ExportFormat.Json, messages);
        return MessageFile.Read("orders.json", file.ToArray());
    }

    private static MessageFile Read(string json) => MessageFile.Read("orders.json", Encoding.UTF8.GetBytes(json));

    [Theory, InlineData("""{ "total": 10.500, "id": 12345678901234567890, "note": "\ud800" }"""), InlineData("plain text"), InlineData("\"quoted\""), InlineData("42"), InlineData(""), InlineData("{ broken"), InlineData("[1, 2]"), InlineData("null")]
    public void ABodyComesBackByteForByte(string body) => Assert.Equal(body, Encoding.UTF8.GetString(Again(Message(body)).Messages.Single().Body.Span));

    [Fact]
    public void ABinaryBodyComesBack()
    {
        byte[] body = [0xFF, 0xFE, 0x00, 0x80];
        Assert.Equal(body, Again(new BusMessage { Sequence = 1, Enqueued = default, Body = body }).Messages.Single().Body.ToArray());
    }

    [Fact]
    public void DetailsAndPropertiesComeBackWithTheirTypes()
    {
        var nested = JsonDocument.Parse("""{"a":[1,"b"]}""").RootElement;
        var message = Again(Message("{}", new("Source", "shop", "shop"), new("Attempt", "3", 3), new("Rate", "1.5", 1.5), new("Vip", "true", true), new("Deep", nested.ToString(), nested),
            new("redelivered", "false") { IsOwn = false }, new("priority", "5") { IsOwn = false })).Messages.Single();
        Assert.Equal(("OrderPlaced", "order-7", "c7", "s7", "application/json"), (message.Subject, message.MessageId, message.CorrelationId, message.SessionId, message.ContentType));
        Assert.Equal(("answers", "r7", "somewhere"), (message.ReplyTo, message.ReplyToSessionId, message.To));
        Assert.Equal(["Attempt", "Deep", "Rate", "Source", "Vip"], message.Properties.Keys.Order());
        Assert.Equal(("shop", 3L, 1.5, true, """{"a":[1,"b"]}"""), ((string)message.Properties["Source"], (long)message.Properties["Attempt"], (double)message.Properties["Rate"], (bool)message.Properties["Vip"], ((JsonElement)message.Properties["Deep"]).GetRawText()));
        Assert.Equal("5", Assert.Single(message.Carried).Value);
    }

    [Fact]
    public void MessagesThatAreNotWholeAreLeftOut()
    {
        var file = Again(Message("{}"), new BusMessage { Sequence = 1, Enqueued = default, Body = "begin"u8.ToArray(), FullSize = 9_000 },
            new BusMessage { Sequence = 2, Enqueued = default, Body = "can't show"u8.ToArray(), IsPlaceholder = true }, new BusMessage { Sequence = 3, Enqueued = default, Body = "later"u8.ToArray(), ScheduledFor = DateTimeOffset.UtcNow });
        Assert.Equal((2, 1, 1, 1), (file.Messages.Count, file.Cut, file.Unreadable, file.Scheduled));
        var steps = ActionPlan.Import(file, new BusEntity(EntityKind.Queue, "stock"), []).Steps;
        Assert.Equal(["1 message can’t be imported", "1 message can’t be imported"], steps.Where(s => s.IsWarning).Select(s => s.Title));
    }

    [Theory, InlineData("[]", "found no messages"), InlineData("[{\"orderId\":1}]", "found no messages"), InlineData("not json", "isn’t valid JSON"), InlineData("", "isn’t valid JSON"), InlineData("[{\"body\":\"%%\",\"bodyEncoding\":\"base64\"}]", "found no messages")]
    public void OtherFilesAreRefusedWithAReason(string text, string reason) => Assert.Contains(reason, Assert.Throws<UnreadableFileException>(() => Read(text)).Message);

    [Fact]
    public void AFileWrittenByHandWorks()
    {
        var file = MessageFile.Read("hand.json", new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("""[{"body":{"id":1}},{"body":"hi","subject":"Hello","properties":{"gone":null}},7]""")).ToArray());
        Assert.Equal((2, 1), (file.Messages.Count, file.Unreadable));
        Assert.Equal(("Hello", 0), (file.Messages[1].Subject, file.Messages[1].Properties.Count));
        Assert.Contains("CSV", Assert.Throws<UnreadableFileException>(() => MessageFile.Open("/nowhere/orders.CSV")).Message);
        Assert.Contains("orders.json", Assert.Throws<UnreadableFileException>(() => MessageFile.Open("/nowhere/orders.json")).Message);
    }

    [Fact]
    public void ThePlanSaysWhereMessagesGoAndWhatStaysBehind()
    {
        var file = Read("""[{"body":"a","sessionId":"s"},{"body":"b"},{"body":"c"}]""");
        var plan = ActionPlan.Import(file, new BusEntity(EntityKind.Queue, "stock") { Active = 4, RequiresSession = true }, []);
        Assert.Equal(("Import 1 message", "stock", true), (plan.Title, plan.Destination, plan.CanKeepIds));
        Assert.Contains(plan.Steps, s => s is { IsWarning: true, Title: "2 messages can’t be imported", Detail: "stock needs a session ID, and they have none" });
        Assert.Contains(plan.Steps, s => s.Change == "4 to 5");
        var orders = new BusEntity(EntityKind.Topic, "orders");
        Assert.Contains("no subscriptions", ActionPlan.Import(file, orders, [orders]).Caution);
        var topic = ActionPlan.Import(file, orders, [orders, new BusEntity(EntityKind.Subscription, "billing", "orders")]);
        Assert.Equal((3, "receive a copy if their rules match"), (topic.Count, topic.Steps[^1].Detail));
        Assert.False(ActionPlan.Import(file, new BusEntity(EntityKind.Queue, "stock") { DetectsDuplicates = true }, []).CanKeepIds);
    }

    [Fact]
    public async Task RabbitGetsHeadersWithoutTheBrokersOwn()
    {
        var server = new FakeRabbit().WithFailures();
        var bus = server.Bus();
        var all = await bus.ListEntities(null, default);
        var failed = all.Single(e => e.Name == "billing.failed" && e.Kind == EntityKind.Queue);
        var file = Again([.. await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default)]);
        var billing = all.Single(e => e.Name == "billing" && e.Kind == EntityKind.Queue);
        var before = server.Line.Queues["billing"].Count;
        var messages = file.Messages.Append(new Outgoing("x"u8.ToArray()) { MessageId = new string('x', 300) }).ToList();
        var answer = await bus.SendAll(billing, messages, true, Quiet, default);
        Assert.Equal((file.Messages.Count, 0), (answer.Sent.Count, answer.Unsure));
        Assert.Contains("doesn’t accept", answer.Problem);
        var arrived = server.Line.Queues["billing"].Skip(before).ToList();
        Assert.Equal(server.Line.Queues["billing.failed"].Select(m => (m.Properties.MessageId, Convert.ToHexString(m.Body))), arrived.Select(m => (m.Properties.MessageId, Convert.ToHexString(m.Body))));
        Assert.All(arrived, m => Assert.Equal(["tenant"], m.Properties.Headers!.Keys));
        Assert.All(arrived, m => Assert.True(m.Properties.Persistent));
    }

    [Fact]
    public async Task ABrokenConnectionLeavesTheRestToImport()
    {
        var server = new FakeRabbit().WithFailures();
        server.Line.BreaksAfter = 60;
        var bus = server.Bus();
        var all = await bus.ListEntities(null, default);
        var billing = all.Single(e => e.Name == "billing" && e.Kind == EntityKind.Queue);
        var file = Read($"[{string.Join(',', Enumerable.Range(0, 120).Select(i => $$"""{"body":"{{i}}"}"""))}]");
        var writeLock = new WriteLock(TimeProvider.System);
        writeLock.Open();
        var review = new PlanViewModel("shop", ActionPlan.Import(file, billing, all), [], [], new GuardedBus(bus, writeLock), writeLock) { File = file };
        await review.RunCommand.ExecuteAsync(null);
        Assert.Equal((70, 50, true), (review.Rest!.Messages.Count, review.Rest.Unsure, review.HasRest));
        Assert.Equal("50", Encoding.UTF8.GetString(review.Rest.Messages[0].Body.Span));
        Assert.Contains("may have arrived", review.ResultText);
        Assert.Contains("check for duplicates first", ActionPlan.Import(review.Rest, billing, all).Caution);
    }

    [Fact]
    public async Task NothingIsImportedWhileLocked() =>
        await Assert.ThrowsAnyAsync<Exception>(() => new GuardedBus(new SampleBus(TimeProvider.System), new WriteLock(TimeProvider.System)).SendAll(new BusEntity(EntityKind.Queue, "refunds"), [new Outgoing("x"u8.ToArray())], false, Quiet, default));
}

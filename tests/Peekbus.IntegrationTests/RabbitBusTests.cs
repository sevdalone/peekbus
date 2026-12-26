using System.Net.Http.Headers;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Peekbus.Features.Bus;
using Peekbus.Features.Export;
using Peekbus.Features.Import;
using Peekbus.Features.Rabbit;

namespace Peekbus.IntegrationTests;

public abstract class RabbitServer(string image) : IAsyncLifetime
{
    private const int ManagementPort = 15672;
    private const int MessagesPort = 5672;
    private readonly IContainer _container = new ContainerBuilder(image).WithPortBinding(ManagementPort, true).WithPortBinding(MessagesPort, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server startup complete")).Build();
    private HttpClient? _client;

    private HttpClient Client => _client ??= new HttpClient { BaseAddress = Address(), DefaultRequestHeaders = { Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String("guest:guest"u8)) } };
    public Uri Address() => new($"http://{_container.Hostname}:{_container.GetMappedPublicPort(ManagementPort)}/");

    public RabbitBus Bus(string user = "guest", string password = "guest", string host = "/") => new(new RabbitAddress(Address(), user, host) { Messages = $"amqp://{_container.Hostname}:{_container.GetMappedPublicPort(MessagesPort)}" }, password);
    public Uri MessagesUri => new($"amqp://guest:guest@{_container.Hostname}:{_container.GetMappedPublicPort(MessagesPort)}");
    public RabbitBus WithoutLine() => new(new RabbitAddress(Address(), "guest", "/") { Messages = "amqp://127.0.0.1:1" }, "guest");

    public async Task Call(HttpMethod method, string path, string json)
    {
        using var request = new HttpRequestMessage(method, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        using var response = await Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    public async Task Publish(string queue, int count)
    {
        for (var i = 1; i <= count; i++)
            await Call(HttpMethod.Post, "api/exchanges/%2F/amq.default/publish", $$$"""{"routing_key":"{{{queue}}}","payload":"{\"n\":{{{i}}}}","payload_encoding":"string","properties":{"message_id":"m{{{i}}}"}}""");
    }

    public async Task Reject(string queue) => await Call(HttpMethod.Post, $"api/queues/%2F/{queue}/get", """{"count":100,"ackmode":"reject_requeue_false","encoding":"auto"}""");

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        await _container.DisposeAsync();
    }
}

public sealed class CurrentRabbit() : RabbitServer("rabbitmq:4-management");

public sealed class OlderRabbit() : RabbitServer("rabbitmq:4.2-management");

public sealed class RabbitBusTests(CurrentRabbit current, OlderRabbit older) : IClassFixture<CurrentRabbit>, IClassFixture<OlderRabbit>
{
    private static string Name(string prefix) => $"{prefix}/{Guid.NewGuid().ToString("N")[..6]} ö";
    private static string Path(string name) => Uri.EscapeDataString(name);

    private static async Task<BusEntity> Listed(RabbitBus bus, string name, long count)
    {
        for (var i = 0; ; i++)
        {
            var found = (await bus.ListEntities(null, default)).Single(e => e.Kind == EntityKind.Queue && e.Name == name);
            if (found.Active + found.DeadLetters == count || i == 60) return found;
            await Task.Delay(500);
        }
    }

    [Fact]
    public async Task Reads_in_order_and_leaves_every_message()
    {
        var name = Name("orders");
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{Path(name)}", """{"durable":true}""");
        await current.Publish(name, 30);
        await using var bus = current.Bus();
        await bus.Check(default);
        var queue = await Listed(bus, name, 30);
        Assert.Equal((30, "classic", ReadCost.MarksRedelivered), (queue.Active, queue.QueueType, queue.ReadCost));
        for (var i = 0; i < 3; i++)
        {
            var messages = await bus.Peek(queue, Shelf.Active, 0, 100, default);
            Assert.Equal(Enumerable.Range(1, 30).Select(n => $"m{n}"), messages.Select(m => m.MessageId));
            Assert.Equal("""{"n":1}""", messages[0].Text);
        }
        Assert.Equal(30, (await bus.Recount(queue, default)).Active);
    }

    [Fact]
    public async Task Rejected_messages_show_up_as_dead_letters()
    {
        var name = $"work-{Guid.NewGuid():N}";
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{name}.failed", """{"durable":true}""");
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{name}", $$$"""{"durable":true,"arguments":{"x-queue-type":"quorum","x-dead-letter-exchange":"","x-dead-letter-routing-key":"{{{name}}}.failed"}}""");
        await current.Publish(name, 5);
        await current.Reject(name);
        await using var bus = current.Bus();
        var failed = await Listed(bus, $"{name}.failed", 5);
        Assert.Equal(5, failed.DeadLetters);
        var messages = await bus.Peek(failed, Shelf.DeadLetters, 0, 10, default);
        Assert.Equal(5, messages.Count);
        Assert.All(messages, m => Assert.Equal(("Rejected by the app", $"Came from {name}"), (m.DeadLetterReason, m.DeadLetterDescription)));
    }

    [Fact]
    public async Task Many_reads_of_a_quorum_queue_lose_nothing_on_a_current_server()
    {
        var name = $"quorum-{Guid.NewGuid():N}";
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{name}", """{"durable":true,"arguments":{"x-queue-type":"quorum"}}""");
        await current.Publish(name, 60);
        await using var bus = current.Bus();
        var queue = await Listed(bus, name, 60);
        Assert.Equal(ReadCost.MarksRedelivered, queue.ReadCost);
        for (var i = 0; i < 30; i++) Assert.Equal(60, (await bus.Peek(queue, Shelf.Active, 0, RabbitBus.MostAtOnce, default)).Count);
        await using var narrow = current.WithoutLine();
        for (var i = 0; i < 30; i++) Assert.Equal(RabbitBus.MostFromQuorum, (await narrow.Peek(queue, Shelf.Active, 0, RabbitBus.MostAtOnce, default)).Count);
        for (var i = 0; i < 50 && (await bus.Recount(queue, default)).Active < 60; i++) await Task.Delay(100);
        Assert.Equal(60, (await bus.Recount(queue, default)).Active);
        Assert.Equal(60, (await bus.Peek(queue, Shelf.Active, 0, RabbitBus.MostAtOnce, default)).Count);
    }

    [Fact]
    public async Task An_older_server_loses_messages_to_reads_so_they_are_guarded()
    {
        var name = $"quorum-{Guid.NewGuid():N}";
        await older.Call(HttpMethod.Put, $"api/queues/%2F/{name}", """{"durable":true,"arguments":{"x-queue-type":"quorum"}}""");
        await older.Publish(name, 5);
        await using var bus = older.Bus();
        var queue = await Listed(bus, name, 5);
        Assert.Equal((ReadCost.UsesDelivery, 20), (queue.ReadCost, queue.DeliveryLimit));
        await Assert.ThrowsAsync<NamespaceIsReadOnlyException>(() => new GuardedBus(bus, new WriteLock(TimeProvider.System)).Peek(queue, Shelf.Active, 0, 10, default));
        var left = 5;
        for (var i = 0; i < 25 && left > 0; i++) left = (await bus.Peek(queue, Shelf.Active, 0, 10, default)).Count;
        Assert.Equal(0, left);
    }

    [Fact]
    public async Task A_user_without_read_permission_can_list_but_not_read()
    {
        var name = $"private-{Guid.NewGuid():N}";
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{name}", """{"durable":true}""");
        await current.Publish(name, 1);
        await current.Call(HttpMethod.Put, "api/users/watcher", """{"password":"watching","tags":"monitoring"}""");
        await current.Call(HttpMethod.Put, "api/permissions/%2F/watcher", """{"configure":"^$","write":"^$","read":"^$"}""");
        await using var bus = current.Bus("watcher", "watching");
        await bus.Check(default);
        var queue = await Listed(bus, name, 1);
        Assert.Contains("read permission", (await Assert.ThrowsAsync<RabbitException>(() => bus.Peek(queue, Shelf.Active, 0, 1, default))).Message);
        await using var wrong = current.Bus("watcher", "wrong");
        Assert.Contains("user name and password", (await Assert.ThrowsAsync<RabbitException>(() => wrong.Check(default))).Message);
        await using var elsewhere = current.Bus(host: "nowhere");
        Assert.Contains("virtual host nowhere", (await Assert.ThrowsAsync<RabbitException>(() => elsewhere.Check(default))).Message);
    }

    private static readonly IProgress<int> Quiet = new Progress<int>();

    private async Task<(string Work, BusEntity Failed)> Failures(RabbitBus bus, string type, int count, int size = 0)
    {
        var name = $"work-{Guid.NewGuid():N}";
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{name}.failed", $$$"""{"durable":true,"arguments":{"x-queue-type":"{{{type}}}"}}""");
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{name}", $$$"""{"durable":true,"arguments":{"x-dead-letter-exchange":"","x-dead-letter-routing-key":"{{{name}}}.failed"}}""");
        await Parallel.ForEachAsync(Enumerable.Range(1, count), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, _) =>
            await current.Call(HttpMethod.Post, "api/exchanges/%2F/amq.default/publish", $$$$"""{"routing_key":"{{{{name}}}}","payload":"{\"n\":{{{{i}}}},\"pad\":\"{{{{new string('x', size)}}}}\"}","payload_encoding":"string","properties":{"message_id":"m{{{{i}}}}","type":"OrderPlaced","timestamp":1797000000,"headers":{"tenant":"norð","attempt":2,"vip":true,"rate":1.5,"deep":{"a":[1,"b"]} } } }"""));
        await Listed(bus, name, count);
        for (var left = count; left > 0; left -= 100) await current.Reject(name);
        return (name, await Listed(bus, $"{name}.failed", count));
    }

    [Theory, InlineData("classic"), InlineData("quorum")]
    public async Task Chosen_dead_letters_go_back_and_the_rest_stays_in_order(string type)
    {
        await using var bus = current.Bus();
        var (work, failed) = await Failures(bus, type, 120);
        var shown = await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default);
        Assert.Equal(120, shown.Count);
        Assert.All(shown, m => Assert.Equal(work, m.Origin));
        var chosen = new[] { shown[3], shown[50], shown[119] };
        var edits = new Dictionary<long, string> { [shown[50].Key] = """{"n":"fixed"}""" };
        Assert.Equal(new BatchOutcome(3, 1, 0, ""), await bus.Resend(failed, Shelf.DeadLetters, [.. chosen.Select(m => m.Key), 42], new ResendOptions(true, edits), Quiet, default));
        var back = await bus.Peek(await Listed(bus, work, 3), Shelf.Active, 0, 10, default);
        Assert.Equal(chosen.Select(m => m.MessageId).Order(), back.Select(m => m.MessageId).Order());
        Assert.Equal("""{"n":"fixed"}""", back.Single(m => m.MessageId == shown[50].MessageId).Text);
        Assert.All(back, m => Assert.Equal(["attempt", "deep", "rate", "tenant", "vip"], m.Properties.Where(p => p.IsOwn).Select(p => p.Name).Order()));
        Assert.All(back, m => Assert.Equal(("OrderPlaced", 0, "norð"), (m.Subject, m.Properties.Count(p => p.Name.StartsWith("x-", StringComparison.Ordinal)), m.Properties.Single(p => p.Name == "tenant").Value)));
        var left = await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default);
        Assert.Equal(shown.Except(chosen).Select(m => m.MessageId), left.Select(m => m.MessageId));
        Assert.Equal(new BatchOutcome(2, 0, 0, ""), await bus.Delete(failed, Shelf.DeadLetters, [left[0].Key, left[90].Key], Quiet, default));
        Assert.Equal(115, (await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default)).Count);
        Assert.Equal(115, (await bus.Purge(failed, Shelf.DeadLetters, Quiet, default)).Done);
        Assert.Empty(await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default));
    }

    [Theory, InlineData("classic"), InlineData("quorum")]
    public async Task Removed_messages_with_a_copy_can_be_sent_again_whole(string type)
    {
        await using var bus = current.Bus();
        var (_, failed) = await Failures(bus, type, 90, 40_000);
        var before = await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default);
        var copies = new List<ReadOnlyMemory<byte>>();
        KeepCopies keep = messages => { copies.AddRange(messages); return Task.CompletedTask; };
        Assert.Equal(new BatchOutcome(2, 0, 0, ""), await bus.Delete(failed, Shelf.DeadLetters, [before[3].Key, before[50].Key], keep, Quiet, default));
        Assert.Equal(new BatchOutcome(88, 0, 0, ""), await bus.Purge(failed, Shelf.DeadLetters, keep, Quiet, default));
        Assert.Equal(90, copies.Count);
        Assert.Equal(0, (await bus.Recount(failed, default)).DeadLetters);
        var sent = await bus.SendAgain(failed, copies, Quiet, default);
        Assert.Equal((90, ""), (sent.Sent.Count, sent.Problem));
        var back = await bus.Peek(await Listed(bus, failed.Name, 90), Shelf.DeadLetters, 0, 1000, default);
        Assert.Equal(before.Select(m => (m.MessageId, m.FullSize, m.Text, m.Subject, m.Origin, m.DeadLetterReason)).Order(), back.Select(m => (m.MessageId, m.FullSize, m.Text, m.Subject, m.Origin, m.DeadLetterReason)).Order());
        Assert.All(back, m => Assert.Equal(["attempt", "deep", "rate", "tenant", "vip"], m.Properties.Where(p => p.IsOwn).Select(p => p.Name).Order()));
    }

    [Fact]
    public async Task An_exported_file_arrives_whole_in_another_queue()
    {
        await using var bus = current.Bus();
        var (work, failed) = await Failures(bus, "quorum", 70);
        var before = await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default);
        using var file = new MemoryStream();
        MessageExport.Write(file, ExportFormat.Json, before);
        var target = (await bus.ListEntities(null, default)).Single(e => e.Name == work && e.Kind == EntityKind.Queue);
        var sent = await bus.SendAll(target, MessageFile.Read("orders.json", file.ToArray()).Messages, true, Quiet, default);
        Assert.Equal((70, ""), (sent.Sent.Count, sent.Problem));
        var back = await bus.Peek(await Listed(bus, work, 70), Shelf.Active, 0, 1000, default);
        Assert.Equal(before.Select(m => (m.MessageId, m.Text, m.Subject)), back.Select(m => (m.MessageId, m.Text, m.Subject)));
        Assert.All(back, m => Assert.Equal(["attempt 2", """deep {"a":[1,"b"]}""", "rate 1.5", "tenant norð", "vip True"], m.Properties.Where(p => p.IsOwn).Select(p => $"{p.Name} {p.Value}").Order(StringComparer.Ordinal)));
        Assert.All(back, m => Assert.DoesNotContain(m.Properties, p => p.Name.StartsWith("x-death", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Docker_lists_a_running_server_with_its_ports()
    {
        var answer = await new Peekbus.Features.Docker.Containers().Find(TestContext.Current.CancellationToken);
        var found = answer.Findings.Single(f => f.Address.Length > 0 && new Uri(f.Address).Port == current.Address().Port);
        Assert.Equal(("guest", "/", true), (found.User, found.VirtualHost, found.IsReady));
        await using var bus = new RabbitBus(new RabbitAddress(new Uri(found.Address), found.User, found.VirtualHost) { Messages = found.Messages }, found.Secret);
        await bus.Check(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Describes_queues_exchanges_and_bindings()
    {
        await using var bus = current.Bus();
        var name = $"described-{Guid.NewGuid():N}";
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{name}", """{"durable":true,"arguments":{"x-queue-type":"quorum","x-message-ttl":60000,"x-delivery-limit":5}}""");
        await current.Call(HttpMethod.Put, $"api/exchanges/%2F/{name}", """{"type":"topic","durable":true}""");
        await current.Call(HttpMethod.Post, $"api/bindings/%2F/e/{name}/q/{name}", """{"routing_key":"order.*"}""");
        var all = await bus.Describe(default);
        var queue = all.Single(d => d.What == "Queue" && d.Name == name);
        Assert.Superset(new HashSet<Setting> { new("Type", "quorum"), new("Survives a restart", "Yes"), new("Messages expire after", "1 minute"), new("Tries before dead letter", "5") }, queue.Settings.ToHashSet());
        Assert.Contains(new Setting("Type", "topic"), all.Single(d => d.What == "Exchange" && d.Name == name).Settings);
        Assert.Contains(all, d => d.What == "Binding, order.*" && d.Name == $"{name} to {name}");
        Assert.DoesNotContain(all, d => d.Name.StartsWith("amq.", StringComparison.Ordinal));
        var one = await bus.DescribeOne(new BusEntity(EntityKind.Queue, name) { Broker = Broker.RabbitMq }, default);
        Assert.Equal(queue.Settings, one.Settings);
        Assert.Equal([new Setting($"From {name}", "order.*")], one.Rules);
        Assert.Equal([new Setting($"To {name}", "order.*")], (await bus.DescribeOne(new BusEntity(EntityKind.Topic, name) { Broker = Broker.RabbitMq }, default)).Rules);
    }

    [Fact]
    public async Task Both_ways_of_reading_agree_on_which_message_is_which()
    {
        await using var bus = current.Bus();
        await using var narrow = current.WithoutLine();
        var (_, failed) = await Failures(bus, "quorum", 10, 40_000);
        var line = await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default);
        var plugin = await narrow.Peek(failed, Shelf.DeadLetters, 0, 1000, default);
        Assert.Equal(10, line.Count);
        Assert.All(line, m => Assert.True(m.IsCut));
        Assert.Equal(line.Select(m => (m.Key, m.MessageId, m.Text, m.FullSize, m.Subject, m.Enqueued)), plugin.Select(m => (m.Key, m.MessageId, m.Text, m.FullSize, m.Subject, m.Enqueued)));
        Assert.Equal(new BatchOutcome(10, 0, 0, ""), await bus.Resend(failed, Shelf.DeadLetters, [.. line.Select(m => m.Key)], ResendOptions.Default, Quiet, default));
        Assert.Equal(0, (await bus.Recount(failed, default)).DeadLetters);
    }

    [Fact]
    public async Task Both_ways_of_reading_agree_on_nested_headers()
    {
        var name = $"nested-{Guid.NewGuid():N}";
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{name}", """{"durable":true,"arguments":{"x-queue-type":"quorum"}}""");
        foreach (var tenant in new[] { "a", "b" })
            await current.Call(HttpMethod.Post, "api/exchanges/%2F/amq.default/publish", """{"routing_key":"NAME","payload":"{}","payload_encoding":"string","properties":{"priority":3,"expiration":"600000","headers":{"rate":1.5,"ctx":{"tenant":"TENANT","tries":2,"tags":["x",7,true,{"deep":"y"}]}}}}""".Replace("NAME", name).Replace("TENANT", tenant));
        await using var bus = current.Bus();
        await using var narrow = current.WithoutLine();
        var queue = await Listed(bus, name, 2);
        var line = await bus.Peek(queue, Shelf.Active, 0, 10, default);
        var plugin = await narrow.Peek(queue, Shelf.Active, 0, 10, default);
        Assert.Equal(line.Select(m => m.Key), plugin.Select(m => m.Key));
        Assert.Equal(2, line.Select(m => m.Key).Distinct().Count());
    }

    [Fact]
    public async Task Changes_by_hand_never_wear_messages_out()
    {
        await using var bus = current.Bus();
        var (_, failed) = await Failures(bus, "quorum", 60);
        for (var i = 0; i < 25; i++) Assert.Equal(1, (await bus.Delete(failed, Shelf.DeadLetters, [42], Quiet, default)).NotFound);
        Assert.Equal(60, (await bus.Recount(failed, default)).DeadLetters);
        Assert.All(await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default), m => Assert.InRange(m.DeliveryCount, 0, 1));
    }

    [Fact]
    public async Task Messages_without_a_queue_to_go_to_stay()
    {
        await using var bus = current.Bus();
        var (work, failed) = await Failures(bus, "classic", 5);
        await current.Call(HttpMethod.Delete, $"api/queues/%2F/{work}", "");
        var shown = await bus.Peek(failed, Shelf.DeadLetters, 0, 10, default);
        var outcome = await bus.Resend(failed, Shelf.DeadLetters, [.. shown.Select(m => m.Key)], ResendOptions.Default, Quiet, default);
        Assert.Equal((0, 0), (outcome.Done, outcome.NotFound));
        Assert.Contains("found no queue for 5 messages", outcome.Problem);
        Assert.Equal(5, (await bus.Peek(failed, Shelf.DeadLetters, 0, 10, default)).Count);
    }

    [Fact]
    public async Task New_messages_arrive_with_everything_that_was_written()
    {
        await using var bus = current.Bus();
        var name = Name("inbox");
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{Path(name)}", """{"durable":true}""");
        await current.Call(HttpMethod.Put, $"api/exchanges/%2F/{Path(name)}", """{"type":"topic","durable":true}""");
        await current.Call(HttpMethod.Post, $"api/bindings/%2F/e/{Path(name)}/q/{Path(name)}", """{"routing_key":"order.*"}""");
        var message = new Outgoing("""{"a":"ö"}"""u8.ToArray()) { Subject = "OrderPlaced", MessageId = "one", CorrelationId = "c", ContentType = "application/json", ReplyTo = "answers", RoutingKey = "order.new", Properties = new Dictionary<string, object> { ["n"] = 4L, ["half"] = 0.5, ["yes"] = true, ["text"] = "ä" } };
        var queue = new BusEntity(EntityKind.Queue, name) { Broker = Broker.RabbitMq };
        var exchange = new BusEntity(EntityKind.Topic, name) { Broker = Broker.RabbitMq };
        Assert.Equal(1, (await bus.Send(queue, message, [null], Quiet, default)).Sent);
        Assert.Equal(1, (await bus.Send(exchange, message, [null], Quiet, default)).Sent);
        var lost = await bus.Send(exchange, message with { RoutingKey = "elsewhere" }, [null], Quiet, default);
        Assert.Equal(0, lost.Done);
        Assert.Contains("No queue takes", lost.Problem);
        var read = await bus.Peek(await Listed(bus, name, 2), Shelf.Active, 0, 10, default);
        Assert.Equal([name, "order.new"], read.Select(m => m.RoutingKey));
        Assert.All(read, m => Assert.Equal(("""{"a":"ö"}""", "OrderPlaced", "one", "c", "application/json", "answers"), (m.Text, m.Subject, m.MessageId, m.CorrelationId, m.ContentType, m.ReplyTo)));
        Assert.All(read, m => Assert.Equal([0.5, 4L, "ä", true], m.Properties.Where(p => p.IsOwn).OrderBy(p => p.Name).Select(p => p.Raw ?? p.Value)));
    }

    [Fact]
    public async Task A_queue_that_serves_one_app_never_looks_empty()
    {
        await using var bus = current.Bus();
        var name = $"single-{Guid.NewGuid():N}.failed";
        await current.Call(HttpMethod.Put, $"api/queues/%2F/{name}", """{"durable":true,"arguments":{"x-queue-type":"quorum","x-single-active-consumer":true}}""");
        for (var i = 0; i < 5; i++) await current.Call(HttpMethod.Post, "api/exchanges/%2F/amq.default/publish", $$"""{"routing_key":"{{name}}","payload":"{{i}}","payload_encoding":"string","properties":{} }""");
        var queue = await Listed(bus, name, 5);
        await using var app = await new RabbitMQ.Client.ConnectionFactory { Uri = current.MessagesUri }.CreateConnectionAsync();
        await using var channel = await app.CreateChannelAsync();
        await channel.BasicQosAsync(0, 1, false);
        await RabbitMQ.Client.IChannelExtensions.BasicConsumeAsync(channel, name, false, new RabbitMQ.Client.Events.AsyncEventingBasicConsumer(channel));
        await Task.Delay(500);
        Assert.Contains("only one app at a time", (await Assert.ThrowsAnyAsync<RabbitException>(() => bus.Peek(queue, Shelf.Active, 0, 10, default))).Message);
        Assert.Contains("only one app at a time", (await Assert.ThrowsAnyAsync<RabbitException>(() => bus.Delete(queue, Shelf.DeadLetters, [1], Quiet, default))).Message);
    }
}

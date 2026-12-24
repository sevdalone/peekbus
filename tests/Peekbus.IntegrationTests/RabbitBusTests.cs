using System.Net.Http.Headers;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Peekbus.Features.Bus;
using Peekbus.Features.Rabbit;

namespace Peekbus.IntegrationTests;

public abstract class RabbitServer(string image) : IAsyncLifetime
{
    private const int ManagementPort = 15672;
    private readonly IContainer _container = new ContainerBuilder(image).WithPortBinding(ManagementPort, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server startup complete")).Build();
    private HttpClient? _client;

    private HttpClient Client => _client ??= new HttpClient { BaseAddress = Address(), DefaultRequestHeaders = { Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String("guest:guest"u8)) } };
    private Uri Address() => new($"http://{_container.Hostname}:{_container.GetMappedPublicPort(ManagementPort)}/");

    public RabbitBus Bus(string user = "guest", string password = "guest", string host = "/") => new(new RabbitAddress(Address(), user, host), password);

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
        for (var i = 0; i < 30; i++) Assert.Equal(RabbitBus.MostFromQuorum, (await bus.Peek(queue, Shelf.Active, 0, RabbitBus.MostAtOnce, default)).Count);
        Assert.Equal(60, (await bus.Recount(queue, default)).Active);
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
}

using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Peekbus.Features.Ai;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Rabbit;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

public class SafetyTests
{
    private static BusEntity Built(string queue, string version, string policies = "[]") =>
        RabbitTopology.Build([JsonSerializer.Deserialize(queue, RabbitJson.Default.RabbitQueue)!], [], [], JsonSerializer.Deserialize(policies, RabbitJson.Default.ListRabbitPolicy)!, Version.Parse(version)).Single();

    [Theory]
    [InlineData("""{"name":"q","type":"quorum","arguments":{"x-delivery-limit":-1},"delivery_limit":3,"effective_policy_definition":{"delivery-limit":3}}""", "4.2.0", ReadCost.UsesDelivery, 3)]
    [InlineData("""{"name":"q","type":"quorum","arguments":{"x-delivery-limit":-1},"delivery_limit":-1,"effective_policy_definition":{}}""", "4.2.0", ReadCost.MarksRedelivered, 0)]
    [InlineData("""{"name":"q","type":"quorum","arguments":{},"delivery_limit":0}""", "4.2.0", ReadCost.UsesDelivery, 0)]
    [InlineData("""{"name":"q","type":"quorum","arguments":{},"effective_policy_definition":{"delivery-limit":5}}""", "3.13.0", ReadCost.UsesDelivery, 5)]
    [InlineData("""{"name":"q","type":"quorum","arguments":{},"effective_policy_definition":{}}""", "3.13.0", ReadCost.MarksRedelivered, 0)]
    [InlineData("""{"name":"q","type":"quorum","arguments":{}}""", "3.13.0", ReadCost.UsesDelivery, BusEntity.UnknownDeliveryLimit)]
    [InlineData("""{"name":"q","type":"quorum","arguments":{},"delivery_limit":3}""", "4.3.0", ReadCost.MarksRedelivered, 3)]
    public void The_limit_the_server_enforces_decides_what_a_read_costs(string queue, string version, ReadCost cost, long limit)
    {
        var entity = Built(queue, version);
        Assert.Equal((cost, limit), (entity.ReadCost, entity.DeliveryLimit));
    }

    [Fact]
    public void Slow_policy_patterns_share_one_time_limit()
    {
        List<RabbitQueue> queues = [.. Enumerable.Range(0, 200).Select(i => new RabbitQueue($"{new string('a', 60)}!{i}", "classic", 1, null))];
        List<RabbitPolicy> policies = [.. Enumerable.Range(0, 5).Select(i => new RabbitPolicy($"^(a+)+{i}$", "all", i, []))];
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        Assert.Equal(200, RabbitTopology.Build(queues, [], [], policies, new Version(4, 4)).Count);
        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds, 0, 5);
    }

    [Fact]
    public async Task A_server_cannot_make_one_listing_send_endless_requests()
    {
        var server = new FakeRabbit { PageCount = 200_000 };
        await using var bus = server.Bus();
        await Assert.ThrowsAsync<RabbitException>(() => bus.ListEntities(null, TestContext.Current.CancellationToken));
        Assert.InRange(server.Requests, 1, 10);
    }

    [Fact]
    public async Task An_answer_without_a_list_is_explained()
    {
        await using var bus = new FakeRabbit { Raw = "{}" }.Bus();
        await Assert.ThrowsAsync<RabbitException>(() => bus.ListEntities(null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_small_answer_that_unpacks_to_a_huge_one_is_refused()
    {
        using var packed = new MemoryStream();
        using (var zip = new GZipStream(packed, CompressionLevel.Fastest, true))
        {
            zip.Write("{\"rabbitmq_version\":\""u8);
            var filler = new byte[1 << 20];
            Array.Fill(filler, (byte)'a');
            for (var i = 0; i < 140; i++) zip.Write(filler);
            zip.Write("\"}"u8);
        }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var body = packed.ToArray();
        _ = Task.Run(async () =>
        {
            using var caller = await listener.AcceptTcpClientAsync();
            var stream = caller.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Encoding: gzip\r\nContent-Length: {body.Length}\r\n\r\n"));
            await stream.WriteAsync(body);
        }, TestContext.Current.CancellationToken);
        await using var bus = new RabbitBus(new RabbitAddress(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"), "shop", "/"), "right");
        var refused = await Assert.ThrowsAsync<RabbitException>(() => bus.Check(TestContext.Current.CancellationToken));
        Assert.Contains("larger than Peekbus accepts", refused.Message);
    }

    [Fact]
    public async Task Deeply_nested_headers_do_not_hide_a_queue()
    {
        var deep = string.Concat(Enumerable.Repeat("{\"a\":", 100)) + "1" + new string('}', 100);
        await using var bus = new FakeRabbit { Raw = $$$"""[{"payload_bytes":1,"redelivered":true,"exchange":"","routing_key":"q","payload":"YQ==","payload_encoding":"base64","properties":{"headers":{{{deep}}}}}]""" }.Bus();
        var queue = new BusEntity(EntityKind.Queue, "q") { Broker = Broker.RabbitMq, ReadCost = ReadCost.MarksRedelivered };
        Assert.Single(await bus.Peek(queue, Shelf.Active, 0, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Withdrawing_cloud_permission_reaches_every_window()
    {
        var folder = new AppFolder(Directory.CreateTempSubdirectory("peekbus-ai").FullName);
        var cloud = new AiModel(AiProvider.Claude, "c", "c", "Anthropic");
        AiSettings first = new(folder), second = new(folder);
        first.LetSend("shop", cloud.SendsTo, true);
        Assert.True(second.MaySend("shop", cloud));
        second.LetSend("shop", cloud.SendsTo, false);
        Assert.False(first.MaySend("shop", cloud));
        first.Model = cloud with { Id = "d" };
        Assert.False(new AiSettings(folder).MaySend("shop", cloud));
        Directory.Delete(folder.Root, true);
    }

    [Fact]
    public async Task Withdrawing_access_stops_an_answer_already_being_read()
    {
        var checks = 0;
        await using var tools = new BusTools(() => Interlocked.Increment(ref checks) == 1 ? [Connection.Sample] : [], _ => new SampleBus(TimeProvider.System), TimeProvider.System);
        using var asked = JsonDocument.Parse("""{"entity":"orders/billing"}""");
        var answer = await tools.Run("find_messages", asked.RootElement, TestContext.Current.CancellationToken);
        Assert.True(answer.Failed);
        Assert.Contains("No connection allows AI apps", answer.Text);
    }

    [Theory]
    [InlineData("shop.servicebus.windows.net", "cmVhbC1rZXk=", false)]
    [InlineData("shop.servicebus.windows.net", "SAS_KEY_VALUE", true)]
    [InlineData("localhost", "cmVhbC1rZXk=", true)]
    [InlineData("127.0.0.1:5673", "cmVhbC1rZXk=", true)]
    public void A_real_key_never_travels_unencrypted(string host, string key, bool isAllowed)
    {
        var text = $"Endpoint=sb://{host};SharedAccessKeyName=Root;SharedAccessKey={key};UseDevelopmentEmulator=true;";
        if (isAllowed) Assert.Equal(text, AzureBus.RefuseInClear(text));
        else Assert.Throws<FormatException>(() => AzureBus.RefuseInClear(text));
    }
}

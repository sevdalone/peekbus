using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Peekbus.Features.Rabbit;

namespace Peekbus.UnitTests;

internal sealed class FakeRabbit(string version = "4.4.2") : HttpMessageHandler
{
    private readonly List<string> _reads = [];
    public IReadOnlyList<string> Reads { get { lock (_reads) return [.. _reads]; } }
    public string Password { get; set; } = "right";
    public string MovesTo { get; set; } = "";
    public string? Raw { get; set; }
    public string Policies { get; set; } = "[]";
    public int PageCount { get; set; } = 1;
    private int _requests;
    public int Requests => _requests;

    public JsonArray Queues { get; } =
    [
        Queue("billing", "quorum", 42, """{"x-dead-letter-exchange":"failed","x-dead-letter-routing-key":"billing"}"""),
        Queue("billing.failed", "classic", 9),
        Queue("stock", "classic", 0),
        Queue("audit", "stream", 0),
        Queue("emails_error", "classic", 3),
        Queue("legacy-import", "classic", 7),
    ];

    private static readonly JsonArray Exchanges = Parse("""
        [{"name":"","type":"direct","internal":false},{"name":"amq.topic","type":"topic","internal":false},{"name":"orders","type":"topic","internal":false},
         {"name":"failed","type":"direct","internal":false},{"name":"everything","type":"fanout","internal":false},{"name":"unused","type":"headers","internal":false}]
        """);

    private static readonly JsonArray Bindings = Parse("""
        [{"source":"","destination":"billing","destination_type":"queue","routing_key":"billing","arguments":{}},
         {"source":"orders","destination":"billing","destination_type":"queue","routing_key":"order.placed","arguments":{}},
         {"source":"orders","destination":"billing","destination_type":"queue","routing_key":"order.changed","arguments":{}},
         {"source":"orders","destination":"stock","destination_type":"queue","routing_key":"order.#","arguments":{}},
         {"source":"orders","destination":"everything","destination_type":"exchange","routing_key":"#","arguments":{}},
         {"source":"everything","destination":"audit","destination_type":"queue","routing_key":"","arguments":{}},
         {"source":"failed","destination":"billing.failed","destination_type":"queue","routing_key":"billing","arguments":{}}]
        """);

    public FakeLine Line { get; } = new();
    public RabbitBus Bus(string password = "right") => new(new RabbitAddress(new Uri("http://localhost:15672/"), "shop", "/"), password, this, Line);

    public bool Drops { get; set; }
    public List<(string Exchange, JsonNode Message)> Sent { get; } = [];

    public FakeRabbit WithFailures(int count = 9)
    {
        Line.IsReachable = true;
        Line.Queues["billing.failed"] = [.. Enumerable.Range(1, count).Select(i => FakeLine.Dead(i, i % 4 == 0 ? "stock" : i == 7 ? "retired" : "billing"))];
        Line.Queues["billing"] = [];
        Line.Queues["stock"] = [];
        return this;
    }

    private JsonArray Counted()
    {
        foreach (var queue in Queues) if (Line.Queues.TryGetValue((string)queue!["name"]!, out var stored)) queue["messages_ready"] = stored.Count;
        return Queues;
    }

    private static JsonArray Parse(string json) => JsonNode.Parse(json)!.AsArray();
    private static JsonNode Queue(string name, string type, int ready, string arguments = "{}") => new JsonObject { ["name"] = name, ["type"] = type, ["messages_ready"] = type == "stream" ? null : ready, ["arguments"] = JsonNode.Parse(arguments) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        Interlocked.Increment(ref _requests);
        if (MovesTo.Length > 0) return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(MovesTo) } };
        if (Raw is not null) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Raw) };
        if (Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)) != $"shop:{Password}") return Answer("""{"error":"not_authorized","reason":"Not_Authorized"}""", HttpStatusCode.Unauthorized);
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/overview") return Answer($$"""{"rabbitmq_version":"{{version}}"}""");
        if (path == "/api/exchanges/%2F") return Page(Exchanges);
        if (path == "/api/queues/%2F") return Page(Counted());
        if (path == "/api/bindings/%2F") return Answer(Bindings.ToJsonString());
        if (path == "/api/policies/%2F") return Answer(Policies);
        if (request.Method == HttpMethod.Post && path.EndsWith("/get", StringComparison.Ordinal))
        {
            var name = Uri.UnescapeDataString(path.Split('/')[^2]);
            using var asked = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancel));
            Assert.Equal("ack_requeue_true", asked.RootElement.GetProperty("ackmode").GetString());
            Assert.InRange(asked.RootElement.GetProperty("count").GetInt32(), 1, 1000);
            lock (_reads) _reads.Add(name);
            var queue = Queues.Single(q => (string)q!["name"]! == name)!;
            if (Line.Queues.TryGetValue(name, out var stored))
                return Answer(new JsonArray([.. stored.Take(asked.RootElement.GetProperty("count").GetInt32()).Select(s => (JsonNode)new JsonObject
                {
                    ["payload_bytes"] = s.Body.Length, ["redelivered"] = true, ["exchange"] = s.Exchange, ["routing_key"] = s.RoutingKey, ["payload"] = Convert.ToBase64String(s.Body.AsSpan(0, Math.Min(s.Body.Length, RabbitBus.BodyLimit))), ["payload_encoding"] = "base64",
                    ["properties"] = JsonNode.Parse(RabbitTable.ToJson(s.Properties).GetRawText()),
                })]).ToJsonString());
            return Answer(new JsonArray([.. Enumerable.Range(1, Math.Min(asked.RootElement.GetProperty("count").GetInt32(), (int)queue["messages_ready"]!)).Select(i => (JsonNode)Message(name, i))]).ToJsonString());
        }
        if (request.Method == HttpMethod.Post && path.EndsWith("/publish", StringComparison.Ordinal))
        {
            var sent = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancel))!;
            Sent.Add((Uri.UnescapeDataString(path.Split('/')[^2]), sent));
            return Answer($$"""{"routed":{{(Drops ? "false" : "true")}}}""");
        }
        if (request.Method == HttpMethod.Delete && path.EndsWith("/contents", StringComparison.Ordinal))
        {
            var name = Uri.UnescapeDataString(path.Split('/')[^2]);
            if (Line.Queues.TryGetValue(name, out var purged)) purged.Clear();
            Queues.Single(q => (string)q!["name"]! == name)!["messages_ready"] = 0;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (request.Method == HttpMethod.Get && path.StartsWith("/api/queues/%2F/", StringComparison.Ordinal))
            return Answer(Counted().Single(q => (string)q!["name"]! == Uri.UnescapeDataString(path.Split('/')[^1]))!.ToJsonString());
        return Answer("""{"error":"Object Not Found","reason":"Not Found"}""", HttpStatusCode.NotFound);
    }

    private static JsonObject Message(string queue, int number)
    {
        var body = $$"""{"orderId":{{1000 + number}},"total":{{number * 7}},"currency":"EUR"}""";
        var died = queue is "billing.failed";
        var headers = died
            ? $$$"""{"tenant":"north","x-first-death-reason":"rejected","x-death":[{"count":1,"exchange":"orders","queue":"billing","reason":"rejected","routing-keys":["order.placed"],"time":{{{1_797_000_000 + number * 60}}}}]}"""
            : """{"tenant":"north"}""";
        return new JsonObject
        {
            ["payload_bytes"] = body.Length, ["redelivered"] = true, ["exchange"] = died ? "failed" : "orders", ["routing_key"] = died ? "billing" : "order.placed",
            ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(body)), ["payload_encoding"] = "base64",
            ["properties"] = new JsonObject { ["message_id"] = $"order-{number}", ["content_type"] = "application/json", ["timestamp"] = 1_797_000_000 + number, ["headers"] = JsonNode.Parse(headers) },
        };
    }

    private HttpResponseMessage Page(JsonArray items) => Answer($$"""{"items":{{items.ToJsonString()}},"page":1,"page_count":{{PageCount}}}""");
    private static HttpResponseMessage Answer(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

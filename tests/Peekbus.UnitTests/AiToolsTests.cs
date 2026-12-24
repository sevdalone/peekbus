using System.IO.Pipelines;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Peekbus.Features.Ai;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

public sealed class AiToolsTests
{
    private static readonly Connection Shop = new("1", "shop-prod", ConnectionKind.MicrosoftSignIn, "shop-prod.servicebus.windows.net");

    private static BusTools Tools(params Connection[] allowed) => new(() => allowed, _ => new SampleBus(TimeProvider.System), TimeProvider.System);

    private static async Task<JsonElement> Ask(BusTools tools, string tool, string arguments)
    {
        var answer = await tools.Run(tool, JsonDocument.Parse(arguments).RootElement, default);
        Assert.False(answer.Failed, answer.Text);
        return JsonDocument.Parse(answer.Text).RootElement;
    }

    private static async Task<string> Refused(BusTools tools, string tool, string arguments)
    {
        var answer = await tools.Run(tool, JsonDocument.Parse(arguments).RootElement, default);
        Assert.True(answer.Failed, answer.Text);
        return answer.Text;
    }

    private static async Task<string> Worst(BusTools tools) =>
        (await Ask(tools, "list_entities", """{"only_with_dead_letters":true}""")).GetProperty("entities")[0].GetProperty("entity").GetString()!;

    [Fact]
    public async Task Follows_a_failure_from_the_list_to_one_message()
    {
        await using var tools = Tools(Shop);
        var entity = await Worst(tools);
        var summary = await Ask(tools, "summarize_dead_letters", $$"""{"entity":"{{entity}}"}""");
        var top = summary.GetProperty("errors")[0];
        Assert.True(summary.GetProperty("read_all").GetBoolean());
        Assert.Equal(summary.GetProperty("messages_read").GetInt32(), summary.GetProperty("errors").EnumerateArray().Sum(e => e.GetProperty("count").GetInt32()));
        var error = top.GetProperty("error").GetString();
        var found = await Ask(tools, "find_messages", $$"""{"entity":"{{entity}}","error":"{{error}}","count":3}""");
        var messages = found.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(3, messages.Count);
        Assert.All(messages, m => Assert.Equal(error, m.GetProperty("error").GetString()));
        Assert.Equal(messages.Select(m => m.GetProperty("sequence").GetInt64()).OrderDescending(), messages.Select(m => m.GetProperty("sequence").GetInt64()));
        var sequence = messages[0].GetProperty("sequence").GetInt64();
        var one = await Ask(tools, "read_message", $$"""{"entity":"{{entity}}","sequence":{{sequence}}}""");
        Assert.Equal(sequence, one.GetProperty("sequence").GetInt64());
        Assert.NotEmpty(one.GetProperty("body").GetString()!);
    }

    [Fact]
    public async Task Namespaces_without_permission_stay_closed()
    {
        await using var none = Tools();
        Assert.Contains("No connection allows AI apps", await Refused(none, "list_namespaces", "{}"));
        Assert.Contains("No connection allows AI apps", await Refused(none, "list_entities", "{}"));
        await using var one = Tools(Shop);
        Assert.Contains("doesn’t let AI apps read shop-secret", await Refused(one, "list_entities", """{"namespace":"shop-secret"}"""));
        await using var two = Tools(Shop, Connection.Sample);
        Assert.Contains("Say which connection", await Refused(two, "list_entities", "{}"));
        await Ask(two, "list_entities", """{"namespace":"shop-prod"}""");
    }

    [Fact]
    public async Task Taking_permission_away_works_at_once()
    {
        IReadOnlyList<Connection> allowed = [Shop];
        await using var tools = new BusTools(() => allowed, _ => new SampleBus(TimeProvider.System), TimeProvider.System);
        await Ask(tools, "list_entities", "{}");
        allowed = [];
        await Refused(tools, "list_entities", "{}");
    }

    [Theory]
    [InlineData("find_messages", """{"entity":"nothing-like-this"}""", "Use list_entities")]
    [InlineData("find_messages", "{}", "Use list_entities")]
    [InlineData("purge", "{}", "There is no tool called purge")]
    [InlineData("find_messages", "[]", "Use list_entities")]
    public async Task Explains_what_went_wrong(string tool, string arguments, string expected)
    {
        await using var tools = Tools(Shop);
        Assert.Contains(expected, await Refused(tools, tool, arguments));
    }

    [Fact]
    public async Task Permission_is_off_until_given_and_is_remembered()
    {
        var home = Directory.CreateTempSubdirectory("peekbus-ai").FullName;
        try
        {
            var store = new ConnectionStore(new AppFolder(home), new NoSecrets(), _ => new SampleBus(TimeProvider.System));
            store.Keep(store.FromMicrosoftSignIn("shop-prod"));
            store.Keep(store.FromMicrosoftSignIn("shop-dev"));
            Assert.Equal(["Sample shop"], store.ReadableByAi().Select(c => c.Name));
            store.Change(store.Load()[0].Id, c => c with { AiMayRead = true });
            Assert.Equal(["shop-prod", "Sample shop"], store.ReadableByAi().Select(c => c.Name));
            Assert.Equal(["shop-prod", "shop-dev"], store.Load().Select(c => c.Name));
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    [Fact]
    public async Task Speaks_mcp_and_offers_only_reading()
    {
        await using var tools = Tools(Shop);
        var (toServer, toClient) = (new Pipe(), new Pipe());
        await using var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), McpHost.Options(tools));
        using var stop = new CancellationTokenSource();
        var running = server.RunAsync(stop.Token);
        await using (var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream())))
        {
            var offered = await client.ListToolsAsync();
            Assert.Equal(BusTools.All.Select(t => t.Name), offered.Select(t => t.Name));
            Assert.All(offered, t => Assert.True(t.ProtocolTool.Annotations!.ReadOnlyHint));
            Assert.Contains("only read", client.ServerInstructions);
            var answer = await client.CallToolAsync("list_entities", new Dictionary<string, object?> { ["filter"] = "bill" });
            Assert.NotEqual(true, answer.IsError);
            Assert.Contains("billing", Assert.IsType<TextContentBlock>(Assert.Single(answer.Content)).Text);
        }
        await stop.CancelAsync();
        await Task.WhenAny(running, Task.Delay(1_000));
    }

    private sealed class NoSecrets : ISecretStore
    {
        public void Save(string id, string secret) { }
        public string Read(string id) => "";
        public void Delete(string id) { }
    }

    [Fact]
    public async Task A_forgotten_namespace_leaves_nothing_behind()
    {
        var home = Directory.CreateTempSubdirectory("peekbus-forget").FullName;
        try
        {
            var store = new ConnectionStore(new AppFolder(home), new NoSecrets(), _ => new SampleBus(TimeProvider.System));
            var (first, second) = (store.FromMicrosoftSignIn("shop-one"), store.FromMicrosoftSignIn("shop-two"));
            store.Keep(first);
            store.Keep(second);
            await store.Cache(second.Connection, []);
            var writing = store.Cache(first.Connection, [.. Enumerable.Range(0, 5_000).Select(i => new BusEntity(EntityKind.Queue, $"queue-{i}"))]);
            store.Remove(first.Connection);
            await writing;
            await store.Cache(first.Connection, []);
            store.KeepScheduled(first.Connection, []);
            Assert.DoesNotContain(Directory.GetFiles(home), f => f.Contains(first.Connection.Id));
            File.WriteAllText(Path.Combine(home, "entities-old.json"), "[]");
            store.DeleteLeftovers();
            Assert.Equal([$"entities-{second.Connection.Id}.json"], Directory.GetFiles(home, "entities-*").Select(f => Path.GetFileName(f)));
            File.WriteAllText(Path.Combine(home, "connections.json"), "broken");
            store.DeleteLeftovers();
            Assert.Single(Directory.GetFiles(home, "entities-*"));
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using Peekbus.Features.Ai;
using Peekbus.Features.Bus;
using Peekbus.Features.Commands;
using Peekbus.Features.Connections;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

internal sealed class FakeServer : IDisposable
{
    private readonly HttpListener _listener = new();
    public Uri Address { get; }
    public List<(string Path, string Body)> Requests { get; } = [];

    public FakeServer(Func<string, string, (int Status, string Type, string Body)> answer)
    {
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}");
        }
        _listener.Prefixes.Add($"{Address}");
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext call;
                try
                {
                    call = await _listener.GetContextAsync();
                }
                catch (Exception closed) when (closed is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }
                var body = await new StreamReader(call.Request.InputStream).ReadToEndAsync();
                (int Status, string Type, string Body) reply;
                lock (Requests)
                {
                    Requests.Add((call.Request.Url!.AbsolutePath, body));
                    reply = answer(call.Request.Url.AbsolutePath, body);
                }
                call.Response.StatusCode = reply.Status;
                call.Response.ContentType = reply.Type;
                call.Response.OutputStream.Write(Encoding.UTF8.GetBytes(reply.Body));
                call.Response.Close();
            }
        });
    }

    public void Dispose() => _listener.Close();
}

internal sealed class MemorySecrets : ISecretStore
{
    private readonly Dictionary<string, string> _kept = [];
    public void Save(string id, string secret) => _kept[id] = secret;
    public string Read(string id) => _kept.TryGetValue(id, out var secret) ? secret : throw new SecretStoreException("Not found");
    public void Delete(string id) => _kept.Remove(id);
}

public sealed class AskTests : IDisposable
{
    private static readonly Uri Nobody = new("http://127.0.0.1:9");
    private static readonly IReadOnlyList<BusTool> Tools = [BusTools.All[2]];
    private readonly string _home = Directory.CreateTempSubdirectory("peekbus-ask").FullName;

    public void Dispose() => Directory.Delete(_home, true);

    private static string Lines(params string[] lines) => string.Join('\n', lines) + "\n";
    private static string Events(params string[] data) => string.Concat(data.Select(d => $"data: {d}\n\n"));

    private static string Typed(params string[] data) => string.Concat(data.Select(d =>
    {
        using var parsed = JsonDocument.Parse(d);
        return $"event: {parsed.RootElement.GetProperty("type").GetString()}\ndata: {d}\n\n";
    }));

    [Fact]
    public async Task Ollama_models_that_run_elsewhere_are_never_called_local()
    {
        using var server = new FakeServer((path, body) => (200, "application/json", path == "/api/tags"
            ? """{"models":[{"name":"qwen3:4b"},{"name":"big:cloud"},{"name":"renamed","remote_host":"https://ollama.com"},{"name":"hidden"},{"name":"no-tools"}]}"""
            : body.Contains("no-tools") ? """{"capabilities":["completion"]}"""
            : body.Contains("hidden") ? """{"capabilities":["tools"],"remote_model":"huge"}""" : """{"capabilities":["completion","tools"]}"""));
        var found = await new AiModels(new MemorySecrets(), server.Address, Nobody, Nobody).Find(TestContext.Current.CancellationToken);
        Assert.Equal(["qwen3:4b"], found.Where(m => m.IsLocal).Select(m => m.Id));
        Assert.Equal(["big:cloud", "renamed", "hidden"], found.Where(m => !m.IsLocal).Select(m => m.Id));
    }

    [Fact]
    public async Task Lm_studio_lists_only_models_trained_for_tools()
    {
        using var server = new FakeServer((_, _) => (200, "application/json",
            """{"models":[{"type":"llm","key":"a","display_name":"Model A","capabilities":{"trained_for_tool_use":true}},{"type":"llm","key":"b","display_name":"B","capabilities":{"trained_for_tool_use":false}},{"type":"embedding","key":"c","display_name":"C"}]}"""));
        var found = Assert.Single(await new AiModels(new MemorySecrets(), Nobody, server.Address, Nobody).Find(TestContext.Current.CancellationToken));
        Assert.Equal(("a", "Model A", true), (found.Id, found.Name, found.IsLocal));
    }

    [Fact]
    public async Task Ollama_streams_text_and_lookups()
    {
        using var server = new FakeServer((_, _) => (200, "application/x-ndjson", Lines(
            """{"message":{"role":"assistant","content":"","thinking":"hm"},"done":false}""",
            """{"message":{"role":"assistant","content":"Look"},"done":false}""",
            """{"message":{"role":"assistant","content":"ing","tool_calls":[{"function":{"name":"summarize_dead_letters","arguments":{"entity":"orders/billing"}}}]},"done":false}""",
            """{"message":{"role":"assistant","content":""},"done":true}""")));
        var pieces = new List<string>();
        var chat = new OllamaChat(new HttpClient(), server.Address, "qwen3:4b");
        var reply = await chat.Reply("Be brief", [new Turn.Asked("Why?")], Tools, pieces.Add, TestContext.Current.CancellationToken);
        Assert.Equal(("Looking", 2), (reply.Text, pieces.Count));
        var call = Assert.Single(reply.Calls);
        Assert.Equal("orders/billing", call.Arguments.GetProperty("entity").GetString());
        await chat.Reply("Be brief", [new Turn.Asked("Why?"), reply, new Turn.LookedUp([(call, new ToolAnswer("214 timeouts"))])], Tools, pieces.Add, TestContext.Current.CancellationToken);
        using var sent = JsonDocument.Parse(server.Requests[^1].Body);
        Assert.Equal(["system", "user", "assistant", "tool"], sent.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("214 timeouts", sent.RootElement.GetProperty("messages")[3].GetProperty("content").GetString());
        Assert.Equal(32_768, sent.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32());
    }

    [Fact]
    public async Task Lm_studio_lookups_arrive_in_pieces()
    {
        using var server = new FakeServer((_, _) => (200, "text/event-stream", Events(
            """{"choices":[{"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"c1","type":"function","function":{"name":"summarize_dead_letters","arguments":""}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"entity\":"}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"billing\"}"}}]}}]}""",
            """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""", "[DONE]")));
        var chat = new LmStudioChat(new HttpClient(), server.Address, "a");
        var reply = await chat.Reply("Be brief", [new Turn.Asked("Why?")], Tools, _ => { }, TestContext.Current.CancellationToken);
        var call = Assert.Single(reply.Calls);
        Assert.Equal(("c1", "summarize_dead_letters", "billing"), (call.Id, call.Name, call.Arguments.GetProperty("entity").GetString()));
    }

    [Fact]
    public async Task Claude_gets_its_own_blocks_back_unchanged()
    {
        var rounds = 0;
        using var server = new FakeServer((_, _) => (200, "text/event-stream", rounds++ == 0
            ? Typed("""{"type":"message_start","message":{"id":"m1","type":"message","role":"assistant","model":"claude-opus-5-6","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}}""",
                """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}""",
                """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-1"}}""",
                """{"type":"content_block_stop","index":0}""",
                """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"t1","name":"summarize_dead_letters","input":{}}}""",
                """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"entity\":\"billing\"}"}}""",
                """{"type":"content_block_stop","index":1}""",
                """{"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"output_tokens":5}}""",
                """{"type":"message_stop"}""")
            : Typed("""{"type":"message_start","message":{"id":"m2","type":"message","role":"assistant","model":"claude-opus-5-6","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}}""",
                """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
                """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Timeouts."}}""",
                """{"type":"content_block_stop","index":0}""",
                """{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":5}}""",
                """{"type":"message_stop"}""")));
        var chat = new ClaudeChat(new HttpClient(), server.Address, "test", "claude-opus-5-6");
        var first = await chat.Reply("Be brief", [new Turn.Asked("Why?")], Tools, _ => { }, TestContext.Current.CancellationToken);
        var call = Assert.Single(first.Calls);
        Assert.Equal("billing", call.Arguments.GetProperty("entity").GetString());
        var text = "";
        var second = await chat.Reply("Be brief", [new Turn.Asked("Why?"), first, new Turn.LookedUp([(call, new ToolAnswer("214", true))])], Tools, piece => text += piece, TestContext.Current.CancellationToken);
        Assert.Equal(("Timeouts.", "Timeouts."), (second.Text, text));
        using var sent = JsonDocument.Parse(server.Requests[^1].Body);
        var messages = sent.RootElement.GetProperty("messages");
        Assert.Equal("sig-1", messages[1].GetProperty("content")[0].GetProperty("signature").GetString());
        Assert.Equal("t1", messages[1].GetProperty("content")[1].GetProperty("id").GetString());
        Assert.Equal(("t1", true), (messages[2].GetProperty("content")[0].GetProperty("tool_use_id").GetString(), messages[2].GetProperty("content")[0].GetProperty("is_error").GetBoolean()));
        Assert.Equal("default", sent.RootElement.GetProperty("fallbacks").GetString());
        Assert.Equal("object", sent.RootElement.GetProperty("tools")[0].GetProperty("input_schema").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(401, "authentication_error", "didn’t accept the API key")]
    [InlineData(400, "invalid_request_error", "Anthropic refused the question")]
    public async Task Claude_errors_say_what_to_do(int status, string type, string expected)
    {
        using var server = new FakeServer((_, _) => (status, "application/json", $$$"""{"type":"error","error":{"type":"{{{type}}}","message":"no"}}"""));
        var chat = new ClaudeChat(new HttpClient(), server.Address, "test", "claude-opus-5-6");
        var failure = await Assert.ThrowsAsync<AiException>(() => chat.Reply("", [new Turn.Asked("Why?")], Tools, _ => { }, TestContext.Current.CancellationToken));
        Assert.Contains(expected, failure.Message);
    }

    [Fact]
    public async Task Claude_is_asked_again_when_it_is_busy()
    {
        var tries = 0;
        using var server = new FakeServer((_, _) => ++tries == 1 ? (529, "application/json", "{}") : (200, "text/event-stream", Typed(
            """{"type":"message_start","message":{"id":"m"}}""", """{"type":"something_new"}""",
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Fine."}}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"}}""")));
        var chat = new ClaudeChat(new HttpClient(), server.Address, "test", "claude-opus-5-6");
        Assert.Equal("Fine.", (await chat.Reply("", [new Turn.Asked("Why?")], Tools, _ => { }, TestContext.Current.CancellationToken)).Text);
        Assert.Equal(2, tries);
    }

    [Fact]
    public async Task Claude_models_come_from_the_key_with_the_default_first()
    {
        using var server = new FakeServer((_, _) => (200, "application/json", """{"data":[{"id":"claude-haiku-5-5","display_name":"Claude Haiku 5.5"},{"id":"claude-opus-5-6","display_name":"Claude Opus 5.6"}]}"""));
        var models = new AiModels(new MemorySecrets(), Nobody, Nobody, server.Address);
        models.SaveClaudeKey("test");
        var found = await models.Find(TestContext.Current.CancellationToken);
        Assert.Equal(["claude-opus-5-6", "claude-haiku-5-5"], found.Select(m => m.Id));
        Assert.All(found, m => Assert.False(m.IsLocal));
    }

    [Fact]
    public async Task A_local_app_that_stopped_is_named()
    {
        var chat = new OllamaChat(new HttpClient(), Nobody, "qwen3:4b");
        var failure = await Assert.ThrowsAsync<AiException>(() => chat.Reply("", [new Turn.Asked("Why?")], Tools, _ => { }, TestContext.Current.CancellationToken));
        Assert.StartsWith("Ollama isn’t answering", failure.Message);
    }

    [Fact]
    public void Permission_belongs_to_one_namespace_and_one_service()
    {
        var settings = new AiSettings(new AppFolder(_home));
        var claude = new AiModel(AiProvider.Claude, "claude-opus-5-6", "Claude", "Anthropic");
        var cloud = new AiModel(AiProvider.Ollama, "big:cloud", "big", "Ollama’s cloud service");
        Assert.False(settings.MaySend("shop", claude));
        settings.LetSend("shop", claude, true);
        var reread = new AiSettings(new AppFolder(_home));
        Assert.True(reread.MaySend("shop", claude));
        Assert.False(reread.MaySend("warehouse", claude));
        Assert.False(reread.MaySend("shop", cloud));
        Assert.True(reread.MaySend("warehouse", new AiModel(AiProvider.Ollama, "qwen3:4b", "qwen3:4b")));
        reread.LetSend("shop", claude, false);
        Assert.False(new AiSettings(new AppFolder(_home)).MaySend("shop", claude));
    }

    [Fact]
    public async Task The_key_stays_out_of_files()
    {
        var models = new AiModels(new MemorySecrets(), Nobody, Nobody, Nobody);
        Assert.False(models.HasClaudeKey);
        Assert.Empty(await models.Find(TestContext.Current.CancellationToken));
        models.SaveClaudeKey(" sk-test ");
        Assert.True(models.HasClaudeKey);
        models.ForgetClaudeKey();
        Assert.False(models.HasClaudeKey);
    }

    [Theory]
    [InlineData("why is billing failing", "why is billing failing")]
    [InlineData("ask which queue is worst", "which queue is worst")]
    [InlineData("billing timeouts since when?", "billing timeouts since when?")]
    public void Questions_go_to_the_ai(string text, string question) =>
        Assert.Equal(new Intent.Ask(question), IntentParser.Suggest(text, new CommandContext([], "", false))[0].Intent);

    [Theory]
    [InlineData("find billing?")]
    [InlineData("billing")]
    [InlineData("why")]
    public void Commands_and_names_do_not(string text) =>
        Assert.DoesNotContain(IntentParser.Suggest(text, new CommandContext([], "", false)), s => s.Intent is Intent.Ask { Question.Length: > 0 });

    [Fact]
    public async Task A_real_local_model_answers_when_asked_to()
    {
        if (Environment.GetEnvironmentVariable("PEEKBUS_REAL_OLLAMA") is not { Length: > 0 } model)
        {
            Assert.Skip("Set PEEKBUS_REAL_OLLAMA to a model name to run this.");
            return;
        }
        var models = new AiModels(new MemorySecrets(), AiModels.Ollama, Nobody, Nobody);
        var found = (await models.Find(TestContext.Current.CancellationToken)).Single(m => m.Id == model);
        var bus = new SampleBus(TimeProvider.System);
        var entities = await bus.ListEntities(null, TestContext.Current.CancellationToken);
        var ask = new AskViewModel(Connection.Sample, bus, entities, models, new AiSettings(new AppFolder(_home)) { Model = found }, TimeProvider.System, () => null, _ => { }, () => { }, () => { });
        await ask.AskNow("Why is orders/billing failing? Which error is most common?");
        var exchange = Assert.Single(ask.Exchanges);
        TestContext.Current.TestOutputHelper!.WriteLine($"{string.Join("\n", exchange.Lookups.Select(l => $"[{l.Title}] {l.Size}"))}\n{exchange.Answer}\n{exchange.Problem}");
        Assert.Empty(exchange.Problem);
        Assert.NotEmpty(exchange.Lookups);
        Assert.Contains("Timeout", exchange.Answer, StringComparison.OrdinalIgnoreCase);
    }
}

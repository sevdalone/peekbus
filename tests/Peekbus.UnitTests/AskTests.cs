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
    public List<System.Collections.Specialized.NameValueCollection> Headers { get; } = [];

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
                    Headers.Add(call.Request.Headers);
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

    private static readonly AiAddresses Offline = new(Nobody, Nobody, Nobody, Nobody, Nobody);
    private AiModels Models(AiAddresses addresses, ISecretStore? secrets = null) => new(secrets ?? new MemorySecrets(), new AppFolder(_home), addresses);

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
        var found = await Models(Offline with { Ollama = server.Address }).Find(TestContext.Current.CancellationToken);
        Assert.Equal(["qwen3:4b"], found.Where(m => m.IsLocal).Select(m => m.Id));
        Assert.Equal(["big:cloud", "renamed", "hidden"], found.Where(m => !m.IsLocal).Select(m => m.Id));
    }

    [Fact]
    public async Task Lm_studio_lists_only_models_trained_for_tools()
    {
        using var server = new FakeServer((_, _) => (200, "application/json",
            """{"models":[{"type":"llm","key":"a","display_name":"Model A","capabilities":{"trained_for_tool_use":true}},{"type":"llm","key":"b","display_name":"B","capabilities":{"trained_for_tool_use":false}},{"type":"embedding","key":"c","display_name":"C"}]}"""));
        var found = Assert.Single(await Models(Offline with { LmStudio = server.Address }).Find(TestContext.Current.CancellationToken));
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
        var chat = Models(Offline with { LmStudio = server.Address }).Connect(new AiModel(AiProvider.LmStudio, "a", "a"));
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
        var chat = new ClaudeChat(new CloudCall(new HttpClient(), AiProvider.Claude, server.Address, "test", "Anthropic"), "claude-opus-5-6");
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
        var chat = new ClaudeChat(new CloudCall(new HttpClient(), AiProvider.Claude, server.Address, "test", "Anthropic"), "claude-opus-5-6");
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
        var chat = new ClaudeChat(new CloudCall(new HttpClient(), AiProvider.Claude, server.Address, "test", "Anthropic"), "claude-opus-5-6");
        Assert.Equal("Fine.", (await chat.Reply("", [new Turn.Asked("Why?")], Tools, _ => { }, TestContext.Current.CancellationToken)).Text);
        Assert.Equal(2, tries);
    }

    [Fact]
    public async Task Claude_models_come_from_the_key_with_the_default_first()
    {
        using var server = new FakeServer((_, _) => (200, "application/json", """{"data":[{"id":"claude-haiku-5-5","display_name":"Claude Haiku 5.5"},{"id":"claude-opus-5-6","display_name":"Claude Opus 5.6"}]}"""));
        var models = Models(Offline with { Claude = server.Address });
        await models.Save(new AiService(AiProvider.Claude, "", []), "test", TestContext.Current.CancellationToken);
        var found = await models.Find(TestContext.Current.CancellationToken);
        Assert.Equal(["claude-opus-5-6", "claude-haiku-5-5"], found.Select(m => m.Id));
        Assert.All(found, m => Assert.False(m.IsLocal));
    }

    [Fact]
    public void App_setups_survive_spaces_and_windows_paths()
    {
        foreach (var app in AiApp.For("/Applications/My Apps/Peekbus").Where(a => !a.Text.StartsWith('{')))
            Assert.EndsWith("\"/Applications/My Apps/Peekbus\" mcp", app.Text);
        foreach (var app in AiApp.For(@"C:\Tools\Peekbus.exe").Where(a => a.Text.StartsWith('{')))
        {
            using var settings = JsonDocument.Parse(app.Text);
            Assert.Equal(@"C:\Tools\Peekbus.exe", settings.RootElement.GetProperty("mcpServers").GetProperty("peekbus").GetProperty("command").GetString());
        }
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
        settings.LetSend("shop", claude.SendsTo, true);
        var reread = new AiSettings(new AppFolder(_home));
        Assert.True(reread.MaySend("shop", claude));
        Assert.False(reread.MaySend("warehouse", claude));
        Assert.False(reread.MaySend("shop", cloud));
        Assert.True(reread.MaySend("warehouse", new AiModel(AiProvider.Ollama, "qwen3:4b", "qwen3:4b")));
        reread.LetSend("shop", claude.SendsTo, false);
        Assert.False(new AiSettings(new AppFolder(_home)).MaySend("shop", claude));
    }

    [Fact]
    public async Task The_key_stays_out_of_files()
    {
        using var server = new FakeServer((_, _) => (200, "application/json", """{"data":[]}"""));
        var secrets = new MemorySecrets();
        var models = Models(Offline with { OpenAi = server.Address }, secrets);
        Assert.Null(models.Saved(AiProvider.OpenAi));
        Assert.Empty(await models.Find(TestContext.Current.CancellationToken));
        await models.Save(new AiService(AiProvider.OpenAi, "", []), "sk-secret", TestContext.Current.CancellationToken);
        Assert.Equal("Bearer sk-secret", server.Headers[^1]["Authorization"]);
        Assert.NotNull(Models(Offline, secrets).Saved(AiProvider.OpenAi));
        Assert.All(Directory.GetFiles(_home), f => Assert.DoesNotContain("sk-secret", File.ReadAllText(f)));
        models.Forget(AiProvider.OpenAi);
        Assert.Null(Models(Offline, secrets).Saved(AiProvider.OpenAi));
        Assert.Throws<SecretStoreException>(() => secrets.Read("ai-openai-key"));
    }

    [Fact]
    public void A_claude_key_from_an_earlier_version_still_works()
    {
        var secrets = new MemorySecrets();
        secrets.Save("ai-claude-key", "old");
        Assert.NotNull(Models(Offline, secrets).Saved(AiProvider.Claude));
    }

    [Theory]
    [InlineData(401, """{"error":{"message":"no"}}""", true)]
    [InlineData(400, """[{"error":{"code":400,"message":"API key not valid. Please pass a valid API key."}}]""", true)]
    [InlineData(404, "nothing here", false)]
    public async Task A_refused_key_is_not_saved(int status, string body, bool isRefused)
    {
        using var server = new FakeServer((_, _) => (status, "application/json", body));
        var models = Models(Offline with { Gemini = server.Address });
        var failure = await Record.ExceptionAsync(() => models.Save(new AiService(AiProvider.Gemini, "", []), "k", TestContext.Current.CancellationToken));
        Assert.Equal((isRefused, isRefused), (failure is AiException, models.Saved(AiProvider.Gemini) is null));
    }

    [Fact]
    public async Task Openai_lists_only_models_that_chat()
    {
        using var server = new FakeServer((_, _) => (200, "application/json",
            """{"data":[{"id":"gpt-old","created":1},{"id":"gpt-new","created":3},{"id":"gpt-6.3-astra","created":2},{"id":"gpt-new-2026-01-02","created":3},{"id":"gpt-audio-1.5","created":4},{"id":"text-embedding-9","created":5}]}"""));
        var models = Models(Offline with { OpenAi = server.Address });
        await models.Save(new AiService(AiProvider.OpenAi, "", []), "k", TestContext.Current.CancellationToken);
        Assert.Equal(["gpt-6.3-astra", "gpt-new", "gpt-old"], (await models.Find(TestContext.Current.CancellationToken)).Select(m => m.Id));
    }

    [Fact]
    public async Task Openai_gets_its_own_items_back_and_stores_nothing()
    {
        var rounds = 0;
        using var server = new FakeServer((_, _) => (200, "text/event-stream", rounds++ == 0
            ? Typed("""{"type":"response.output_item.done","item":{"type":"reasoning","id":"r1","summary":[],"encrypted_content":"sealed"}}""",
                """{"type":"response.output_item.done","item":{"type":"function_call","id":"f1","call_id":"c1","name":"summarize_dead_letters","arguments":"{\"entity\":\"billing\"}"}}""",
                """{"type":"response.completed","response":{}}""")
            : Typed("""{"type":"response.output_text.delta","delta":"Time"}""", """{"type":"response.output_text.delta","delta":"outs."}""",
                """{"type":"response.output_item.done","item":{"type":"message","id":"m1","role":"assistant","content":[{"type":"output_text","text":"Timeouts."}]}}""",
                """{"type":"response.completed","response":{}}""")));
        var chat = new ResponsesChat(new CloudCall(new HttpClient(), AiProvider.AzureOpenAi, new Uri(server.Address, "/openai/v1/"), "k", "Azure"), "shop-gpt");
        var first = await chat.Reply("Be brief", [new Turn.Asked("Why?")], Tools, _ => { }, TestContext.Current.CancellationToken);
        var call = Assert.Single(first.Calls);
        Assert.Equal(("c1", "billing"), (call.Id, call.Arguments.GetProperty("entity").GetString()));
        var text = "";
        var second = await chat.Reply("Be brief", [new Turn.Asked("Why?"), first, new Turn.LookedUp([(call, new ToolAnswer("214"))])], Tools, piece => text += piece, TestContext.Current.CancellationToken);
        Assert.Equal(("Timeouts.", "Timeouts."), (second.Text, text));
        Assert.Equal(("/openai/v1/responses", "k", null), (server.Requests[^1].Path, server.Headers[^1]["api-key"], server.Headers[^1]["Authorization"]));
        using var sent = JsonDocument.Parse(server.Requests[^1].Body);
        Assert.False(sent.RootElement.GetProperty("store").GetBoolean());
        var input = sent.RootElement.GetProperty("input");
        Assert.Equal("sealed", input[1].GetProperty("encrypted_content").GetString());
        Assert.Equal(("function_call_output", "c1", "214"), (input[3].GetProperty("type").GetString(), input[3].GetProperty("call_id").GetString(), input[3].GetProperty("output").GetString()));
    }

    [Theory]
    [InlineData("""{"type":"response.failed","response":{"error":{"message":"broken"}}}""", "stopped: broken")]
    [InlineData("""{"type":"error","error":{"type":"too_many_requests","message":"full"}}""", "stopped: full")]
    [InlineData("""{"type":"response.incomplete","response":{"incomplete_details":{"reason":"content_filter"}}}""", "declined")]
    [InlineData("""{"type":"response.incomplete","response":{"incomplete_details":{"reason":"max_output_tokens"}}}""", "before it finished")]
    [InlineData("""{"type":"response.output_text.delta","delta":"Half"}""", "before it finished")]
    public async Task An_openai_answer_that_breaks_off_is_an_error(string last, string expected)
    {
        using var server = new FakeServer((_, _) => (200, "text/event-stream", Typed(last)));
        var chat = new ResponsesChat(new CloudCall(new HttpClient(), AiProvider.OpenAi, server.Address, "k", "OpenAI"), "gpt-6.3-astra");
        var failure = await Assert.ThrowsAsync<AiException>(() => chat.Reply("", [new Turn.Asked("Why?")], Tools, _ => { }, TestContext.Current.CancellationToken));
        Assert.Contains(expected, failure.Message);
    }

    [Fact]
    public async Task Gemini_gets_its_signature_back_and_calls_sharing_an_index_stay_apart()
    {
        using var server = new FakeServer((path, _) => path.EndsWith("models") ? (200, "application/json", """{"data":[{"id":"models/gemini-helium"}]}""") : (200, "text/event-stream", Events(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"a","type":"function","extra_content":{"google":{"thought_signature":"sig"}},"function":{"name":"summarize_dead_letters","arguments":"{\"entity\":\"billing\"}"}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"b","type":"function","function":{"name":"summarize_dead_letters","arguments":"{\"entity\":\"audit\"}"}}]},"finish_reason":"tool_calls"}]}""", "[DONE]")));
        var models = Models(Offline with { Gemini = server.Address });
        await models.Save(new AiService(AiProvider.Gemini, "", []), "k", TestContext.Current.CancellationToken);
        var chat = models.Connect(Assert.Single(await models.Find(TestContext.Current.CancellationToken)));
        var first = await chat.Reply("", [new Turn.Asked("Why?")], Tools, _ => { }, TestContext.Current.CancellationToken);
        Assert.Equal(["billing", "audit"], first.Calls.Select(c => c.Arguments.GetProperty("entity").GetString()));
        await chat.Reply("", [new Turn.Asked("Why?"), first, new Turn.LookedUp([.. first.Calls.Select(c => (c, new ToolAnswer("1")))])], Tools, _ => { }, TestContext.Current.CancellationToken);
        using var sent = JsonDocument.Parse(server.Requests[^1].Body);
        Assert.Equal("gemini-helium", sent.RootElement.GetProperty("model").GetString());
        var calls = sent.RootElement.GetProperty("messages")[2].GetProperty("tool_calls");
        Assert.Equal("sig", calls[0].GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
        Assert.False(calls[1].TryGetProperty("extra_content", out _));
    }

    [Fact]
    public async Task Another_service_needs_no_key_and_answers_only_from_the_address_that_was_allowed()
    {
        using var server = new FakeServer((path, _) => path == "/v1/models" ? (404, "text/plain", "") : (200, "text/event-stream", Events("""{"choices":[{"delta":{"content":"Fine."},"finish_reason":"stop"}]}""")));
        var models = Models(Offline);
        await models.Save(new AiService(AiProvider.Other, $"{server.Address}v1/", ["large", "small"]), "", TestContext.Current.CancellationToken);
        var found = await Models(Offline).Find(TestContext.Current.CancellationToken);
        Assert.Equal(["large", "small"], found.Select(m => m.Id));
        Assert.All(found, m => Assert.False(m.IsLocal));
        Assert.Equal("Fine.", (await Models(Offline).Connect(found[0]).Reply("", [new Turn.Asked("Why?")], Tools, _ => { }, TestContext.Current.CancellationToken)).Text);
        Assert.Equal("/v1/chat/completions", server.Requests[^1].Path);
        Assert.Null(server.Headers[^1]["Authorization"]);
        Assert.Throws<AiException>(() => models.Connect(found[0] with { SendsTo = "elsewhere.example" }));
    }

    [Theory]
    [InlineData(AiProvider.AzureOpenAi, "https://shop.openai.azure.com/openai/deployments/x?api-version=1", "https://shop.openai.azure.com/openai/v1/")]
    [InlineData(AiProvider.Other, " https://openrouter.ai/api/v1/chat/completions ", "https://openrouter.ai/api/v1/")]
    [InlineData(AiProvider.Other, "http://localhost:8080/v1", "http://localhost:8080/v1/")]
    [InlineData(AiProvider.Other, "http://gateway.example/v1", null)]
    [InlineData(AiProvider.Other, "https://user:pass@gateway.example/v1", null)]
    [InlineData(AiProvider.Other, "openrouter.ai", null)]
    public void Addresses_are_tidied_and_must_be_safe(AiProvider provider, string typed, string? expected) =>
        Assert.Equal(expected, CloudService.ReadAddress(provider, typed)?.AbsoluteUri);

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
        var models = Models(AiAddresses.Real);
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

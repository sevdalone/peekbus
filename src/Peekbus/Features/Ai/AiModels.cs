using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Peekbus.Platform;

namespace Peekbus.Features.Ai;

public sealed record AiAddresses(Uri Ollama, Uri LmStudio, Uri Claude, Uri OpenAi, Uri Gemini)
{
    public static readonly AiAddresses Real = new(new("http://127.0.0.1:11434"), new("http://127.0.0.1:1234"), new("https://api.anthropic.com"),
        new("https://api.openai.com/v1/"), new("https://generativelanguage.googleapis.com/v1beta/openai/"));
}

public sealed partial class AiModels(ISecretStore secrets, AppFolder folder, AiAddresses addresses) : IAiModels
{
    private const string FileName = "ai-services.json";
    private const string OllamaCloud = "Ollama’s cloud service";
    private static readonly TimeSpan LookFor = TimeSpan.FromSeconds(3);
    private static readonly AiModel BestClaude = new(AiProvider.Claude, "claude-opus-5-6", "Claude Opus 5.6", "Anthropic");
    private static readonly AiModel BestOpenAi = new(AiProvider.OpenAi, "gpt-6.3-astra", "gpt-6.3-astra", "OpenAI");
    private static readonly AiModel BestGemini = new(AiProvider.Gemini, "gemini-helium", "gemini-helium", "Google");

    private readonly HttpClient _local = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(1) }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _remote = new(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly ConcurrentDictionary<AiProvider, string> _keys = [];
    private readonly Lock _gate = new();
    private IReadOnlyList<AiService>? _services;

    private IReadOnlyList<AiService> Services
    {
        get
        {
            lock (_gate) return _services ??= folder.Read(FileName, AiJson.Default.AiServices)?.All ?? FindEarlierKey();
        }
    }

    private IReadOnlyList<AiService> FindEarlierKey()
    {
        try
        {
            return Key(AiProvider.Claude).Length > 0 ? [new AiService(AiProvider.Claude, "", [])] : [];
        }
        catch (SecretStoreException)
        {
            return [];
        }
    }

    public AiService? Saved(AiProvider provider) => Services.FirstOrDefault(s => s.Provider == provider);

    public async Task Save(AiService service, string key, CancellationToken cancel)
    {
        await Call(service, key).Check(ListPath(service.Provider), cancel);
        if (key.Length > 0) secrets.Save(KeyId(service.Provider), key);
        else secrets.Delete(KeyId(service.Provider));
        _keys[service.Provider] = key;
        Keep([.. Services.Where(s => s.Provider != service.Provider), service]);
    }

    public void Forget(AiProvider provider)
    {
        secrets.Delete(KeyId(provider));
        _keys.TryRemove(provider, out _);
        Keep([.. Services.Where(s => s.Provider != provider)]);
    }

    private void Keep(IReadOnlyList<AiService> services)
    {
        lock (_gate) folder.Write(FileName, new AiServices(_services = services), AiJson.Default.AiServices);
    }

    private static string KeyId(AiProvider provider) => $"ai-{provider.ToString().ToLowerInvariant()}-key";

    private string Key(AiProvider provider) => _keys.TryGetValue(provider, out var known) ? known : _keys[provider] = secrets.Read(KeyId(provider));

    private static string ListPath(AiProvider provider) => provider == AiProvider.Claude ? "v1/models?limit=100" : "models";

    private static string SendsTo(AiService service) => service.Address.Length > 0 ? new Uri(service.Address).Authority : CloudService.Of(service.Provider).Company;

    private CloudCall Call(AiService service, string key) => new(service.Address.Length > 0 && new Uri(service.Address).IsLoopback ? _local : _remote, service.Provider, service.Provider switch
    {
        AiProvider.Claude => addresses.Claude,
        AiProvider.OpenAi => addresses.OpenAi,
        AiProvider.Gemini => addresses.Gemini,
        _ => new Uri(service.Address),
    }, key, SendsTo(service));

    public async Task<IReadOnlyList<AiModel>> Find(CancellationToken cancel)
    {
        var found = await Task.WhenAll([Quietly(FindOllama, cancel), Quietly(FindLmStudio, cancel), .. Services.OrderBy(s => s.Provider).Select(s => FindCloud(s, cancel))]);
        return [.. found.SelectMany(f => f).OrderByDescending(m => m.IsLocal)];
    }

    public IChatModel Connect(AiModel model)
    {
        if (model.Provider == AiProvider.Ollama) return new OllamaChat(_local, addresses.Ollama, model.Id);
        if (model.Provider == AiProvider.LmStudio)
            return new CompletionsChat(model.Id, "LM Studio", (body, cancel) => Stream(_local, new Uri(addresses.LmStudio, "/v1/chat/completions"), body, "LM Studio", cancel));
        if (Saved(model.Provider) is not { } service || SendsTo(service) != model.SendsTo) throw new AiException($"{model.Name} isn’t set up any more. Choose another model.");
        CloudCall cloud;
        try
        {
            cloud = Call(service, KeyOf(service));
        }
        catch (SecretStoreException)
        {
            throw new AiException($"Peekbus can’t read the key for {model.SendsTo} from the keychain. Unlock it and ask again, or forget the key under Model settings and add it again.");
        }
        return model.Provider switch
        {
            AiProvider.Claude => new ClaudeChat(cloud, model.Id),
            AiProvider.OpenAi or AiProvider.AzureOpenAi => new ResponsesChat(cloud, model.Id),
            _ => new CompletionsChat(model.Id, model.SendsTo, (body, cancel) => cloud.Stream("chat/completions", body, cancel)),
        };
    }

    private string KeyOf(AiService service)
    {
        try
        {
            return Key(service.Provider);
        }
        catch (SecretStoreException) when (!CloudService.Of(service.Provider).NeedsKey)
        {
            return "";
        }
    }

    private static async Task<IReadOnlyList<AiModel>> Quietly(Func<CancellationToken, Task<IReadOnlyList<AiModel>>> find, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(LookFor);
        try
        {
            return await find(limit.Token);
        }
        catch (Exception absent) when (!cancel.IsCancellationRequested && absent is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidOperationException)
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<AiModel>> FindOllama(CancellationToken cancel)
    {
        using var list = JsonDocument.Parse(await _local.GetStringAsync(new Uri(addresses.Ollama, "/api/tags"), cancel));
        var models = list.RootElement.GetProperty("models").EnumerateArray().Select(m => (Name: m.GetProperty("name").GetString()!, IsRemote: IsRemote(m))).ToList();
        var checkedModels = await Task.WhenAll(models.Select(async m =>
        {
            using var answer = await _local.PostAsync(new Uri(addresses.Ollama, "/api/show"), Json(new JsonObject { ["model"] = m.Name }), cancel);
            if (!answer.IsSuccessStatusCode) return null;
            using var details = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(cancel));
            var canLookUp = details.RootElement.TryGetProperty("capabilities", out var can) && can.EnumerateArray().Any(c => c.GetString() == "tools");
            var isRemote = m.IsRemote || IsRemote(details.RootElement) || m.Name.EndsWith("cloud", StringComparison.OrdinalIgnoreCase);
            return canLookUp ? new AiModel(AiProvider.Ollama, m.Name, m.Name, isRemote ? OllamaCloud : "") : null;
        }));
        return [.. checkedModels.OfType<AiModel>()];
    }

    private static bool IsRemote(JsonElement model) =>
        new[] { "remote_host", "remote_model" }.Any(name => model.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()!.Length > 0);

    private async Task<IReadOnlyList<AiModel>> FindLmStudio(CancellationToken cancel)
    {
        using var list = JsonDocument.Parse(await _local.GetStringAsync(new Uri(addresses.LmStudio, "/api/v1/models"), cancel));
        return [.. list.RootElement.GetProperty("models").EnumerateArray()
            .Where(m => m.TryGetProperty("capabilities", out var can) && can.TryGetProperty("trained_for_tool_use", out var tools) && tools.ValueKind == JsonValueKind.True)
            .Select(m => new AiModel(AiProvider.LmStudio, m.GetProperty("key").GetString()!, m.GetProperty("display_name").GetString()!))];
    }

    private async Task<IReadOnlyList<AiModel>> FindCloud(AiService service, CancellationToken cancel)
    {
        if (service.Models.Count > 0) return [.. service.Models.Select(m => new AiModel(service.Provider, m, m, SendsTo(service)))];
        var best = service.Provider switch { AiProvider.Claude => BestClaude, AiProvider.OpenAi => BestOpenAi, _ => BestGemini };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(LookFor);
            var list = await Call(service, Key(service.Provider)).List(ListPath(service.Provider), limit.Token);
            var models = list.EnumerateArray().OrderByDescending(m => m.TryGetProperty("created", out var created) && created.ValueKind == JsonValueKind.Number ? created.GetInt64() : 0)
                .Select(m => (Id: m.GetProperty("id").GetString()!.Replace("models/", "", StringComparison.Ordinal), Name: m.TryGetProperty("display_name", out var name) ? name.GetString() : null))
                .Where(m => service.Provider == AiProvider.Claude || (ChatModel().IsMatch(m.Id) && !OtherKinds().IsMatch(m.Id)))
                .Select(m => new AiModel(service.Provider, m.Id, m.Name ?? m.Id, best.SendsTo)).Distinct().ToList();
            return models.Count == 0 ? [best] : [.. models.OrderByDescending(m => m.Id == best.Id)];
        }
        catch (Exception failure) when (!cancel.IsCancellationRequested
            && failure is HttpRequestException or OperationCanceledException or JsonException or IOException or KeyNotFoundException or InvalidOperationException or SecretStoreException)
        {
            return [best];
        }
    }

    [GeneratedRegex(@"^(gpt-|gemini-|o\d)")]
    private static partial Regex ChatModel();

    [GeneratedRegex(@"audio|realtime|image|tts|transcribe|translate|instruct|search|embedding|live|robotics|computer-use|deep-research|^gpt-3|-\d{4}-\d{2}-\d{2}$")]
    private static partial Regex OtherKinds();

    internal static StringContent Json(JsonNode body) => new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    internal static async Task<StreamReader> Stream(HttpClient http, Uri address, JsonNode body, string app, CancellationToken cancel)
    {
        HttpResponseMessage answer;
        try
        {
            answer = await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, address) { Content = Json(body) }, HttpCompletionOption.ResponseHeadersRead, cancel);
        }
        catch (HttpRequestException)
        {
            throw new AiException($"{app} isn’t answering. Check that it is running, then ask again.");
        }
        if (answer.IsSuccessStatusCode) return new StreamReader(await answer.Content.ReadAsStreamAsync(cancel));
        var problem = await answer.Content.ReadAsStringAsync(cancel);
        throw new AiException(answer.StatusCode == HttpStatusCode.Unauthorized
            ? $"{app} asks for an access token, which Peekbus doesn’t support yet. Turn that setting off in {app}."
            : $"{app} refused the question: {(problem.Length > 300 ? problem[..300] : problem)}");
    }

    internal static JsonNode Describe(IReadOnlyList<BusTool> tools) => new JsonArray([.. tools.Select(t => (JsonNode)new JsonObject
    {
        ["type"] = "function",
        ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = JsonNode.Parse(t.Schema) },
    })]);

    internal static JsonElement ParseArguments(string text)
    {
        try
        {
            using var parsed = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
            return parsed.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }
}

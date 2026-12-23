using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Peekbus.Platform;

namespace Peekbus.Features.Ai;

public sealed class AiModels(ISecretStore secrets, Uri ollama, Uri lmStudio, Uri claude) : IAiModels
{
    public static readonly Uri Ollama = new("http://127.0.0.1:11434");
    public static readonly Uri LmStudio = new("http://127.0.0.1:1234");
    public static readonly Uri Claude = new("https://api.anthropic.com");

    private const string ClaudeKeyId = "ai-claude-key";
    private const string DefaultClaude = "claude-opus-5-6";
    private const string Anthropic = "Anthropic";
    private const string OllamaCloud = "Ollama’s cloud service";
    private static readonly TimeSpan LookFor = TimeSpan.FromSeconds(3);

    private readonly HttpClient _local = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(1) }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _remote = new(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
    private string? _claudeKey;

    public bool HasClaudeKey => ClaudeKey.Length > 0;

    private string ClaudeKey
    {
        get
        {
            if (_claudeKey is { } known) return known;
            try
            {
                return _claudeKey = secrets.Read(ClaudeKeyId);
            }
            catch (SecretStoreException)
            {
                return _claudeKey = "";
            }
        }
    }

    public void SaveClaudeKey(string key)
    {
        secrets.Save(ClaudeKeyId, key.Trim());
        _claudeKey = key.Trim();
    }

    public void ForgetClaudeKey()
    {
        secrets.Delete(ClaudeKeyId);
        _claudeKey = "";
    }

    public async Task<IReadOnlyList<AiModel>> Find(CancellationToken cancel)
    {
        var found = await Task.WhenAll(Quietly(FindOllama, cancel), Quietly(FindLmStudio, cancel), FindClaude(cancel));
        return [.. found.SelectMany(f => f).OrderByDescending(m => m.IsLocal)];
    }

    public IChatModel Connect(AiModel model) => model.Provider switch
    {
        AiProvider.Ollama => new OllamaChat(_local, ollama, model.Id),
        AiProvider.LmStudio => new LmStudioChat(_local, lmStudio, model.Id),
        _ => new ClaudeChat(_remote, claude, ClaudeKey, model.Id),
    };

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
        using var list = JsonDocument.Parse(await _local.GetStringAsync(new Uri(ollama, "/api/tags"), cancel));
        var models = list.RootElement.GetProperty("models").EnumerateArray().Select(m => (Name: m.GetProperty("name").GetString()!, IsRemote: IsRemote(m))).ToList();
        var checkedModels = await Task.WhenAll(models.Select(async m =>
        {
            using var answer = await _local.PostAsync(new Uri(ollama, "/api/show"), Json(new JsonObject { ["model"] = m.Name }), cancel);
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
        using var list = JsonDocument.Parse(await _local.GetStringAsync(new Uri(lmStudio, "/api/v1/models"), cancel));
        return [.. list.RootElement.GetProperty("models").EnumerateArray()
            .Where(m => m.TryGetProperty("capabilities", out var can) && can.TryGetProperty("trained_for_tool_use", out var tools) && tools.ValueKind == JsonValueKind.True)
            .Select(m => new AiModel(AiProvider.LmStudio, m.GetProperty("key").GetString()!, m.GetProperty("display_name").GetString()!))];
    }

    private async Task<IReadOnlyList<AiModel>> FindClaude(CancellationToken cancel)
    {
        if (!HasClaudeKey) return [];
        AiModel[] fallback = [new(AiProvider.Claude, DefaultClaude, "Claude Opus 5.6", Anthropic)];
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(LookFor);
            var models = (await ClaudeChat.List(_remote, claude, ClaudeKey, limit.Token)).Select(m => new AiModel(AiProvider.Claude, m.Id, m.Name, Anthropic)).ToList();
            return models.Count == 0 ? fallback : [.. models.OrderByDescending(m => m.Id == DefaultClaude)];
        }
        catch (Exception failure) when (!cancel.IsCancellationRequested && failure is HttpRequestException or OperationCanceledException or JsonException or IOException or KeyNotFoundException)
        {
            return fallback;
        }
    }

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

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Peekbus.Features.Ai;

internal sealed class ClaudeChat(HttpClient http, Uri address, string key, string model) : IChatModel
{
    private const int MostTokens = 32_000;
    private const int MostTries = 3;
    private const string Version = "2026-10-21";
    private const string Fallback = "server-side-fallback-2026-07-01";
    private const string Data = "data:";
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(20);

    public async Task<Turn.Replied> Reply(string instructions, IReadOnlyList<Turn> turns, IReadOnlyList<BusTool> tools, Action<string> onText, CancellationToken cancel)
    {
        var body = new JsonObject
        {
            ["model"] = model, ["max_tokens"] = MostTokens, ["stream"] = true, ["system"] = instructions,
            ["cache_control"] = new JsonObject { ["type"] = "ephemeral" }, ["fallbacks"] = "default",
            ["tools"] = new JsonArray([.. tools.Select(t => (JsonNode)new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = JsonNode.Parse(t.Schema) })]),
            ["messages"] = new JsonArray([.. turns.Select(Describe)]),
        }.ToJsonString();
        using var answer = await Send(() => Request(HttpMethod.Post, address, "/v1/messages", key, body), cancel);
        using var stream = new StreamReader(await answer.Content.ReadAsStreamAsync(cancel));
        var blocks = new SortedDictionary<int, JsonObject>();
        var inputs = new Dictionary<int, StringBuilder>();
        var stop = "";
        while (await stream.ReadLineAsync(cancel) is { } line)
        {
            if (!line.StartsWith(Data, StringComparison.Ordinal)) continue;
            var part = JsonNode.Parse(line[Data.Length..])!;
            switch ((string?)part["type"])
            {
                case "content_block_start":
                    blocks[(int)part["index"]!] = part["content_block"]!.DeepClone().AsObject();
                    break;
                case "content_block_delta":
                    Extend(blocks[(int)part["index"]!], part["delta"]!, (int)part["index"]!, inputs, onText);
                    break;
                case "message_delta":
                    stop = (string?)part["delta"]?["stop_reason"] ?? stop;
                    break;
                case "error":
                    throw new AiException((string?)part["error"]?["type"] == "overloaded_error" ? "Anthropic is overloaded. Wait a minute, then ask again." : $"Anthropic stopped: {part["error"]?["message"]}");
            }
        }
        if (stop == "refusal") throw new AiException("Claude declined to answer this. Try asking it another way.");
        if (stop is not ("end_turn" or "tool_use" or "stop_sequence")) throw new AiException("Claude stopped before it finished. Ask a narrower question.");
        foreach (var (index, input) in inputs) blocks[index]["input"] = input.Length == 0 ? new JsonObject() : JsonNode.Parse(input.ToString());
        List<ToolCall> calls = stop != "tool_use" ? [] : [.. blocks.Values.Where(b => (string?)b["type"] == "tool_use")
            .Select(b => new ToolCall((string)b["id"]!, (string)b["name"]!, AiModels.ParseArguments(b["input"]!.ToJsonString())))];
        var text = string.Concat(blocks.Values.Where(b => (string?)b["type"] == "text").Select(b => (string?)b["text"]));
        return new Turn.Replied(text, calls, new JsonArray([.. blocks.Values]));
    }

    public static async Task<IReadOnlyList<(string Id, string Name)>> List(HttpClient http, Uri address, string key, CancellationToken cancel)
    {
        using var answer = await http.SendAsync(Request(HttpMethod.Get, address, "/v1/models?limit=100", key), cancel);
        answer.EnsureSuccessStatusCode();
        using var list = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(cancel));
        return [.. list.RootElement.GetProperty("data").EnumerateArray().Select(m => (m.GetProperty("id").GetString()!, m.GetProperty("display_name").GetString()!))];
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri address, string path, string key, string? body = null)
    {
        var request = new HttpRequestMessage(method, new Uri(address, path));
        request.Headers.Add("x-api-key", key);
        request.Headers.Add("anthropic-version", Version);
        if (body is null) return request;
        request.Headers.Add("anthropic-beta", Fallback);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    private async Task<HttpResponseMessage> Send(Func<HttpRequestMessage> request, CancellationToken cancel)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage answer;
            try
            {
                answer = await http.SendAsync(request(), HttpCompletionOption.ResponseHeadersRead, cancel);
            }
            catch (HttpRequestException)
            {
                throw new AiException("Can’t reach Anthropic. Check your network, then ask again.");
            }
            if (answer.IsSuccessStatusCode) return answer;
            var pause = answer.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt);
            if (attempt < MostTries && pause <= LongestPause && (answer.StatusCode == HttpStatusCode.TooManyRequests || (int)answer.StatusCode >= 500))
            {
                answer.Dispose();
                await Task.Delay(pause, cancel);
                continue;
            }
            using (answer) throw await Explain(answer, cancel);
        }
    }

    private static async Task<AiException> Explain(HttpResponseMessage answer, CancellationToken cancel)
    {
        if (answer.StatusCode == HttpStatusCode.Unauthorized) return new AiException("Anthropic didn’t accept the API key. Forget it under Model settings, then add a new one.");
        if (answer.StatusCode == HttpStatusCode.TooManyRequests) return new AiException("Anthropic’s rate limit is reached. Wait a minute, then ask again.");
        if ((int)answer.StatusCode >= 500) return new AiException("Anthropic is having trouble answering. Wait a minute, then ask again.");
        var problem = "";
        try
        {
            problem = (string?)JsonNode.Parse(await answer.Content.ReadAsStringAsync(cancel))?["error"]?["message"] ?? "";
        }
        catch (Exception unreadable) when (unreadable is JsonException or InvalidOperationException)
        {
        }
        return new AiException($"Anthropic refused the question: {(problem.Length > 0 ? problem : $"error {(int)answer.StatusCode}")}");
    }

    private static void Extend(JsonObject block, JsonNode delta, int index, Dictionary<int, StringBuilder> inputs, Action<string> onText)
    {
        switch ((string?)delta["type"])
        {
            case "text_delta":
                var piece = (string?)delta["text"] ?? "";
                block["text"] = $"{(string?)block["text"]}{piece}";
                onText(piece);
                break;
            case "input_json_delta":
                if (!inputs.TryGetValue(index, out var input)) input = inputs[index] = new StringBuilder();
                input.Append((string?)delta["partial_json"]);
                break;
            case "thinking_delta":
                block["thinking"] = $"{(string?)block["thinking"]}{(string?)delta["thinking"]}";
                break;
            case "signature_delta":
                block["signature"] = (string?)delta["signature"];
                break;
        }
    }

    private static JsonNode Describe(Turn turn) => turn switch
    {
        Turn.Asked asked => new JsonObject { ["role"] = "user", ["content"] = asked.Text },
        Turn.Replied { Original: JsonArray blocks } => new JsonObject { ["role"] = "assistant", ["content"] = blocks.DeepClone() },
        Turn.Replied replied => new JsonObject { ["role"] = "assistant", ["content"] = replied.Text },
        Turn.LookedUp lookedUp => new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray([.. lookedUp.Results.Select(r => (JsonNode)new JsonObject
            {
                ["type"] = "tool_result", ["tool_use_id"] = r.Call.Id, ["content"] = r.Answer.Text, ["is_error"] = r.Answer.Failed,
            })]),
        },
        _ => throw new InvalidOperationException(),
    };
}

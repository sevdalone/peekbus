using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Peekbus.Features.Ai;

internal sealed class LmStudioChat(HttpClient http, Uri address, string model) : IChatModel
{
    private const string Data = "data: ";

    public async Task<Turn.Replied> Reply(string instructions, IReadOnlyList<Turn> turns, IReadOnlyList<BusTool> tools, Action<string> onText, CancellationToken cancel)
    {
        var messages = new JsonArray((JsonNode)new JsonObject { ["role"] = "system", ["content"] = instructions });
        foreach (var turn in turns)
            switch (turn)
            {
                case Turn.Asked asked:
                    messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = asked.Text });
                    break;
                case Turn.Replied replied:
                    var said = new JsonObject { ["role"] = "assistant", ["content"] = replied.Text };
                    if (replied.Calls.Count > 0)
                        said["tool_calls"] = new JsonArray([.. replied.Calls.Select(c => (JsonNode)new JsonObject
                        {
                            ["id"] = c.Id, ["type"] = "function",
                            ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments.ValueKind == JsonValueKind.Object ? c.Arguments.GetRawText() : "{}" },
                        })]);
                    messages.Add((JsonNode)said);
                    break;
                case Turn.LookedUp lookedUp:
                    foreach (var (call, answer) in lookedUp.Results)
                        messages.Add((JsonNode)new JsonObject { ["role"] = "tool", ["tool_call_id"] = call.Id, ["content"] = answer.Text });
                    break;
            }
        var body = new JsonObject { ["model"] = model, ["messages"] = messages, ["tools"] = AiModels.Describe(tools), ["stream"] = true };
        using var stream = await AiModels.Stream(http, new Uri(address, "/v1/chat/completions"), body, "LM Studio", cancel);
        var text = new StringBuilder();
        var calls = new SortedDictionary<int, (string Id, StringBuilder Name, StringBuilder Arguments)>();
        while (await stream.ReadLineAsync(cancel) is { } line)
        {
            if (!line.StartsWith(Data, StringComparison.Ordinal) || line == $"{Data}[DONE]") continue;
            using var part = JsonDocument.Parse(line[Data.Length..]);
            if (part.RootElement.TryGetProperty("error", out var error)) throw new AiException($"LM Studio stopped: {error}");
            if (!part.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0 || !choices[0].TryGetProperty("delta", out var delta)) continue;
            if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String && content.GetString() is { Length: > 0 } piece)
            {
                text.Append(piece);
                onText(piece);
            }
            if (!delta.TryGetProperty("tool_calls", out var asked) || asked.ValueKind != JsonValueKind.Array) continue;
            foreach (var call in asked.EnumerateArray())
            {
                var index = call.TryGetProperty("index", out var at) ? at.GetInt32() : 0;
                if (!calls.TryGetValue(index, out var known)) known = calls[index] = ($"call-{index}", new StringBuilder(), new StringBuilder());
                if (call.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } given) calls[index] = known = (given, known.Name, known.Arguments);
                if (!call.TryGetProperty("function", out var function)) continue;
                if (function.TryGetProperty("name", out var name)) known.Name.Append(name.GetString());
                if (function.TryGetProperty("arguments", out var arguments)) known.Arguments.Append(arguments.GetString());
            }
        }
        return new Turn.Replied(text.ToString(), [.. calls.Values.Select(c => new ToolCall(c.Id, c.Name.ToString(), AiModels.ParseArguments(c.Arguments.ToString())))]);
    }
}

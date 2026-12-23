using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Peekbus.Features.Ai;

internal sealed class OllamaChat(HttpClient http, Uri address, string model) : IChatModel
{
    private const int ContextLength = 32_768;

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
                    if (replied.Original is string { Length: > 0 } thinking) said["thinking"] = thinking;
                    if (replied.Calls.Count > 0)
                        said["tool_calls"] = new JsonArray([.. replied.Calls.Select(c => (JsonNode)new JsonObject
                        {
                            ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments.ValueKind == JsonValueKind.Object ? JsonNode.Parse(c.Arguments.GetRawText()) : new JsonObject() },
                        })]);
                    messages.Add((JsonNode)said);
                    break;
                case Turn.LookedUp lookedUp:
                    foreach (var (call, answer) in lookedUp.Results)
                        messages.Add((JsonNode)new JsonObject { ["role"] = "tool", ["tool_name"] = call.Name, ["content"] = answer.Text });
                    break;
            }
        var body = new JsonObject
        {
            ["model"] = model, ["messages"] = messages, ["tools"] = AiModels.Describe(tools), ["stream"] = true,
            ["options"] = new JsonObject { ["num_ctx"] = ContextLength },
        };
        using var stream = await AiModels.Stream(http, new Uri(address, "/api/chat"), body, "Ollama", cancel);
        var (text, thought, calls) = (new StringBuilder(), new StringBuilder(), new List<ToolCall>());
        while (await stream.ReadLineAsync(cancel) is { } line)
        {
            if (line.Length == 0) continue;
            using var part = JsonDocument.Parse(line);
            if (part.RootElement.TryGetProperty("error", out var error)) throw new AiException($"Ollama stopped: {error}");
            if (!part.RootElement.TryGetProperty("message", out var message)) continue;
            if (message.TryGetProperty("thinking", out var thinking)) thought.Append(thinking.GetString());
            if (message.TryGetProperty("content", out var content) && content.GetString() is { Length: > 0 } piece)
            {
                text.Append(piece);
                onText(piece);
            }
            if (!message.TryGetProperty("tool_calls", out var asked)) continue;
            foreach (var call in asked.EnumerateArray())
            {
                var function = call.GetProperty("function");
                calls.Add(new ToolCall($"call-{calls.Count}", function.GetProperty("name").GetString()!, function.GetProperty("arguments").Clone()));
            }
        }
        return new Turn.Replied(text.ToString(), calls, thought.ToString());
    }
}

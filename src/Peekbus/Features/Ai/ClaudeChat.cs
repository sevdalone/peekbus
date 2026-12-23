using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Peekbus.Features.Ai;

internal sealed class ClaudeChat(CloudCall cloud, string model) : IChatModel
{
    private const int MostTokens = 32_000;
    private const string Data = "data:";

    public async Task<Turn.Replied> Reply(string instructions, IReadOnlyList<Turn> turns, IReadOnlyList<BusTool> tools, Action<string> onText, CancellationToken cancel)
    {
        var body = new JsonObject
        {
            ["model"] = model, ["max_tokens"] = MostTokens, ["stream"] = true, ["system"] = instructions,
            ["cache_control"] = new JsonObject { ["type"] = "ephemeral" }, ["fallbacks"] = "default",
            ["tools"] = new JsonArray([.. tools.Select(t => (JsonNode)new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = JsonNode.Parse(t.Schema) })]),
            ["messages"] = new JsonArray([.. turns.Select(Describe)]),
        };
        using var stream = await cloud.Stream("v1/messages", body, cancel);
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

using System.Text;
using System.Text.Json.Nodes;

namespace Peekbus.Features.Ai;

internal sealed class ResponsesChat(CloudCall cloud, string model) : IChatModel
{
    private const string Data = "data:";

    public async Task<Turn.Replied> Reply(string instructions, IReadOnlyList<Turn> turns, IReadOnlyList<BusTool> tools, Action<string> onText, CancellationToken cancel)
    {
        var body = new JsonObject
        {
            ["model"] = model, ["instructions"] = instructions, ["store"] = false, ["stream"] = true,
            ["tools"] = new JsonArray([.. tools.Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function", ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = JsonNode.Parse(t.Schema), ["strict"] = false,
            })]),
            ["input"] = new JsonArray([.. turns.SelectMany(Describe)]),
        };
        using var stream = await cloud.Stream("responses", body, cancel);
        var items = new List<JsonObject>();
        var isComplete = false;
        while (await stream.ReadLineAsync(cancel) is { } line)
        {
            if (!line.StartsWith(Data, StringComparison.Ordinal) || line[Data.Length..].Trim() is not { Length: > 0 } data || data == "[DONE]") continue;
            var part = JsonNode.Parse(data)!;
            switch ((string?)part["type"])
            {
                case "response.output_text.delta":
                    onText((string?)part["delta"] ?? "");
                    break;
                case "response.output_item.done":
                    items.Add(part["item"]!.DeepClone().AsObject());
                    break;
                case "response.completed":
                    isComplete = true;
                    break;
                case "response.incomplete" when IsFiltered(part):
                case "response.refusal.done":
                    throw new AiException($"{cloud.Service} declined to answer this. Try asking it another way.");
                case "response.failed":
                    throw new AiException($"{cloud.Service} stopped: {CloudCall.Message(part["response"]?["error"])}");
                case "error":
                    throw new AiException($"{cloud.Service} stopped: {(CloudCall.Message(part) is { Length: > 0 } message ? message : CloudCall.Message(part["error"]))}");
            }
        }
        if (!isComplete) throw new AiException($"{cloud.Service} stopped before it finished. Ask a narrower question.");
        var text = new StringBuilder();
        foreach (var content in items.Where(i => (string?)i["type"] == "message").SelectMany(i => i["content"]?.AsArray() ?? []))
            if ((string?)content?["type"] == "output_text") text.Append((string?)content["text"]);
        List<ToolCall> calls = [.. items.Where(i => (string?)i["type"] == "function_call")
            .Select(i => new ToolCall((string)i["call_id"]!, (string)i["name"]!, AiModels.ParseArguments((string?)i["arguments"] ?? "")))];
        return new Turn.Replied(text.ToString(), calls, new JsonArray([.. Replayable(items)]));
    }

    private static bool IsFiltered(JsonNode part) => (string?)part["response"]?["incomplete_details"]?["reason"] == "content_filter";

    private static IEnumerable<JsonNode> Replayable(List<JsonObject> items)
    {
        static bool IsUnreadable(JsonObject item) => (string?)item["type"] == "reasoning" && string.IsNullOrEmpty((string?)item["encrypted_content"]);
        if (!items.Any(IsUnreadable)) return items;
        items.RemoveAll(IsUnreadable);
        foreach (var item in items) item.Remove("id");
        return items;
    }

    private static IEnumerable<JsonNode> Describe(Turn turn) => turn switch
    {
        Turn.Asked asked => [new JsonObject { ["role"] = "user", ["content"] = asked.Text }],
        Turn.Replied { Original: JsonArray items } => items.Select(i => i!.DeepClone()),
        Turn.Replied replied => [new JsonObject { ["role"] = "assistant", ["content"] = replied.Text }],
        Turn.LookedUp lookedUp => lookedUp.Results.Select(r => (JsonNode)new JsonObject { ["type"] = "function_call_output", ["call_id"] = r.Call.Id, ["output"] = r.Answer.Text }),
        _ => throw new InvalidOperationException(),
    };
}

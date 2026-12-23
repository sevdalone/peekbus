using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Peekbus.Features.Ai;

internal sealed class CompletionsChat(string model, string service, Func<JsonNode, CancellationToken, Task<StreamReader>> open) : IChatModel
{
    private const string Data = "data:";

    private sealed class Asked
    {
        public string Id { get; set; } = "";
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
        public JsonNode? Extra { get; set; }
    }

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
                    if (replied.Original is JsonArray { Count: > 0 } original) said["tool_calls"] = original.DeepClone();
                    messages.Add((JsonNode)said);
                    break;
                case Turn.LookedUp lookedUp:
                    foreach (var (call, answer) in lookedUp.Results)
                        messages.Add((JsonNode)new JsonObject { ["role"] = "tool", ["tool_call_id"] = call.Id, ["content"] = answer.Text });
                    break;
            }
        var body = new JsonObject { ["model"] = model, ["messages"] = messages, ["tools"] = AiModels.Describe(tools), ["stream"] = true };
        using var stream = await open(body, cancel);
        var text = new StringBuilder();
        var calls = new List<Asked>();
        var latest = new Dictionary<int, Asked>();
        while (await stream.ReadLineAsync(cancel) is { } line)
        {
            if (!line.StartsWith(Data, StringComparison.Ordinal) || line[Data.Length..].Trim() is not { Length: > 0 } data || data == "[DONE]") continue;
            var part = JsonNode.Parse(data)!;
            var choice = part["choices"] is JsonArray { Count: > 0 } choices ? choices[0] : null;
            if ((part["error"] ?? choice?["error"]) is { } error) throw new AiException($"{service} stopped: {(CloudCall.Message(error) is { Length: > 0 } reason ? reason : error.ToJsonString())}");
            if (Read(choice?["delta"]?["content"]) is { Length: > 0 } piece)
            {
                text.Append(piece);
                onText(piece);
            }
            if (choice?["delta"]?["tool_calls"] is JsonArray asked)
                foreach (var call in asked.OfType<JsonObject>()) Extend(call, calls, latest);
            switch ((string?)choice?["finish_reason"])
            {
                case "length":
                    throw new AiException($"{service} stopped before it finished. Ask a narrower question.");
                case "content_filter":
                    throw new AiException($"{service} declined to answer this. Try asking it another way.");
            }
        }
        var found = calls.Select(c => new ToolCall(c.Id, c.Name.ToString(), AiModels.ParseArguments(c.Arguments.ToString()))).ToList();
        return new Turn.Replied(text.ToString(), found, new JsonArray([.. calls.Zip(found, Echo)]));
    }

    private static void Extend(JsonObject call, List<Asked> calls, Dictionary<int, Asked> latest)
    {
        var index = (int?)call["index"] ?? 0;
        var id = (string?)call["id"] ?? "";
        if (!latest.TryGetValue(index, out var known) || (id.Length > 0 && known.Id.Length > 0 && id != known.Id))
        {
            latest[index] = known = new Asked();
            calls.Add(known);
        }
        if (id.Length > 0) known.Id = id;
        else if (known.Id.Length == 0) known.Id = $"call-{calls.Count}";
        known.Name.Append((string?)call["function"]?["name"]);
        known.Arguments.Append((string?)call["function"]?["arguments"]);
        if (call["extra_content"] is { } extra) known.Extra = extra.DeepClone();
    }

    private static JsonNode Echo(Asked asked, ToolCall call)
    {
        var echo = new JsonObject
        {
            ["id"] = call.Id, ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.Arguments.ValueKind == JsonValueKind.Object ? call.Arguments.GetRawText() : "{}" },
        };
        if (asked.Extra is { } extra) echo["extra_content"] = extra;
        return echo;
    }

    private static string Read(JsonNode? content) => content switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonArray parts => string.Concat(parts.Where(p => (string?)p?["type"] == "text").Select(p => (string?)p!["text"])),
        _ => "",
    };
}

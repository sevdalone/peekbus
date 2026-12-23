using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Peekbus.Features.Connections;
using Peekbus.Platform;

namespace Peekbus.Features.Ai;

public static class McpHost
{
    public const string Word = "mcp";
    public const string EarlierSwitch = "--mcp";

    public static async Task Run()
    {
        var folder = AppFolder.Default();
        var store = new ConnectionStore(folder, SecretStore.ForThisSystem(), ConnectionStore.Using(new MicrosoftSignIn(folder)));
        await using var tools = new BusTools(store.ReadableByAi, store.Open, TimeProvider.System);
        var options = Options(tools);
        await using var transport = new StdioServerTransport(options);
        await using var server = McpServer.Create(transport, options);
        await server.RunAsync();
    }

    internal static McpServerOptions Options(BusTools tools) => new()
    {
        ServerInfo = new Implementation { Name = "peekbus", Title = "Peekbus", Version = typeof(McpHost).Assembly.GetName().Version!.ToString(3) },
        ServerInstructions = BusTools.Guidance,
        Handlers = new McpServerHandlers
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [.. BusTools.All.Select(Describe)] }),
            CallToolHandler = async (request, cancel) =>
            {
                var answer = await tools.Run(request.Params?.Name ?? "", ToObject(request.Params?.Arguments), cancel);
                return new CallToolResult { Content = [new TextContentBlock { Text = answer.Text }], IsError = answer.Failed };
            },
        },
    };

    private static Tool Describe(BusTool tool) => new()
    {
        Name = tool.Name,
        Title = tool.Title,
        Description = tool.Description,
        InputSchema = Parse(tool.Schema),
        Annotations = new ToolAnnotations { ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true },
    };

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static JsonElement ToObject(IDictionary<string, JsonElement>? arguments)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in arguments ?? new Dictionary<string, JsonElement>())
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return Parse(System.Text.Encoding.UTF8.GetString(buffer.ToArray()));
    }
}

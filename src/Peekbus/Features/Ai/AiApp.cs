using System.Text.Json;

namespace Peekbus.Features.Ai;

public sealed record AiApp(string Name, string Where, string Text)
{
    private const string InTerminal = "Run this once in a terminal. It covers every connection you allow.";

    public static IReadOnlyList<AiApp> For(string program) =>
    [
        new("Claude Code", InTerminal, $"claude mcp add --scope user peekbus -- {Quoted(program)} {McpHost.Word}"),
        new("Codex", $"{InTerminal} The ChatGPT desktop app and Codex in your editor share it.", $"codex mcp add peekbus -- {Quoted(program)} {McpHost.Word}"),
        new("Gemini CLI", InTerminal, $"gemini mcp add --scope user peekbus {Quoted(program)} {McpHost.Word}"),
        new("VS Code", "For GitHub Copilot. Add this to the file .copilot/mcp-config.json in your home folder.", Settings(program, "\"type\": \"stdio\",\n      ")),
        new("Other", "Add this to the app’s MCP settings. Most use this format.", Settings(program, "")),
    ];

    private static string Settings(string program, string type) => $$"""
        {
          "mcpServers": {
            "peekbus": {
              {{type}}"command": "{{JsonEncodedText.Encode(program)}}",
              "args": ["{{McpHost.Word}}"]
            }
          }
        }
        """;

    private static string Quoted(string path) => path.Any(c => !char.IsLetterOrDigit(c) && !"/\\:._-".Contains(c)) ? $"\"{path}\"" : path;
}

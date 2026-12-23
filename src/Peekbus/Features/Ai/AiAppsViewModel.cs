using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Connections;

namespace Peekbus.Features.Ai;

public sealed partial class AiAppsViewModel(Connection connection, string program, Action<bool> allow, Action close) : ObservableObject
{
    [ObservableProperty]
    private bool _isAllowed = connection.AiMayRead;

    public string Title => $"Let AI apps read {connection.Name}";
    public string SwitchLabel => $"AI apps can read {connection.Name}";
    public bool IsSample => connection.Kind == ConnectionKind.Sample;
    public bool IsReal => !IsSample;
    public string ClaudeCode => $"claude mcp add --scope user peekbus -- {Quoted(program)} {McpHost.Switch}";
    public string Other => $$"""
        {
          "mcpServers": {
            "peekbus": {
              "command": "{{System.Text.Json.JsonEncodedText.Encode(program)}}",
              "args": ["{{McpHost.Switch}}"]
            }
          }
        }
        """;

    partial void OnIsAllowedChanged(bool value) => allow(value);

    [RelayCommand]
    public void Close() => close();

    private static string Quoted(string path) => path.Any(c => !char.IsLetterOrDigit(c) && !"/\\:._-".Contains(c)) ? $"\"{path}\"" : path;
}

using System.Text.Json;
using System.Text.Json.Serialization;
using Peekbus.Platform;

namespace Peekbus.Features.Ai;

public enum AiProvider { Ollama, LmStudio, Claude, OpenAi, Gemini, AzureOpenAi, Other }

public sealed record AiModel(AiProvider Provider, string Id, string Name, string SendsTo = "")
{
    public bool IsLocal => SendsTo.Length == 0;
    public string Place => IsLocal ? $"{(Provider == AiProvider.LmStudio ? "LM Studio" : "Ollama")}, on this computer" : SendsTo;
}

public sealed record ToolCall(string Id, string Name, JsonElement Arguments);

public abstract record Turn
{
    public sealed record Asked(string Text) : Turn;
    public sealed record Replied(string Text, IReadOnlyList<ToolCall> Calls, object? Original = null) : Turn;
    public sealed record LookedUp(IReadOnlyList<(ToolCall Call, ToolAnswer Answer)> Results) : Turn;
}

public interface IChatModel
{
    Task<Turn.Replied> Reply(string instructions, IReadOnlyList<Turn> turns, IReadOnlyList<BusTool> tools, Action<string> onText, CancellationToken cancel);
}

public interface IAiModels
{
    Task<IReadOnlyList<AiModel>> Find(CancellationToken cancel);
    IChatModel Connect(AiModel model);
    AiService? Saved(AiProvider provider);
    Task Save(AiService service, string key, CancellationToken cancel);
    void Forget(AiProvider provider);
}

public sealed class AiException(string message) : Exception(message);

public sealed record AiService(AiProvider Provider, string Address, IReadOnlyList<string> Models)
{
    [JsonIgnore]
    public string SendsTo => Address.Length > 0 ? new Uri(Address).Authority : CloudService.Of(Provider).Company;
}

public sealed record AiServices(IReadOnlyList<AiService> All);

public sealed record AiChoices(AiModel? Model, IReadOnlyList<string> Allowed);

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AiChoices))]
[JsonSerializable(typeof(AiServices))]
internal sealed partial class AiJson : JsonSerializerContext;

public sealed class AiSettings(AppFolder folder)
{
    private const string FileName = "ai.json";
    private AiChoices Choices => folder.Read(FileName, AiJson.Default.AiChoices) is { } saved ? saved with { Allowed = saved.Allowed ?? [] } : new AiChoices(null, []);

    public AiModel? Model
    {
        get => Choices.Model;
        set => Save(Choices with { Model = value });
    }

    public bool MaySend(string connectionId, AiModel model) => model.IsLocal || MaySend(connectionId, model.SendsTo);

    public bool MaySend(string connectionId, string recipient) => Choices.Allowed.Contains(Permission(connectionId, recipient));

    public IReadOnlyList<string> Recipients(IReadOnlyList<string> connectionIds) =>
        [.. Choices.Allowed.Select(a => a.Split(' ', 2)).Where(a => a.Length == 2 && connectionIds.Contains(a[0])).Select(a => a[1]).Distinct()];

    public void LetSend(string connectionId, string recipient, bool isAllowed)
    {
        var permission = Permission(connectionId, recipient);
        var choices = Choices;
        var others = choices.Allowed.Where(a => a != permission);
        Save(choices with { Allowed = [.. isAllowed ? others.Append(permission) : others] });
    }

    private void Save(AiChoices choices) => folder.Write(FileName, choices, AiJson.Default.AiChoices);

    private static string Permission(string connectionId, string recipient) => $"{connectionId} {recipient}";
}

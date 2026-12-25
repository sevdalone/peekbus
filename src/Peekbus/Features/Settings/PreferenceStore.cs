using System.Text.Json.Serialization;
using Peekbus.Platform;

namespace Peekbus.Features.Settings;

public enum Look { System, Light, Dark }

public sealed record Preferences(Look Look, int UnlockMinutes)
{
    public static readonly IReadOnlyList<int> UnlockChoices = [5, 10, 15, 30];
    public static readonly IReadOnlyList<int> AlertChoices = [0, 1, 10, 100];
    private const int UsualAlert = 10;
    public static readonly Preferences Usual = new(Look.System, 10);

    public int? AlertAt { get; init; } = UsualAlert;
    public bool TellsAboutVersions { get; init; }

    [JsonIgnore]
    public int AlertLeast => AlertAt is { } least && AlertChoices.Contains(least) ? least : UsualAlert;

    [JsonIgnore]
    public TimeSpan UnlockLength => TimeSpan.FromMinutes(UnlockMinutes);
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Preferences))]
internal sealed partial class PreferenceJson : JsonSerializerContext;

public sealed class PreferenceStore(AppFolder folder)
{
    private const string FileName = "settings.json";

    public Preferences Read() => folder.Read(FileName, PreferenceJson.Default.Preferences) is not { } saved ? Preferences.Usual
        : new Preferences(Enum.IsDefined(saved.Look) ? saved.Look : Look.System,
            Preferences.UnlockChoices.Contains(saved.UnlockMinutes) ? saved.UnlockMinutes : Preferences.Usual.UnlockMinutes) { AlertAt = saved.AlertLeast, TellsAboutVersions = saved.TellsAboutVersions };

    public void Save(Preferences preferences) => folder.Write(FileName, preferences, PreferenceJson.Default.Preferences);
}

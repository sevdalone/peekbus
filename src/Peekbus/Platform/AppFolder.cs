using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Peekbus.Platform;

public sealed class AppFolder(string root)
{
    public static AppFolder Default() => new(
        Environment.GetEnvironmentVariable("PEEKBUS_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Peekbus"));

    public string Root => root;

    public T? Read<T>(string name, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            using var file = File.OpenRead(Path.Combine(root, name));
            return JsonSerializer.Deserialize(file, type);
        }
        catch (Exception missing) when (missing is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Write<T>(string name, T value, JsonTypeInfo<T> type)
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, name);
        var draft = $"{target}.{Environment.ProcessId}.tmp";
        using (var file = File.Create(draft)) JsonSerializer.Serialize(file, value, type);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(draft, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(draft, target, true);
    }

    public IReadOnlyList<string> Find(string pattern) => Directory.Exists(root) ? [.. Directory.GetFiles(root, pattern).Select(f => Path.GetFileName(f))] : [];

    public void Delete(string name) => File.Delete(Path.Combine(root, name));
}

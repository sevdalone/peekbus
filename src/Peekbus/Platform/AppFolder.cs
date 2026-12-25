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
        MakePrivate(root);
        var target = Path.Combine(root, name);
        var draft = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(draft, PrivateDraft())) JsonSerializer.Serialize(file, value, type);
            File.Move(draft, target, true);
        }
        catch
        {
            TryDelete(draft);
            throw;
        }
    }

    public static void MakePrivate(string place)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(place);
        else Directory.CreateDirectory(place, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public static FileStreamOptions PrivateDraft()
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    public static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception stuck) when (stuck is IOException or UnauthorizedAccessException)
        {
        }
    }

    public IReadOnlyList<string> Find(string pattern) => Directory.Exists(root) ? [.. Directory.GetFiles(root, pattern).Select(f => Path.GetFileName(f))] : [];

    public void Delete(string name) => File.Delete(Path.Combine(root, name));
}

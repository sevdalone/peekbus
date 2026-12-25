namespace Peekbus.Platform;

public static class CommandLineTool
{
    private const UnixFileMode Runs = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    public static string? Find(string name) => Find(name, Environment.GetEnvironmentVariable("PATH") ?? "");

    internal static string? Find(string name, string path)
    {
        var file = OperatingSystem.IsWindows() ? $"{name}.exe" : name;
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(place => place.Trim('"')).Where(Path.IsPathFullyQualified).Select(place => Path.Combine(place, file)).FirstOrDefault(CanRun);
    }

    private static bool CanRun(string file) => File.Exists(file) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(file) & Runs) != 0);
}

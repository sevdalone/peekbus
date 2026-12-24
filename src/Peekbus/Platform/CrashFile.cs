using System.Runtime.InteropServices;
using System.Text;

namespace Peekbus.Platform;

public sealed class CrashFile(AppFolder folder)
{
    private const string New = "crash.txt";
    private const string Seen = "last-crash.txt";
    private const int DeepestCause = 10;

    public void Save(Exception failure, DateTimeOffset time)
    {
        try
        {
            Directory.CreateDirectory(folder.Root);
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var file = new StreamWriter(Path.Combine(folder.Root, New), Encoding.UTF8, options);
            file.Write(Describe(failure, time));
        }
        catch (Exception blocked) when (blocked is IOException or UnauthorizedAccessException)
        {
        }
    }

    public string Take()
    {
        var target = Path.Combine(folder.Root, Seen);
        try
        {
            if (!File.Exists(Path.Combine(folder.Root, New))) return "";
            File.Move(Path.Combine(folder.Root, New), target, true);
            return target;
        }
        catch (Exception blocked) when (blocked is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    public static string Describe(Exception failure, DateTimeOffset time)
    {
        var text = new StringBuilder();
        text.AppendLine($"Peekbus {typeof(CrashFile).Assembly.GetName().Version?.ToString(3)} closed because of an error.");
        text.AppendLine($"{time.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.FrameworkDescription}");
        text.AppendLine();
        text.AppendLine("Error messages are left out, because they can hold names or message contents.");
        Add(text, failure, 0);
        return text.ToString();
    }

    private static void Add(StringBuilder text, Exception failure, int depth)
    {
        text.AppendLine();
        text.AppendLine($"{(depth == 0 ? "" : "Caused by ")}{failure.GetType().FullName} (0x{failure.HResult:X8})");
        text.AppendLine(failure.StackTrace ?? "   no stack trace");
        if (depth >= DeepestCause) return;
        foreach (var cause in failure is AggregateException many ? many.InnerExceptions : failure.InnerException is { } inner ? [inner] : (IReadOnlyList<Exception>)[]) Add(text, cause, depth + 1);
    }
}

using System.Diagnostics;
using System.Globalization;

namespace Peekbus.Platform;

public sealed class OpeningMark(AppFolder folder)
{
    private const string Name = "opening.txt";
    private string File => Path.Combine(folder.Root, Name);

    public bool WasLeft()
    {
        try
        {
            return System.IO.File.Exists(File) && !IsAlive(System.IO.File.ReadAllText(File));
        }
        catch (Exception blocked) when (blocked is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Make()
    {
        try
        {
            AppFolder.MakePrivate(folder.Root);
            System.IO.File.WriteAllText(File, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception blocked) when (blocked is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Clear() => AppFolder.TryDelete(File);

    private static bool IsAlive(string text)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return false;
        try
        {
            using var process = Process.GetProcessById(id);
            using var own = Process.GetCurrentProcess();
            return process.ProcessName == own.ProcessName;
        }
        catch (Exception gone) when (gone is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }
}

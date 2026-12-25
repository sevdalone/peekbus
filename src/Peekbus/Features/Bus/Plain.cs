using System.Globalization;
using System.Text;

namespace Peekbus.Features.Bus;

public static class Plain
{
    public static string Show(string name)
    {
        if (!name.EnumerateRunes().Any(IsHidden)) return name;
        var shown = new StringBuilder();
        foreach (var rune in name.EnumerateRunes()) shown.Append(IsHidden(rune) ? $"[U+{rune.Value:X4}]" : rune.ToString());
        return shown.ToString();
    }

    private static bool IsHidden(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}

namespace Peekbus.Features.Messages;

public readonly record struct LinePair(int? Left, int? Right)
{
    public bool IsMatch => Left is not null && Right is not null;
}

internal static class LineChanges
{
    private const int ExactLimit = 1500;

    public static string[] Lines(string text) => text.ReplaceLineEndings("\n").Split('\n');

    public static IEnumerable<int> Between(string before, string after) => Match(Lines(before), Lines(after)).Where(p => p.Left is null).Select(p => p.Right!.Value + 1);

    public static IReadOnlyList<LinePair> Match(string[] old, string[] now)
    {
        var start = 0;
        while (start < old.Length && start < now.Length && old[start] == now[start]) start++;
        var end = 0;
        while (end < old.Length - start && end < now.Length - start && old[^(end + 1)] == now[^(end + 1)]) end++;
        var (a, b) = (old[start..^end], now[start..^end]);
        var pairs = new List<LinePair>(Math.Max(old.Length, now.Length));
        for (var i = 0; i < start; i++) pairs.Add(new LinePair(i, i));
        if (a.Length > ExactLimit || b.Length > ExactLimit)
        {
            for (var i = 0; i < a.Length; i++) pairs.Add(new LinePair(start + i, null));
            for (var j = 0; j < b.Length; j++) pairs.Add(new LinePair(null, start + j));
        }
        else MatchExactly(a, b, start, pairs);
        for (var i = end; i > 0; i--) pairs.Add(new LinePair(old.Length - i, now.Length - i));
        return pairs;
    }

    private static void MatchExactly(string[] a, string[] b, int start, List<LinePair> pairs)
    {
        var common = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        for (var j = b.Length - 1; j >= 0; j--)
            common[i, j] = a[i] == b[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
        for (int i = 0, j = 0; i < a.Length || j < b.Length;)
        {
            if (i < a.Length && j < b.Length && a[i] == b[j]) pairs.Add(new LinePair(start + i++, start + j++));
            else if (i < a.Length && (j == b.Length || common[i + 1, j] >= common[i, j + 1])) pairs.Add(new LinePair(start + i++, null));
            else pairs.Add(new LinePair(null, start + j++));
        }
    }
}

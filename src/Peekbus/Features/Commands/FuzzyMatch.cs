namespace Peekbus.Features.Commands;

internal static class FuzzyMatch
{
    public static int Score(ReadOnlySpan<char> candidate, ReadOnlySpan<char> query)
    {
        var total = 0;
        foreach (var range in query.Split(' '))
        {
            var word = query[range];
            if (word.IsEmpty || word is "/") continue;
            var score = ScoreWord(candidate, word);
            if (score == 0) return 0;
            total += score;
        }
        return total == 0 ? 1 : total;
    }

    private static int ScoreWord(ReadOnlySpan<char> candidate, ReadOnlySpan<char> word)
    {
        var at = candidate.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        if (at >= 0)
        {
            var startsWord = at == 0 || !char.IsLetterOrDigit(candidate[at - 1]);
            var endsWord = at + word.Length == candidate.Length || !char.IsLetterOrDigit(candidate[at + word.Length]);
            return 200 + (startsWord ? 100 : 0) + (startsWord && endsWord ? 100 : 0) - Math.Min(candidate.Length, 90);
        }
        var next = 0;
        foreach (var letter in candidate)
            if (next < word.Length && char.ToLowerInvariant(letter) == char.ToLowerInvariant(word[next])) next++;
        return next == word.Length && word.Length > 1 ? Math.Max(10, 100 - candidate.Length) : 0;
    }
}

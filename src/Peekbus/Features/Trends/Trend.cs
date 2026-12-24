namespace Peekbus.Features.Trends;

public enum Direction { Steady, Growing, Draining }

public sealed record Reading(DateTimeOffset Time, long DeadLetters, long Active);

public sealed record Trend(IReadOnlyList<Reading> Readings)
{
    private const double Noise = 0.02;

    public bool HasEnough => Readings.Count >= 4;
    public bool HasTooFew => !HasEnough;
    public TimeSpan Span => Readings.Count < 2 ? TimeSpan.Zero : Readings[^1].Time - Readings[0].Time;
    public string SpanText => Span.TotalMinutes < 90 ? $"last {Math.Max(1, Span.TotalMinutes):F0} min" : $"last {Span.TotalHours:F0} hours";
    public string StartText => Readings.Count == 0 ? "" : Readings[0].Time.ToLocalTime().ToString("HH:mm");
    public string DeadText => Say(r => r.DeadLetters);
    public string ActiveText => Say(r => r.Active);
    public string DeadNow => Now(r => r.DeadLetters);
    public string ActiveNow => Now(r => r.Active);
    public string Spoken => $"Dead letters: {DeadText}. Active messages: {ActiveText}. {SpanText}.";

    public Direction Of(Func<Reading, long> count)
    {
        if (!HasEnough) return Direction.Steady;
        var (first, last) = (count(Readings[0]), count(Readings[^1]));
        return Math.Abs(last - first) <= Noise * Math.Max(first, last) ? Direction.Steady : last > first ? Direction.Growing : Direction.Draining;
    }

    private string Now(Func<Reading, long> count) => Readings.Count == 0 ? "" : count(Readings[^1]).ToString("N0");

    private string Say(Func<Reading, long> count) => Of(count) switch
    {
        Direction.Growing => $"Growing, {count(Readings[^1]) - count(Readings[0]):N0} more",
        Direction.Draining => $"Draining, {count(Readings[0]) - count(Readings[^1]):N0} fewer",
        _ => "Steady",
    };
}

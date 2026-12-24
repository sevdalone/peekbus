using Peekbus.Features.Bus;

namespace Peekbus.Features.Trends;

public enum Direction { Steady, Growing, Draining }

public readonly record struct Reading(DateTimeOffset Time, long DeadLetters, long Active);

public sealed record Trend(IReadOnlyList<Reading> Readings, int Taken, Shelf Shelf = Shelf.DeadLetters, Shelf? Only = null)
{
    private const double Noise = 0.02;
    private const int Least = 4;

    public bool HasEnough => Taken >= Least && Readings.Count > 1;
    public bool HasDead => Only != Shelf.Active;
    public bool HasActive => Only != Shelf.DeadLetters;
    public bool HasBoth => Only is null;
    public bool LeadsWithActive => Shelf == Shelf.Active;
    public bool LeadsWithDead => !LeadsWithActive;
    public TimeSpan Span => Readings.Count < 2 ? TimeSpan.Zero : Readings[^1].Time - Readings[0].Time;
    public string SpanText => Span.TotalMinutes < 90 ? $"last {Math.Max(1, Span.TotalMinutes):F0} min" : $"last {Span.TotalHours:F0} hours";
    public string StartText => Readings.Count == 0 ? "" : Readings[0].Time.ToLocalTime().ToString("HH:mm");
    public string LeadText => LeadsWithActive ? ActiveText : DeadText;
    public string DeadText => Say(r => r.DeadLetters);
    public string ActiveText => Say(r => r.Active);
    public string DeadNow => Now(r => r.DeadLetters);
    public string ActiveNow => Now(r => r.Active);
    public string Note => $"{(HasBoth ? "Both charts start" : "The chart starts")} at zero. Counts are kept only while this connection is open.";
    public string Spoken => string.Join(" ", new[] { HasDead ? $"Dead letters: {DeadText}." : "", HasActive ? $"Active messages: {ActiveText}." : "", $"In the {SpanText}." }.Where(t => t.Length > 0));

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

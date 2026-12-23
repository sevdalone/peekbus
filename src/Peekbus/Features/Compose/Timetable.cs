using System.Globalization;
using System.Text.RegularExpressions;

namespace Peekbus.Features.Compose;

public enum Interval { Seconds, Minutes, Hours, Days }

public sealed record Timetable(DateTimeOffset? Start, int Step, Interval Unit, int Count)
{
    public const int MostMessages = 1_000;
    public const int LongestStep = 9_999;
    public static readonly TimeSpan Longest = TimeSpan.FromDays(366);

    public static Timetable Once(DateTimeOffset? start) => new(start, 1, Interval.Minutes, 1);

    public bool IsTooLong => Step * (Count - 1.0) * Length(Unit).TotalSeconds > Longest.TotalSeconds;

    public IReadOnlyList<DateTimeOffset?> Times(DateTimeOffset now, TimeZoneInfo zone)
    {
        var first = TimeZoneInfo.ConvertTime(Start ?? now, zone);
        return [Start, .. Enumerable.Range(1, Count - 1).Select(i => (DateTimeOffset?)(Unit == Interval.Days
            ? WhenText.At(first.DateTime.AddDays((double)i * Step), zone)
            : first + i * Step * Length(Unit)))];
    }

    private static TimeSpan Length(Interval unit) => unit switch
    {
        Interval.Seconds => TimeSpan.FromSeconds(1),
        Interval.Minutes => TimeSpan.FromMinutes(1),
        Interval.Hours => TimeSpan.FromHours(1),
        _ => TimeSpan.FromDays(1),
    };
}

public static partial class WhenText
{
    private static readonly string[] Dates = ["yyyy-MM-dd", "d MMM yyyy", "MMM d yyyy", "d MMMM yyyy", "MMMM d yyyy"];
    private static readonly string[] DatesThisYear = ["d MMM", "MMM d", "d MMMM", "MMMM d"];

    [GeneratedRegex(@"^(?:in\s+|\+)?(\d{1,5})\s*(s|secs?|seconds?|m|mins?|minutes?|h|hrs?|hours?|d|days?)$", RegexOptions.IgnoreCase)]
    private static partial Regex Relative();

    [GeneratedRegex(@"^(?<day>.*?)[\s,]*\b(?<hour>\d{1,2})(?::(?<minute>\d{2})(?::(?<second>\d{2}))?)?\s*(?<half>am|pm)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Clock();

    public static DateTimeOffset At(DateTime local, TimeZoneInfo zone) => new(local, zone.GetUtcOffset(local));

    public static DateTimeOffset? Read(string text, DateTimeOffset now, TimeZoneInfo zone)
    {
        text = text.Trim();
        var today = TimeZoneInfo.ConvertTime(now, zone);
        if (Relative().Match(text) is { Success: true } relative)
        {
            var amount = int.Parse(relative.Groups[1].Value, CultureInfo.InvariantCulture);
            return char.ToLowerInvariant(relative.Groups[2].Value[0]) switch
            {
                's' => today.AddSeconds(amount),
                'm' => today.AddMinutes(amount),
                'h' => today.AddHours(amount),
                _ => At(today.DateTime.AddDays(amount), zone),
            };
        }
        if (Clock().Match(text) is not { Success: true } clock || !ReadTime(clock, out var time)) return null;
        var day = clock.Groups["day"].Value.Trim(' ', ',');
        if (day.EndsWith(" at", StringComparison.OrdinalIgnoreCase)) day = day[..^3].Trim(' ', ',');
        else if (day.Equals("at", StringComparison.OrdinalIgnoreCase)) day = "";
        var date = DateOnly.FromDateTime(today.DateTime);
        if (day.Length == 0)
        {
            var next = At(date.ToDateTime(time), zone);
            return next > now ? next : At(date.AddDays(1).ToDateTime(time), zone);
        }
        if (ReadDay(day, date) is not { } chosen) return null;
        var result = At(chosen.Date.ToDateTime(time), zone);
        return result <= now && chosen.Again is { } again ? At(again.ToDateTime(time), zone) : result;
    }

    private static bool ReadTime(Match clock, out TimeOnly time)
    {
        time = default;
        var (minute, second, half) = (clock.Groups["minute"], clock.Groups["second"], clock.Groups["half"]);
        if (!minute.Success && !half.Success) return false;
        var hour = int.Parse(clock.Groups["hour"].Value, CultureInfo.InvariantCulture);
        if (half.Success)
        {
            if (hour is < 1 or > 12) return false;
            hour = hour % 12 + (half.Value.StartsWith("p", StringComparison.OrdinalIgnoreCase) ? 12 : 0);
        }
        var minutes = minute.Success ? int.Parse(minute.Value, CultureInfo.InvariantCulture) : 0;
        var seconds = second.Success ? int.Parse(second.Value, CultureInfo.InvariantCulture) : 0;
        if (hour > 23 || minutes > 59 || seconds > 59) return false;
        time = new TimeOnly(hour, minutes, seconds);
        return true;
    }

    private static (DateOnly Date, DateOnly? Again)? ReadDay(string day, DateOnly today)
    {
        if (day.Equals("today", StringComparison.OrdinalIgnoreCase)) return (today, null);
        if (day.Equals("tomorrow", StringComparison.OrdinalIgnoreCase)) return (today.AddDays(1), null);
        for (var i = 0; i < 7; i++)
        {
            var name = CultureInfo.InvariantCulture.DateTimeFormat.GetDayName(today.AddDays(i).DayOfWeek);
            if (day.Length >= 3 && name.StartsWith(day, StringComparison.OrdinalIgnoreCase)) return (today.AddDays(i), today.AddDays(i + 7));
        }
        if (DateOnly.TryParseExact(day, Dates, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return (date, null);
        return DateOnly.TryParseExact($"{day} {today.Year}", [.. DatesThisYear.Select(d => $"{d} yyyy")], CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
            ? (date, date.AddYears(1)) : null;
    }
}

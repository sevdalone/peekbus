namespace Peekbus.Features.Plans;

public sealed record ResendSpeed(int PerSecond, string Name, string Note)
{
    private const int FewestWorthSlowing = 10;

    public static IReadOnlyList<ResendSpeed> For(long count) => count <= FewestWorthSlowing ? []
        : [new(0, "As fast as possible", ""), .. new[] { 50, 10, 5, 1 }.Where(s => count > s).Select(s => new ResendSpeed(s, $"{s} a second", $"takes {About((double)count / s)}"))];

    public static string About(double seconds) => seconds switch
    {
        < 1.5 => "about 1 second",
        < 90 => $"about {Math.Round(seconds)} seconds",
        < 90 * 60 => $"about {Math.Round(seconds / 60)} minutes",
        _ => $"about {Math.Round(seconds / 3600)} hours",
    };
}

namespace Peekbus.Features.Bus;

public sealed class Drip(int perSecond, TimeProvider clock)
{
    private const int StepsPerSecond = 5;
    private const int SecondsHeld = 2;

    private readonly Lock _gate = new();
    private readonly long _start = clock.GetTimestamp();
    private TimeSpan _next;

    public static Drip? For(int perSecond, TimeProvider? clock = null) => perSecond > 0 ? new Drip(perSecond, clock ?? TimeProvider.System) : null;

    public int Step { get; } = Math.Max(1, perSecond / StepsPerSecond);
    public int MostHeld { get; } = perSecond * SecondsHeld;

    public async Task Take(int count, CancellationToken cancel)
    {
        TimeSpan wait;
        lock (_gate)
        {
            var now = clock.GetElapsedTime(_start);
            var turn = _next > now ? _next : now;
            _next = turn + TimeSpan.FromSeconds((double)count / perSecond);
            wait = turn - now;
        }
        if (wait > TimeSpan.Zero) await Task.Delay(wait, clock, cancel);
        cancel.ThrowIfCancellationRequested();
    }
}

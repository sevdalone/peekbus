namespace Peekbus.Features.Bus;

public sealed class Pace(double burst, double creditsPerSecond, TimeProvider clock)
{
    private const int StandardTierBurst = 500;
    private const double LeastWait = 0.005;
    private const int StandardTierShare = 600;

    private static readonly TimeSpan WorthSaying = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SamePause = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan Linger = TimeSpan.FromSeconds(1.5);

    private readonly Lock _gate = new();
    private double _spent;
    private long _filled = clock.GetTimestamp();
    private bool _isLifted;
    private int _waiting;
    private Pause _messages;
    private Pause _counts;

    public static Pace ForStandardTier() => new(StandardTierBurst, StandardTierShare, TimeProvider.System);

    public bool IsSlowed(bool countsToo)
    {
        lock (_gate) return !_isLifted && (IsOn(_messages) || (countsToo && IsOn(_counts)));
    }

    private bool IsOn(Pause pause) => pause.Until - pause.Since >= WorthSaying && Now - pause.Until <= Linger;

    private TimeSpan Now => clock.GetElapsedTime(0);

    private Pause Extend(Pause pause, TimeSpan wait) => new(Now - pause.Until > SamePause ? Now : pause.Since, Now + wait);

    public void Lift()
    {
        lock (_gate) _isLifted = true;
    }

    public async Task Take(int credits, CancellationToken cancel)
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            await Wait(credits, false, cancel);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    public Task TakeLast(int credits, CancellationToken cancel) => Wait(credits, true, cancel);

    private async Task Wait(int credits, bool givesWay, CancellationToken cancel)
    {
        while (true)
        {
            TimeSpan wait;
            lock (_gate)
            {
                if (_isLifted) return;
                Fill();
                if (_spent < burst && !(givesWay && Volatile.Read(ref _waiting) > 0))
                {
                    _spent += credits;
                    return;
                }
                wait = TimeSpan.FromSeconds(Math.Max(LeastWait, (_spent - burst + 1) / creditsPerSecond));
                if (givesWay) _counts = Extend(_counts, wait);
                else _messages = Extend(_messages, wait);
            }
            await Task.Delay(wait, clock, cancel);
        }
    }

    public void Spend(int credits)
    {
        lock (_gate)
        {
            Fill();
            _spent += credits;
        }
    }

    public void Settle(int taken, int used)
    {
        lock (_gate) _spent = Math.Max(0, _spent - taken + used);
    }

    private void Fill()
    {
        var now = clock.GetTimestamp();
        _spent = Math.Max(0, _spent - clock.GetElapsedTime(_filled, now).TotalSeconds * creditsPerSecond);
        _filled = now;
    }

    private readonly record struct Pause(TimeSpan Since, TimeSpan Until);
}

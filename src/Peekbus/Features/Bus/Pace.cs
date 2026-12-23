namespace Peekbus.Features.Bus;

public sealed class Pace(double burst, double creditsPerSecond, TimeProvider clock)
{
    private const int StandardTierBurst = 250;
    private const int StandardTierShare = 400;

    private readonly Lock _gate = new();
    private double _spent;
    private long _filled = clock.GetTimestamp();
    private bool _isLifted;

    public static Pace ForStandardTier() => new(StandardTierBurst, StandardTierShare, TimeProvider.System);

    public void Lift()
    {
        lock (_gate) _isLifted = true;
    }

    public async Task Take(int credits, CancellationToken cancel)
    {
        while (true)
        {
            TimeSpan wait;
            lock (_gate)
            {
                if (_isLifted) return;
                Fill();
                if (_spent < burst)
                {
                    _spent += credits;
                    return;
                }
                wait = TimeSpan.FromSeconds((_spent - burst + 1) / creditsPerSecond);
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
}

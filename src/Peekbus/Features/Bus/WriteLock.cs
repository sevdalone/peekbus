namespace Peekbus.Features.Bus;

public sealed class WriteLock(TimeProvider clock)
{
    public static readonly TimeSpan UnlockedFor = TimeSpan.FromMinutes(10);

    private DateTimeOffset _openUntil = DateTimeOffset.MinValue;

    public bool IsOpen => clock.GetUtcNow() < _openUntil;
    public TimeSpan Remaining => IsOpen ? _openUntil - clock.GetUtcNow() : TimeSpan.Zero;

    public void Open() => _openUntil = clock.GetUtcNow() + UnlockedFor;
    public void Close() => _openUntil = DateTimeOffset.MinValue;

    public void Demand()
    {
        if (!IsOpen) throw new NamespaceIsReadOnlyException();
    }
}

public sealed class NamespaceIsReadOnlyException() : InvalidOperationException("This namespace is read-only. Unlock it to change messages.");

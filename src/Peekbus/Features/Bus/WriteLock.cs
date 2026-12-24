namespace Peekbus.Features.Bus;

public sealed class WriteLock(TimeProvider clock, Func<bool>? isKeptReadOnly = null)
{
    public static readonly TimeSpan UsualLength = TimeSpan.FromMinutes(10);

    private DateTimeOffset _openUntil = DateTimeOffset.MinValue;

    public TimeSpan Length { get; private set; } = UsualLength;
    public bool IsBarred { get; private set; }
    public bool IsOpen => !IsBarred && clock.GetUtcNow() < _openUntil;
    public TimeSpan Remaining => IsOpen ? _openUntil - clock.GetUtcNow() : TimeSpan.Zero;
    public string UnlockLabel => IsBarred ? "Open Settings" : $"Unlock for {Length.TotalMinutes:F0} minutes";
    public string UnlockIcon => IsBarred ? "settings" : "lock-open";

    public void Check()
    {
        IsBarred = isKeptReadOnly?.Invoke() == true;
        if (IsBarred) Close();
    }

    public void Open()
    {
        Check();
        if (!IsBarred) _openUntil = clock.GetUtcNow() + Length;
    }

    public void Close() => _openUntil = DateTimeOffset.MinValue;

    public void Last(TimeSpan length)
    {
        Length = length;
        if (Remaining > length) _openUntil = clock.GetUtcNow() + length;
    }

    public void Demand()
    {
        Check();
        if (IsBarred) throw new NamespaceIsReadOnlyException("Changes are off for this connection. You can allow them in Settings.");
        if (!IsOpen) throw new NamespaceIsReadOnlyException("This connection is read-only. Unlock it to change messages.");
    }
}

public sealed class NamespaceIsReadOnlyException(string message) : InvalidOperationException(message);

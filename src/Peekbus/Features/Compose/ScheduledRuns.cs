using Peekbus.Features.Bus;
using Peekbus.Features.Connections;

namespace Peekbus.Features.Compose;

public sealed record ScheduledRun(string Target, IReadOnlyList<ScheduledMessage> Messages);

public sealed class ScheduledRuns(ConnectionStore store, Connection connection, TimeProvider clock)
{
    private readonly List<ScheduledRun> _runs = connection.Kind == ConnectionKind.Sample ? [] : store.Scheduled(connection);

    public IReadOnlyList<ScheduledRun> For(string target)
    {
        var now = clock.GetUtcNow();
        return [.. _runs.Where(r => r.Target == target && r.Messages.Any(m => m.Time > now)).Select(r => r with { Messages = [.. r.Messages.Where(m => m.Time > now)] })];
    }

    public void Add(ScheduledRun run)
    {
        _runs.Add(run);
        Keep();
    }

    public void Forget(ScheduledRun run)
    {
        var sequences = run.Messages.Select(m => m.Sequence).ToHashSet();
        _runs.RemoveAll(r => r.Target == run.Target && r.Messages.Any(m => sequences.Contains(m.Sequence)));
        Keep();
    }

    private void Keep()
    {
        var now = clock.GetUtcNow();
        _runs.RemoveAll(r => r.Messages.All(m => m.Time <= now));
        if (connection.Kind != ConnectionKind.Sample) store.KeepScheduled(connection, _runs);
    }
}

namespace Peekbus.Features.Bus;

public sealed class GuardedBus(IBus inner, WriteLock writeLock) : IBus
{
    public Task<IReadOnlyList<BusEntity>> ListEntities(CancellationToken cancel) => inner.ListEntities(cancel);

    public Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel) =>
        inner.Peek(entity, shelf, fromSequence, count, cancel);

    public Task<BatchOutcome> ResendDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel)
    {
        writeLock.Demand();
        return inner.ResendDeadLetters(entity, sequences, options, progress, cancel);
    }

    public Task<BatchOutcome> DeleteDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel)
    {
        writeLock.Demand();
        return inner.DeleteDeadLetters(entity, sequences, progress, cancel);
    }

    public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel)
    {
        writeLock.Demand();
        return inner.Purge(entity, shelf, progress, cancel);
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

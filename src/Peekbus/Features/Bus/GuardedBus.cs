namespace Peekbus.Features.Bus;

public sealed class GuardedBus(IBus inner, WriteLock writeLock) : IBus
{
    public Task Warm(BusEntity entity, Shelf shelf) => inner.Warm(entity, shelf);

    public bool IsSlowed(bool countsToo) => inner.IsSlowed(countsToo);

    public Task Check(CancellationToken cancel) => inner.Check(cancel);

    public Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel) => inner.ListEntities(progress, cancel);

    public Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel) => inner.Recount(entity, cancel);

    public Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel)
    {
        if (entity.ReadCost == ReadCost.UsesDelivery) writeLock.Demand();
        return inner.Peek(entity, shelf, fromSequence, count, cancel);
    }

    public Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long beforeSequence, int count, CancellationToken cancel) =>
        inner.PeekBack(entity, shelf, beforeSequence, count, cancel);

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

    public Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel)
    {
        writeLock.Demand();
        return inner.Send(target, message, times, progress, cancel);
    }

    public Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel)
    {
        writeLock.Demand();
        return inner.CancelScheduled(target, sequences, cancel);
    }

    public Task<BatchOutcome> DeleteDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, KeepCopies keep, IProgress<int> progress, CancellationToken cancel)
    {
        writeLock.Demand();
        return inner.DeleteDeadLetters(entity, sequences, keep, progress, cancel);
    }

    public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, KeepCopies keep, IProgress<int> progress, CancellationToken cancel)
    {
        writeLock.Demand();
        return inner.Purge(entity, shelf, keep, progress, cancel);
    }

    public Task<SentAgain> SendAgain(BusEntity entity, IReadOnlyList<ReadOnlyMemory<byte>> copies, IProgress<int> progress, CancellationToken cancel)
    {
        writeLock.Demand();
        return inner.SendAgain(entity, copies, progress, cancel);
    }

    public Task<SentAgain> SendAll(BusEntity target, IReadOnlyList<Outgoing> messages, bool keepsIds, IProgress<int> progress, CancellationToken cancel)
    {
        writeLock.Demand();
        return inner.SendAll(target, messages, keepsIds, progress, cancel);
    }

    public Task<IReadOnlyList<Described>> Describe(CancellationToken cancel) => inner.Describe(cancel);

    public Task<OneDescribed> DescribeOne(BusEntity entity, CancellationToken cancel) => inner.DescribeOne(entity, cancel);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

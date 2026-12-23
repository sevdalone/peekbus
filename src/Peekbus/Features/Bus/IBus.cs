namespace Peekbus.Features.Bus;

public interface IBus : IAsyncDisposable
{
    const int QuickRead = 250;

    Task Warm(BusEntity entity, Shelf shelf) => Task.CompletedTask;
    bool IsSlowed(bool countsToo) => false;
    Task Check(CancellationToken cancel);
    Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel);
    Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel);
    Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel);
    Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long beforeSequence, int count, CancellationToken cancel);
    Task<BatchOutcome> ResendDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel);
    Task<BatchOutcome> DeleteDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel);
    Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel);
    Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel);
    Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel);
}

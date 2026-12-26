namespace Peekbus.Features.Bus;

public delegate Task KeepCopies(IReadOnlyList<ReadOnlyMemory<byte>> messages);

public sealed class CopyFailedException(string message) : InvalidOperationException(message);

public sealed record SentAgain(IReadOnlyList<int> Sent, string Problem)
{
    public int Unsure { get; init; }
}

public interface IBus : IAsyncDisposable
{
    const int QuickRead = 250;

    Task Warm(BusEntity entity, Shelf shelf) => Task.CompletedTask;
    bool IsSlowed(bool countsToo) => false;
    Task Check(CancellationToken cancel);
    Task<bool> ReachesMessages(CancellationToken cancel) => Task.FromResult(true);
    Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel);
    Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel);
    Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel);
    Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long beforeSequence, int count, CancellationToken cancel);
    Task<BatchOutcome> Resend(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel);
    Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel);
    Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel);
    Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel);
    Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel);
    Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, KeepCopies keep, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException("This connection can’t keep copies.");
    Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, KeepCopies keep, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException("This connection can’t keep copies.");
    Task<SentAgain> SendAgain(BusEntity entity, IReadOnlyList<ReadOnlyMemory<byte>> copies, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException("This connection can’t send copies.");
    Task<SentAgain> SendAll(BusEntity target, IReadOnlyList<Outgoing> messages, bool keepsIds, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException("This connection can’t import messages.");
    Task<IReadOnlyList<Described>> Describe(CancellationToken cancel) => throw new NotSupportedException("This connection can’t be compared.");
    Task<OneDescribed> DescribeOne(BusEntity entity, CancellationToken cancel) => throw new NotSupportedException("Peekbus can’t read the settings here.");
}

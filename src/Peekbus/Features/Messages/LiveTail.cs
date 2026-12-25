using Peekbus.Features.Bus;

namespace Peekbus.Features.Messages;

public sealed record Arrivals(IReadOnlyList<BusMessage> Messages, long Counted);

public sealed class LiveTail
{
    private const int DeadWindow = 1000;
    private const int EmulatorWindow = 250;
    private const int PagesAtOnce = 4;
    private const int ChecksPerCount = 5;
    private const int PartitionBit = 48;
    private const long Unknown = -1;
    private long _last;
    private long _counted = Unknown;
    private int _checks;

    public bool IsNumberedInOrder => _last < 1L << PartitionBit;

    public void Restart()
    {
        (_last, _counted, _checks) = (0, Unknown, 0);
    }

    public void Took(long sequence) => _last = Math.Max(_last, sequence);

    public void Counted(long count) => _counted = count;

    public async Task<Arrivals> ReadNew(IBus bus, BusEntity entity, Shelf shelf, IReadOnlyList<MessageRow> loaded, bool isWhole, CancellationToken cancel) =>
        shelf == Shelf.Active ? new Arrivals(await ReadAfter(bus, entity, shelf, _last + 1, PagesAtOnce * IBus.QuickRead, cancel), Unknown) : await ReadDead(bus, entity, loaded, isWhole, cancel);

    private async Task<Arrivals> ReadDead(IBus bus, BusEntity entity, IReadOnlyList<MessageRow> loaded, bool isWhole, CancellationToken cancel)
    {
        if (_checks++ % ChecksPerCount != 0) return new Arrivals([], _counted);
        var window = entity.CountsByPeeking ? EmulatorWindow : DeadWindow;
        var from = loaded.Count > window ? loaded[^window].Message.Sequence : isWhole || loaded.Count == 0 ? 0 : loaded[0].Message.Sequence;
        var known = loaded.TakeLast(window).Select(r => r.Message.Key).ToHashSet();
        var count = (await bus.Recount(entity, cancel)).Count(Shelf.DeadLetters);
        if (count == _counted && !entity.CountsByPeeking) return new Arrivals([], count);
        var most = window + PagesAtOnce * IBus.QuickRead;
        var read = await ReadAfter(bus, entity, Shelf.DeadLetters, from, most, cancel);
        return new Arrivals([.. read.Where(m => !known.Contains(m.Key))], read.Count < most ? count : Unknown);
    }

    private static async Task<IReadOnlyList<BusMessage>> ReadAfter(IBus bus, BusEntity entity, Shelf shelf, long from, int most, CancellationToken cancel)
    {
        var found = new List<BusMessage>();
        while (found.Count < most)
        {
            var page = await bus.Peek(entity, shelf, from, IBus.QuickRead, cancel);
            found.AddRange(page);
            if (page.Count < IBus.QuickRead) break;
            from = page[^1].Sequence + 1;
        }
        return found;
    }
}

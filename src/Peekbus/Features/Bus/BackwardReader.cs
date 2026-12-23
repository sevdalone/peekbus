namespace Peekbus.Features.Bus;

public sealed class BackwardReader(Func<long, int, CancellationToken, Task<IReadOnlyList<BusMessage>>> peek)
{
    private const int PartitionBit = 48;
    private const int Probes = 32;
    private const int CloseEnough = 32;
    private const int Growth = 4;
    private long _lastEnd;

    public async Task<IReadOnlyList<BusMessage>?> Read(long before, int count, CancellationToken cancel)
    {
        var messages = new List<BusMessage>();
        if (before == long.MaxValue)
        {
            before = Math.Max(0, _lastEnd - count);
            var known = _lastEnd > 0 ? await peek(before, IBus.QuickRead, cancel) : [];
            if (known.Count is > 0 and < IBus.QuickRead) messages.AddRange(known);
            else if (await FindEnd(cancel) is { } found) before = found;
            else return null;
        }
        var window = (long)count;
        while (before > 0 && messages.Count < count)
        {
            var from = Math.Max(0, before - window);
            var asked = (int)Math.Min(count, before - from);
            var read = await peek(from, asked, cancel);
            if (read.Count == asked && asked < before - from && read[^1].Sequence < before - 1)
            {
                window = Math.Max(count, window / Growth);
                continue;
            }
            var end = before;
            var inside = read.TakeWhile(m => m.Sequence < end).ToList();
            messages.InsertRange(0, inside);
            before = from;
            if (inside.Count < count / Growth) window = Math.Min(window * Growth, 1L << PartitionBit);
        }
        if (messages.Count > 0) _lastEnd = Math.Max(_lastEnd, messages[^1].Sequence + 1);
        return messages;
    }

    private async Task<long?> FindEnd(CancellationToken cancel)
    {
        var (last, end) = await Narrow(0, 1L << PartitionBit, Enumerable.Range(0, PartitionBit).Select(k => 1L << k));
        if (last == 0) return 0;
        if (last >= 1L << PartitionBit) return null;
        while (end - last > CloseEnough)
        {
            var (low, width) = (last, end - last);
            (last, end) = await Narrow(last, end, Enumerable.Range(1, Probes - 1).Select(i => low + (long)((double)width * i / Probes)));
        }
        return end;

        async Task<(long Last, long End)> Narrow(long low, long high, IEnumerable<long> places)
        {
            var asked = places.ToArray();
            var answers = await Task.WhenAll(asked.Select(p => peek(p, 1, cancel)));
            for (var i = 0; i < asked.Length; i++)
            {
                if (answers[i] is [var message]) low = Math.Max(low, message.Sequence);
                else high = Math.Min(high, asked[i]);
            }
            return (low, Math.Max(high, low + 1));
        }
    }
}

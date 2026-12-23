using Azure.Messaging.ServiceBus;

namespace Peekbus.Features.Bus;

public sealed class Readers(int most) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Reader> _open = [];
    private long _turn;

    public bool IsEmpty { get { lock (_gate) return _open.Count == 0; } }

    public bool Has(string key) { lock (_gate) return _open.ContainsKey(key); }

    public async Task<T> Use<T>(string key, Func<ServiceBusReceiver> create, Func<ServiceBusReceiver, Task<T>> read)
    {
        Reader reader;
        lock (_gate)
        {
            if (!_open.TryGetValue(key, out reader!)) _open[key] = reader = new Reader(create());
            reader.Users++;
            reader.LastTurn = ++_turn;
        }
        try
        {
            return await read(reader.Receiver);
        }
        finally
        {
            foreach (var spare in Release(reader)) _ = Close(spare);
        }
    }

    private List<ServiceBusReceiver> Release(Reader reader)
    {
        lock (_gate)
        {
            reader.Users--;
            var spare = _open.Where(o => o.Value.Users == 0).OrderBy(o => o.Value.LastTurn).Take(_open.Count - most).ToList();
            foreach (var (key, _) in spare) _open.Remove(key);
            return [.. spare.Select(s => s.Value.Receiver)];
        }
    }

    private static async Task Close(ServiceBusReceiver receiver)
    {
        try
        {
            await receiver.DisposeAsync();
        }
        catch (Exception failure) when (failure is ServiceBusException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<ServiceBusReceiver> open;
        lock (_gate)
        {
            open = [.. _open.Values.Select(r => r.Receiver)];
            _open.Clear();
        }
        await Task.WhenAll(open.Select(Close));
    }

    private sealed class Reader(ServiceBusReceiver receiver)
    {
        public ServiceBusReceiver Receiver { get; } = receiver;
        public int Users { get; set; }
        public long LastTurn { get; set; }
    }
}

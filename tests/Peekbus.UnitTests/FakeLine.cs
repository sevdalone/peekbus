using System.Security.Cryptography;
using System.Text;
using Peekbus.Features.Bus;
using Peekbus.Features.Rabbit;
using RabbitMQ.Client;

namespace Peekbus.UnitTests;

internal sealed class FakeLine : IRabbitLine
{
    public sealed record Stored(string Exchange, string RoutingKey, BasicProperties Properties, byte[] Body);

    public bool IsReachable { get; set; }
    public Dictionary<string, List<Stored>> Queues { get; } = [];
    public HashSet<string> Full { get; } = [];
    public int BreaksAfter { get; set; } = int.MaxValue;
    public int Holds { get; private set; }

    public Task<IRabbitHold> Hold(BusEntity queue, int most, IReadOnlyCollection<long>? wanted, CancellationToken cancel)
    {
        if (!IsReachable) throw new RabbitUnreachable("Can’t reach amqp://localhost:5672, the address apps use for messages. If it is somewhere else, add this connection again and type it under Messages address.");
        Holds++;
        return Task.FromResult<IRabbitHold>(new Held(this, queue.Name, Queues[queue.Name].Take(most).ToList()));
    }

    public Task<IReadOnlyList<Delivery>> Publish(IReadOnlyList<Parcel> parcels)
    {
        if ((BreaksAfter -= parcels.Count) < 0) throw new RabbitException("The connection to RabbitMQ broke.");
        return Task.FromResult<IReadOnlyList<Delivery>>([.. parcels.Select(p =>
        {
            if (Full.Contains(p.Queue)) return Delivery.Refused;
            if (!Queues.TryGetValue(p.Queue, out var queue)) return Delivery.NoQueue;
            queue.Add(new Stored("", p.Queue, new BasicProperties(p.Properties), p.Body.ToArray()));
            return Delivery.Taken;
        })]);
    }

    public Task<long> Count(BusEntity queue, CancellationToken cancel) => IsReachable ? Task.FromResult((long)Queues[queue.Name].Count) : throw new RabbitUnreachable("Can’t reach it.");

    public static IReadOnlyList<BusMessage> Shown(string queue, IReadOnlyList<Stored> stored) => [.. View(queue, stored).Select(h => h.Message)];

    private static List<HeldMessage> View(string queue, IReadOnlyList<Stored> stored)
    {
        var marks = new RabbitMarks();
        return [.. stored.Select((s, i) =>
        {
            var message = new RabbitMessage(s.Body.Length, false, s.Exchange, s.RoutingKey, "", "", RabbitTable.ToJson(s.Properties));
            var shown = s.Body[..Math.Min(s.Body.Length, RabbitBus.BodyLimit)];
            var look = RabbitMarks.Look(message, shown);
            var whole = s.Body.Length > shown.Length ? Convert.ToHexString(SHA256.HashData(s.Body)) : "";
            return new HeldMessage((ulong)i + 1, RabbitMessages.ToBusMessage(message, i + 1, queue, marks.Next(look), shown, new Unpacker()), s.Properties, s.Body, look, whole);
        })];
    }

    private sealed class Held(FakeLine line, string queue, List<Stored> stored) : IRabbitHold
    {
        public IReadOnlyList<HeldMessage> Messages { get; } = View(queue, stored);
        public Task Remove(IReadOnlyList<HeldMessage> messages)
        {
            foreach (var message in messages) line.Queues[queue].Remove(stored[(int)message.Tag - 1]);
            return Task.CompletedTask;
        }
        public Task Settle() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public static Stored Dead(int number, string from, byte[]? body = null, Dictionary<string, object?>? headers = null) => new("failed", from, new BasicProperties
    {
        MessageId = $"order-{number}", ContentType = "application/json", UserId = "shop",
        Headers = new Dictionary<string, object?>(headers ?? [])
        {
            ["tenant"] = "north"u8.ToArray(), ["x-first-death-reason"] = "rejected"u8.ToArray(),
            ["x-death"] = new List<object?> { new Dictionary<string, object?> { ["count"] = 1L, ["queue"] = Encoding.UTF8.GetBytes(from), ["reason"] = "rejected"u8.ToArray(), ["time"] = new AmqpTimestamp(1_797_000_000 + number) } },
        },
    }, body ?? Encoding.UTF8.GetBytes($$"""{"orderId":{{number}}}"""));
}

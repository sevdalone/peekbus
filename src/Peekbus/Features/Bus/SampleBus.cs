using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Peekbus.Features.Bus;

public sealed class SampleBus : IBus
{
    private sealed record Shape(EntityKind Kind, string Name, string Topic, int Active, int Dead, string ForwardsTo, int NotDelivered = 0, int Deferred = 0);

    private static readonly Shape[] Shapes =
    [
        new(EntityKind.Topic, "orders", "", 0, 0, ""),
        new(EntityKind.Subscription, "billing", "orders", 38, 214, ""),
        new(EntityKind.Subscription, "inventory", "orders", 0, 0, "pick-and-pack"),
        new(EntityKind.Subscription, "email-receipts", "orders", 0, 0, "receipt-email"),
        new(EntityKind.Subscription, "audit", "orders", 5, 0, "", 0, 2),
        new(EntityKind.Topic, "payments", "", 0, 0, ""),
        new(EntityKind.Subscription, "ledger", "payments", 4, 12, ""),
        new(EntityKind.Subscription, "receipts", "payments", 0, 0, "receipt-email"),
        new(EntityKind.Topic, "shipments", "", 0, 0, ""),
        new(EntityKind.Subscription, "labels", "shipments", 0, 0, "label-printing"),
        new(EntityKind.Subscription, "tracking", "shipments", 0, 0, "webhook-out"),
        new(EntityKind.Topic, "customers", "", 0, 0, ""),
        new(EntityKind.Subscription, "crm-sync", "customers", 0, 0, "webhook-out"),
        new(EntityKind.Queue, "payment-capture", "", 6, 41, ""),
        new(EntityKind.Queue, "refunds", "", 0, 0, ""),
        new(EntityKind.Queue, "pick-and-pack", "", 12, 0, "", 3),
        new(EntityKind.Queue, "label-printing", "", 1, 2, ""),
        new(EntityKind.Queue, "receipt-email", "", 0, 0, ""),
        new(EntityKind.Queue, "nightly-export", "", 0, 0, ""),
        new(EntityKind.Queue, "webhook-out", "", 23, 7, ""),
    ];

    private const string PackingQueue = "webhook-out";

    private static readonly (string Type, string Description)[] Errors =
    [
        ("Northwind.Payments.PaymentGatewayTimeoutException", "Gateway did not answer in 30 s"),
        ("Northwind.Payments.InvalidCurrencyException", "Currency XBT is not supported"),
        ("Northwind.Customers.CustomerNotFoundException", "No customer with this ID"),
    ];

    private readonly Dictionary<(string, Shelf), List<BusMessage>> _messages = [];
    private readonly Lock _gate = new();
    private readonly List<(string Topic, BusMessage Message)> _waiting = [];
    private readonly TimeProvider _clock;
    private long _nextSequence = 90_000;

    public SampleBus(TimeProvider clock)
    {
        _clock = clock;
        var now = clock.GetUtcNow();
        foreach (var shape in Shapes.Where(s => s.Kind != EntityKind.Topic))
        {
            var key = shape.Topic.Length > 0 ? $"{shape.Topic}/{shape.Name}" : shape.Name;
            _messages[(key, Shelf.Active)] = Fill(shape.Active, now, Shelf.Active, shape.Name, shape.Deferred);
            _messages[(key, Shelf.NotDelivered)] = Fill(shape.NotDelivered, now, Shelf.NotDelivered, shape.Name);
            _messages[(key, Shelf.DeadLetters)] = Fill(shape.Dead, now, Shelf.DeadLetters, shape.Name);
        }
    }

    private static List<BusMessage> Fill(int count, DateTimeOffset now, Shelf shelf, string name, int deferred = 0) =>
        [.. Enumerable.Range(0, count).Select(i => Make(i, count, now, shelf, name == PackingQueue, i >= count - deferred))];

    private static BusMessage Make(int i, int count, DateTimeOffset now, Shelf shelf, bool isPacked, bool isDeferred)
    {
        var order = 70_000 + i * 7;
        var dead = shelf == Shelf.DeadLetters;
        var stuck = shelf == Shelf.NotDelivered;
        var (type, description) = Errors[(i % 10) switch { 3 => 1, 7 => 2, _ => 0 }];
        var subject = (i % 6) switch { 2 => "OrderAmended", 4 => "OrderCancelled", _ => "OrderPlaced" };
        var body = $$"""
            {
              "orderId": "ORD-{{order}}",
              "customerId": "C-{{2000 + i * 13 % 900}}",
              "currency": "EUR",
              "total": {{18 + i * 37 % 400}}.50,
              "payment": {
                "gateway": "primary",
                "timeoutSeconds": 30
              },
              "lines": [
                { "sku": "TEA-114", "qty": 2 },
                { "sku": "MUG-020", "qty": 1 }
              ],
              "channel": "web"
            }
            """;
        return new BusMessage
        {
            Sequence = 88_000 + i * 3,
            Enqueued = now - TimeSpan.FromMinutes(18) - TimeSpan.FromSeconds((count - i) * 3.7),
            Body = Encoding.UTF8.GetBytes(body),
            PackedSize = isPacked ? Packed.Pack(Encoding.UTF8.GetBytes(body)).Length : 0,
            Subject = subject,
            MessageId = $"{order:x8}{i:x4}",
            CorrelationId = $"{(uint)(i * 7919 + 48271) * 2654435761u:x8}",
            SessionId = $"customer-{2000 + i * 13 % 900}",
            ContentType = "application/json",
            IsDeferred = isDeferred,
            DeliveryCount = dead ? 10 : 1,
            DeadLetterReason = dead ? "MaxDeliveryCountExceeded" : stuck ? "The messaging entity label-printing is currently disabled for Send operations" : "",
            DeadLetterDescription = dead ? description : "",
            GoingTo = stuck ? "label-printing" : "",
            Properties = dead
                ? [new("ExceptionType", type), new("Source", "storefront"), new("Attempt-Host", "billing-worker-2")]
                : [new("Source", "storefront")],
        };
    }

    public Task Check(CancellationToken cancel) => Task.CompletedTask;

    public Task<OneDescribed> DescribeOne(BusEntity entity, CancellationToken cancel)
    {
        IReadOnlyList<Setting> kept = [new("Messages expire after", "14 days"), new("Status", "Active")];
        if (entity.Kind == EntityKind.Topic) return Task.FromResult(new OneDescribed([new("Keeps order", "Yes"), new("Drops duplicates", "No"), new("Largest size", "1,024 MB"), .. kept]));
        IReadOnlyList<Setting> settings =
        [
            new("Lock lasts", "1 minute"), new("Tries before dead letter", "10"), new("Expired messages", "Go to dead letters"),
            new("Forwards to", entity.Forwards ? entity.ForwardsTo : "Nowhere"), new("Needs sessions", "No"), .. kept,
        ];
        return Task.FromResult(entity.Kind == EntityKind.Queue ? new OneDescribed(settings) : new OneDescribed(settings, "Rules")
        {
            Rules = entity.Name == "billing" ? [new("large-orders", "sys.Label = 'OrderPlaced' AND total > 250, then SET priority = 'high'"), new("order-events", "sys.Label IN ('OrderPlaced', 'OrderAmended', 'OrderCancelled')")] : [new("$Default", "Every message")],
        });
    }

    public async Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel) =>
        (await ListEntities(null, cancel)).First(e => e.Key == entity.Key && e.Kind == entity.Kind);

    public Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel)
    {
        lock (_gate)
        {
            Deliver();
            IReadOnlyList<BusEntity> entities = [.. Shapes.Select(s =>
            {
                var entity = new BusEntity(s.Kind, s.Name, s.Topic) { ForwardsTo = s.ForwardsTo };
                return entity.HoldsMessages
                    ? entity with { Active = _messages[(entity.Key, Shelf.Active)].Count(m => m.ScheduledFor is null), Scheduled = _messages[(entity.Key, Shelf.Active)].Count(m => m.ScheduledFor is not null), DeadLetters = _messages[(entity.Key, Shelf.DeadLetters)].Count, NotDelivered = _messages[(entity.Key, Shelf.NotDelivered)].Count }
                    : entity;
            })];
            return Task.FromResult(entities);
        }
    }

    public Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel)
    {
        lock (_gate)
        {
            Deliver();
            return Task.FromResult<IReadOnlyList<BusMessage>>([.. _messages[(entity.Key, shelf)].Where(m => m.Sequence >= fromSequence).Take(count)]);
        }
    }

    public Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long beforeSequence, int count, CancellationToken cancel)
    {
        lock (_gate)
        {
            Deliver();
            return Task.FromResult<IReadOnlyList<BusMessage>?>([.. _messages[(entity.Key, shelf)].Where(m => m.Sequence < beforeSequence).TakeLast(count)]);
        }
    }

    public async Task<BatchOutcome> Resend(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel)
    {
        if (Drip.For(options.PerSecond) is { } drip)
        {
            var (done, missing) = (0, 0);
            foreach (var part in sequences.Order().Chunk(drip.Step))
            {
                try
                {
                    await drip.Take(part.Length, cancel);
                }
                catch (OperationCanceledException)
                {
                    return new BatchOutcome(done, missing, 0, "Stopped before finishing.");
                }
                var outcome = await Resend(entity, shelf, part, options with { PerSecond = 0 }, new Progress<int>(), cancel);
                missing += outcome.NotFound;
                progress.Report(done += outcome.Done);
            }
            return new BatchOutcome(done, missing, 0, "");
        }
        var taken = Take(entity, shelf, sequences);
        lock (_gate)
            foreach (var receiver in options.Target is { } target ? ReceiversOf(target) : Receivers(entity))
                foreach (var message in taken)
                    _messages[(receiver, Shelf.Active)].Add(Renewed(message, options));
        progress.Report(taken.Count);
        await Task.Yield();
        return new BatchOutcome(taken.Count, sequences.Count - taken.Count, 0, "");
    }

    private static IEnumerable<string> ReceiversOf(BusEntity target) => Receivers(target.Kind == EntityKind.Topic ? new BusEntity(EntityKind.Subscription, "", target.Name) : target);

    private static IEnumerable<string> Receivers(BusEntity entity) =>
        entity.Kind == EntityKind.Queue
            ? [entity.Key]
            : Shapes.Where(s => s.Topic == entity.Topic).Select(s => s.ForwardsTo.Length > 0 ? s.ForwardsTo : $"{s.Topic}/{s.Name}");

    private BusMessage Renewed(BusMessage message, ResendOptions options) => new()
    {
        Sequence = _nextSequence++,
        Enqueued = message.Enqueued,
        Body = options.EditedBodies.TryGetValue(message.Sequence, out var edited) ? Encoding.UTF8.GetBytes(edited) : message.Body,
        PackedSize = !message.IsPacked ? 0 : edited is null ? message.PackedSize : Packed.Pack(Encoding.UTF8.GetBytes(edited)).Length,
        Subject = message.Subject,
        MessageId = options.KeepMessageIds ? message.MessageId : Guid.NewGuid().ToString("N"),
        CorrelationId = message.CorrelationId,
        SessionId = message.SessionId,
        ContentType = message.ContentType,
        Properties = !options.EditedProperties.TryGetValue(message.Sequence, out var values) ? message.Properties
            : [.. message.Properties.Select(p => values.TryGetValue(p.Name, out var value) ? p with { Value = value, Raw = PropertyValue.Widen(p.Raw, value) } : p)],
    };

    public Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel)
    {
        var taken = Take(entity, shelf, sequences);
        progress.Report(taken.Count);
        return Task.FromResult(new BatchOutcome(taken.Count, sequences.Count - taken.Count, 0, ""));
    }

    public async Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, KeepCopies keep, IProgress<int> progress, CancellationToken cancel)
    {
        await Keep(entity, shelf, m => MayTake(m, shelf) && sequences.Contains(m.Sequence), keep);
        return await Delete(entity, shelf, sequences, progress, cancel);
    }

    public async Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, KeepCopies keep, IProgress<int> progress, CancellationToken cancel)
    {
        await Keep(entity, shelf, MayPurge, keep);
        return await Purge(entity, shelf, progress, cancel);
    }

    private Task Keep(BusEntity entity, Shelf shelf, Func<BusMessage, bool> isChosen, KeepCopies keep)
    {
        List<ReadOnlyMemory<byte>> copies;
        lock (_gate) copies = [.. _messages[(entity.Key, shelf)].Where(isChosen).Select(m => (ReadOnlyMemory<byte>)JsonSerializer.SerializeToUtf8Bytes(
            new SampleCopy(m.IsPacked ? Packed.Pack(m.Body.Span) : m.Body.ToArray(), m.Subject, m.CorrelationId, m.SessionId, m.ContentType, m.Properties.ToDictionary(p => p.Name, p => p.Value)), SampleJson.Default.SampleCopy))];
        return copies.Count == 0 ? Task.CompletedTask : keep(copies);
    }

    public Task<SentAgain> SendAgain(BusEntity entity, IReadOnlyList<ReadOnlyMemory<byte>> copies, IProgress<int> progress, CancellationToken cancel)
    {
        lock (_gate)
            foreach (var copy in copies)
            {
                var message = JsonSerializer.Deserialize(copy.Span, SampleJson.Default.SampleCopy)!;
                var text = new Unpacker().Read(message.Body);
                foreach (var receiver in Receivers(entity))
                    _messages[(receiver, Shelf.Active)].Add(new BusMessage
                    {
                        Sequence = _nextSequence++, Enqueued = _clock.GetUtcNow(), Body = text ?? message.Body, PackedSize = text is null ? 0 : message.Body.Length, Subject = message.Subject, MessageId = Guid.NewGuid().ToString("N"),
                        CorrelationId = message.CorrelationId, SessionId = message.SessionId, ContentType = message.ContentType, Properties = [.. message.Properties.Select(p => new MessageProperty(p.Key, p.Value))],
                    });
            }
        progress.Report(copies.Count);
        return Task.FromResult(new SentAgain([.. Enumerable.Range(0, copies.Count)], ""));
    }

    public Task<SentAgain> SendAll(BusEntity target, IReadOnlyList<Outgoing> messages, bool keepsIds, IProgress<int> progress, CancellationToken cancel)
    {
        lock (_gate)
            foreach (var message in messages)
            {
                var written = Write(message, keepsIds ? message.IdFor(0, 1) : Guid.NewGuid().ToString("N"), null);
                if (target.Kind == EntityKind.Queue) _messages[(target.Key, Shelf.Active)].Add(written);
                else Fan(target.SendTarget, written);
            }
        progress.Report(messages.Count);
        return Task.FromResult(new SentAgain([.. Enumerable.Range(0, messages.Count)], ""));
    }

    private static bool MayPurge(BusMessage message) => message is { ScheduledFor: null, IsDeferred: false };

    private static bool MayTake(BusMessage message, Shelf shelf) => shelf != Shelf.Active || message.IsDeferred;

    private List<BusMessage> Take(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences)
    {
        var wanted = sequences.ToHashSet();
        lock (_gate)
        {
            var taken = _messages[(entity.Key, shelf)].Where(m => MayTake(m, shelf) && wanted.Contains(m.Sequence)).ToList();
            _messages[(entity.Key, shelf)].RemoveAll(taken.Contains);
            return taken;
        }
    }

    public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel)
    {
        lock (_gate)
        {
            var count = _messages[(entity.Key, shelf)].RemoveAll(m => MayPurge(m));
            progress.Report(count);
            return Task.FromResult(new BatchOutcome(count, 0, 0, ""));
        }
    }

    public Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel)
    {
        var scheduled = new List<ScheduledMessage>();
        lock (_gate)
        {
            for (var i = 0; i < times.Count; i++)
            {
                var written = Write(message, message.IdFor(i, times.Count), times[i]);
                if (times[i] is { } time) scheduled.Add(new ScheduledMessage(written.Sequence, time));
                if (target.Kind == EntityKind.Queue) _messages[(target.Key, Shelf.Active)].Add(written);
                else if (times[i] is not null) _waiting.Add((target.SendTarget, written));
                else Fan(target.SendTarget, written);
            }
        }
        progress.Report(times.Count);
        return Task.FromResult(new SendOutcome(times.Count - scheduled.Count, scheduled, ""));
    }

    public Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel)
    {
        var wanted = sequences.ToHashSet();
        lock (_gate)
        {
            Deliver();
            var done = target.Kind == EntityKind.Queue
                ? _messages[(target.Key, Shelf.Active)].RemoveAll(m => m.ScheduledFor is not null && wanted.Contains(m.Sequence))
                : _waiting.RemoveAll(w => wanted.Contains(w.Message.Sequence));
            return Task.FromResult(new BatchOutcome(done, sequences.Count - done, 0, ""));
        }
    }

    private void Fan(string topic, BusMessage message)
    {
        foreach (var receiver in Receivers(new BusEntity(EntityKind.Subscription, "", topic))) _messages[(receiver, Shelf.Active)].Add(Arrived(message));
    }

    private void Deliver()
    {
        var now = _clock.GetUtcNow();
        foreach (var (topic, message) in _waiting.Where(w => w.Message.ScheduledFor <= now).ToList()) Fan(topic, message);
        _waiting.RemoveAll(w => w.Message.ScheduledFor <= now);
        foreach (var shelf in _messages.Values)
            for (var i = 0; i < shelf.Count; i++)
                if (shelf[i].ScheduledFor <= now) shelf[i] = Arrived(shelf[i]);
    }

    private BusMessage Write(Outgoing message, string id, DateTimeOffset? time) => Write(message, id, time, new Unpacker().Read(message.Body));

    private BusMessage Write(Outgoing message, string id, DateTimeOffset? time, byte[]? text) => new()
    {
        Sequence = _nextSequence++,
        Enqueued = _clock.GetUtcNow(),
        ScheduledFor = time,
        Body = text ?? message.Body,
        PackedSize = text is null ? 0 : message.Body.Length,
        Subject = message.Subject,
        MessageId = id,
        CorrelationId = message.CorrelationId,
        SessionId = message.SessionId,
        ContentType = message.ContentType,
        ReplyTo = message.ReplyTo,
        ReplyToSessionId = message.ReplyToSessionId,
        To = message.To,
        Properties = [.. message.Properties.Select(p => new MessageProperty(p.Key, Convert.ToString(p.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "", p.Value))],
    };

    private BusMessage Arrived(BusMessage message) => new()
    {
        Sequence = _nextSequence++,
        Enqueued = message.ScheduledFor ?? message.Enqueued,
        Body = message.Body,
        PackedSize = message.PackedSize,
        Subject = message.Subject,
        MessageId = message.MessageId,
        CorrelationId = message.CorrelationId,
        SessionId = message.SessionId,
        ContentType = message.ContentType,
        ReplyTo = message.ReplyTo,
        ReplyToSessionId = message.ReplyToSessionId,
        To = message.To,
        Properties = message.Properties,
    };

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed record SampleCopy(byte[] Body, string Subject, string CorrelationId, string SessionId, string ContentType, Dictionary<string, string> Properties);

[JsonSerializable(typeof(SampleCopy))]
internal sealed partial class SampleJson : JsonSerializerContext;

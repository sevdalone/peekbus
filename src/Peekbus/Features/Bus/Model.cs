using System.Text;

namespace Peekbus.Features.Bus;

public enum EntityKind { Queue, Topic, Subscription }

public enum Shelf { Active, DeadLetters, NotDelivered }

public enum Broker { ServiceBus, RabbitMq }

public enum ReadCost { None, MarksRedelivered, UsesDelivery, Unreadable }

public sealed record BusEntity(EntityKind Kind, string Name, string Topic = "")
{
    public const int PeekedCountLimit = 100;

    public long Active { get; init; }
    public long DeadLetters { get; init; }
    public long NotDelivered { get; init; }
    public long Stuck => DeadLetters + NotDelivered;
    public long Scheduled { get; init; }
    public bool RequiresSession { get; init; }
    public bool DetectsDuplicates { get; init; }
    public bool IsPartitioned { get; init; }
    public string ForwardsTo { get; init; } = "";
    public bool CountsByPeeking { get; init; }
    public Broker Broker { get; init; }
    public ReadCost ReadCost { get; init; }
    public const long UnknownDeliveryLimit = -1;
    public long DeliveryLimit { get; init; }
    public string QueueType { get; init; } = "";
    public string Route { get; init; } = "";
    public string BindingKey { get; init; } = "";
    public string DeadLettersTo { get; init; } = "";
    public bool IsDeadLetterQueue { get; init; }

    public bool IsRabbit => Broker == Broker.RabbitMq;
    public bool IsBinding => IsRabbit && Kind == EntityKind.Subscription;
    public bool TakesNoMessages { get; init; }
    public bool MaySend => !IsBinding && !TakesNoMessages;
    public bool MayFix => !IsRabbit || Kind == EntityKind.Queue && ReadCost == ReadCost.MarksRedelivered;
    public bool MayPurge => !IsRabbit || Kind == EntityKind.Queue && ReadCost != ReadCost.Unreadable;
    public bool MayRead => ReadCost is ReadCost.None or ReadCost.MarksRedelivered;
    public Shelf? OnlyShelf => IsRabbit && Kind == EntityKind.Queue ? IsDeadLetterQueue ? Shelf.DeadLetters : Shelf.Active : null;
    public bool ToExchange { get; init; }
    public string Key => IsRabbit && Kind == EntityKind.Topic ? $"{Name} (exchange)" : IsBinding ? $"{Topic}/{Name}/{Route}" : Kind == EntityKind.Subscription ? $"{Topic}/{Name}" : Name;
    public string ShortName => Last(Name);
    public string Path => !IsRabbit && Name.LastIndexOf('/') is > 0 and var end ? Name[..end] : "";
    public string ShortTopic => Last(Topic);
    public string ShortTarget => Last(ForwardsTo);
    public bool ShowsForward => Forwards && !IsBinding;
    public bool Forwards => ForwardsTo.Length > 0;
    public string SendTarget => Kind == EntityKind.Subscription ? Topic : Name;
    public bool HoldsMessages => Kind != EntityKind.Topic && !IsBinding;
    public long Count(Shelf shelf) => shelf switch { Shelf.Active => Active, Shelf.NotDelivered => NotDelivered, _ => DeadLetters };
    public bool HidesMessages(Shelf shelf) => shelf == Shelf.Active && Forwards && !IsRabbit;
    public bool MayHoldMore(Shelf shelf) => CountsByPeeking && Count(shelf) >= PeekedCountLimit;
    private string Last(string name) => IsRabbit ? name : name[(name.LastIndexOf('/') + 1)..];
    public string CountText(Shelf shelf) => $"{Count(shelf):N0}{(MayHoldMore(shelf) ? "+" : "")}";
}

public sealed record MessageProperty(string Name, string Value, object? Raw = null)
{
    public bool IsOwn { get; init; } = true;
    public string? Before { get; init; }
    public bool IsEdited => Before is not null;
}

public sealed class BusMessage
{
    private readonly long? _key;
    private string? _text;

    public required long Sequence { get; init; }
    public long Key { get => _key ?? Sequence; init => _key = value; }
    public string Origin { get; init; } = "";
    public required DateTimeOffset Enqueued { get; init; }
    public bool IsTimed => Enqueued != default;
    public string Exchange { get; init; } = "";
    public string RoutingKey { get; init; } = "";
    public long FullSize { get; init; }
    public bool IsCut => FullSize > Body.Length;
    public long PackedSize { get; init; }
    public bool IsPacked => PackedSize > 0;
    public long Size => IsPacked ? PackedSize : Math.Max(FullSize, Body.Length);
    public required ReadOnlyMemory<byte> Body { get; init; }
    public string Subject { get; init; } = "";
    public bool IsSubjectOwn { get; init; } = true;
    public string MessageId { get; init; } = "";
    public string CorrelationId { get; init; } = "";
    public string SessionId { get; init; } = "";
    public string ContentType { get; init; } = "";
    public string ReplyTo { get; init; } = "";
    public string ReplyToSessionId { get; init; } = "";
    public string To { get; init; } = "";
    public string GoingTo { get; init; } = "";
    public DateTimeOffset? ScheduledFor { get; init; }
    public bool IsDeferred { get; init; }
    public string State => IsDeferred ? "Deferred" : ScheduledFor is not null ? "Scheduled" : "";
    public int DeliveryCount { get; init; }
    public string DeadLetterReason { get; init; } = "";
    public string DeadLetterDescription { get; init; } = "";
    public bool IsEditable { get; init; } = true;
    public bool IsPlaceholder { get; init; }
    public IReadOnlyList<MessageProperty> Properties { get; init; } = [];

    public string Text => _text ??= Encoding.UTF8.GetString(Body.Span);
    public string Error => field ??= ErrorLabel.For(this);
}

public sealed record MessageEdit(string? Body, IReadOnlyDictionary<string, string> Properties)
{
    public static IReadOnlyDictionary<string, string> None { get; } = new Dictionary<string, string>();
    public bool IsEmpty => Body is null && Properties.Count == 0;
}

public sealed record ResendOptions(bool KeepMessageIds, IReadOnlyDictionary<long, string> EditedBodies)
{
    public BusEntity? Target { get; init; }
    public IReadOnlyDictionary<long, IReadOnlyDictionary<string, string>> EditedProperties { get; init; } = new Dictionary<long, IReadOnlyDictionary<string, string>>();
    public int PerSecond { get; init; }
    public IReadOnlyDictionary<long, string> NewIds { get; init; } = new Dictionary<long, string>();
    public string IdFor(long sequence, string original) => KeepMessageIds ? original : NewIds.TryGetValue(sequence, out var id) ? id : Guid.NewGuid().ToString("N");
    public static ResendOptions Default { get; } = new(false, new Dictionary<long, string>());
}

public sealed record BatchOutcome(int Done, int NotFound, int SentButNotRemoved, string Problem)
{
    public int Unsure { get; init; }
    public bool IsClean => NotFound == 0 && SentButNotRemoved == 0 && Problem.Length == 0;
}

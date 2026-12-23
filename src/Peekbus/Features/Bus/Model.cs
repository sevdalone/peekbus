using System.Text;

namespace Peekbus.Features.Bus;

public enum EntityKind { Queue, Topic, Subscription }

public enum Shelf { Active, DeadLetters }

public sealed record BusEntity(EntityKind Kind, string Name, string Topic = "")
{
    public const int PeekedCountLimit = 100;

    public long Active { get; init; }
    public long DeadLetters { get; init; }
    public long Scheduled { get; init; }
    public bool RequiresSession { get; init; }
    public bool DetectsDuplicates { get; init; }
    public bool IsPartitioned { get; init; }
    public string ForwardsTo { get; init; } = "";
    public bool CountsByPeeking { get; init; }

    public string Key => Kind == EntityKind.Subscription ? $"{Topic}/{Name}" : Name;
    public string ShortName => Name[(Name.LastIndexOf('/') + 1)..];
    public string Path => Name.LastIndexOf('/') is > 0 and var end ? Name[..end] : "";
    public string ShortTopic => Topic[(Topic.LastIndexOf('/') + 1)..];
    public string ShortTarget => ForwardsTo[(ForwardsTo.LastIndexOf('/') + 1)..];
    public bool Forwards => ForwardsTo.Length > 0;
    public string SendTarget => Kind == EntityKind.Subscription ? Topic : Name;
    public bool HoldsMessages => Kind != EntityKind.Topic;
    public long Count(Shelf shelf) => shelf == Shelf.Active ? Active : DeadLetters;
    public bool MayHoldMore(Shelf shelf) => CountsByPeeking && Count(shelf) >= PeekedCountLimit;
    public string CountText(Shelf shelf) => $"{Count(shelf):N0}{(MayHoldMore(shelf) ? "+" : "")}";
}

public sealed record MessageProperty(string Name, string Value, object? Raw = null);

public sealed class BusMessage
{
    private string? _text;

    public required long Sequence { get; init; }
    public required DateTimeOffset Enqueued { get; init; }
    public required ReadOnlyMemory<byte> Body { get; init; }
    public string Subject { get; init; } = "";
    public string MessageId { get; init; } = "";
    public string CorrelationId { get; init; } = "";
    public string SessionId { get; init; } = "";
    public string ContentType { get; init; } = "";
    public string ReplyTo { get; init; } = "";
    public string ReplyToSessionId { get; init; } = "";
    public string To { get; init; } = "";
    public DateTimeOffset? ScheduledFor { get; init; }
    public int DeliveryCount { get; init; }
    public string DeadLetterReason { get; init; } = "";
    public string DeadLetterDescription { get; init; } = "";
    public bool IsEditable { get; init; } = true;
    public IReadOnlyList<MessageProperty> Properties { get; init; } = [];

    public string Text => _text ??= Encoding.UTF8.GetString(Body.Span);
    public string Error => field ??= ErrorLabel.For(this);
}

public sealed record ResendOptions(bool KeepMessageIds, IReadOnlyDictionary<long, string> EditedBodies)
{
    public static ResendOptions Default { get; } = new(false, new Dictionary<long, string>());
}

public sealed record BatchOutcome(int Done, int NotFound, int SentButNotRemoved, string Problem)
{
    public bool IsClean => NotFound == 0 && SentButNotRemoved == 0 && Problem.Length == 0;
}

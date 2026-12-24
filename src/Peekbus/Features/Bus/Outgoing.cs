namespace Peekbus.Features.Bus;

public sealed record Outgoing(ReadOnlyMemory<byte> Body)
{
    public string Subject { get; init; } = "";
    public string MessageId { get; init; } = "";
    public string CorrelationId { get; init; } = "";
    public string SessionId { get; init; } = "";
    public string ContentType { get; init; } = "";
    public string ReplyTo { get; init; } = "";
    public string ReplyToSessionId { get; init; } = "";
    public string To { get; init; } = "";
    public string RoutingKey { get; init; } = "";
    public IReadOnlyDictionary<string, string> Carried { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, object> Properties { get; init; } = new Dictionary<string, object>();

    public string IdFor(int index, int total) =>
        MessageId.Length == 0 ? Guid.NewGuid().ToString("N") : total == 1 ? MessageId : $"{MessageId}-{index + 1}";
}

public sealed record ScheduledMessage(long Sequence, DateTimeOffset Time);

public sealed record SendOutcome(int Sent, IReadOnlyList<ScheduledMessage> Scheduled, string Problem)
{
    public int Done => Sent + Scheduled.Count;
}

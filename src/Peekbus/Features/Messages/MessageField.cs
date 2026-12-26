using System.Text.Json.Serialization;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Messages;

public enum FieldSource { Error, Detail, Property, Body }

public sealed record MessageField(FieldSource Source, string Key)
{
    private static readonly (string Key, string Label, Func<BusMessage, string> Read)[] Known =
    [
        ("subject", "Subject", m => m.IsSubjectOwn ? m.Subject : ""), ("messageId", "Message ID", m => m.MessageId), ("correlationId", "Correlation ID", m => m.CorrelationId), ("sessionId", "Session ID", m => m.SessionId),
        ("contentType", "Content type", m => m.ContentType), ("tries", "Tries", m => m.DeliveryCount.ToString()), ("reason", "Reason", m => m.DeadLetterReason), ("description", "Description", m => m.DeadLetterDescription),
        ("state", "State", m => m.State), ("replyTo", "Reply to", m => m.ReplyTo), ("to", "To", m => m.To), ("exchange", "Exchange", m => m.Exchange), ("routingKey", "Routing key", m => m.RoutingKey),
    ];

    public static MessageField Error { get; } = new(FieldSource.Error, "");

    private readonly Func<BusMessage, string>? _read = Known.FirstOrDefault(k => Source == FieldSource.Detail && k.Key == Key).Read;
    private readonly string[] _path = Source == FieldSource.Body && Key is not null ? JsonFields.Path(Key) : [];

    [JsonIgnore] public bool IsError => Source == FieldSource.Error;
    [JsonIgnore] public bool IsKnown => Key is not null && (Source != FieldSource.Detail || _read is not null);
    [JsonIgnore] public string Label => Source switch
    {
        FieldSource.Error => "Error",
        FieldSource.Detail => Known.First(k => k.Key == Key).Label,
        FieldSource.Body => Plain.Show(JsonFields.Label(Key)),
        _ => Plain.Show(Key),
    };
    [JsonIgnore] public string Note => Source switch { FieldSource.Property => "property", FieldSource.Body => "body", _ => "" };

    public bool Equals(MessageField? other) => other is not null && Source == other.Source && Key == other.Key;
    public override int GetHashCode() => HashCode.Combine(Source, Key);

    public string Read(BusMessage message) => Source switch
    {
        FieldSource.Error => message.Error,
        FieldSource.Detail => _read!(message),
        FieldSource.Property => message.Properties.FirstOrDefault(p => p.Name == Key)?.Value ?? "",
        _ => JsonFields.Find(message.Body.Span, _path) ?? "",
    };

    public static IReadOnlyList<MessageField> In(IReadOnlyList<BusMessage> messages)
    {
        const int mostNames = 300;
        const long mostBytes = 4L * 1024 * 1024;
        var bytes = 0L;
        var bodies = messages.TakeWhile(m => (bytes += m.Body.Length) <= mostBytes).Select(m => m.IsCut ? null : m.Body.ToArray());
        return
        [
            .. Known.Where(k => messages.Any(m => k.Read(m).Length > 0)).Select(k => new MessageField(FieldSource.Detail, k.Key)),
            .. messages.SelectMany(m => m.Properties).Where(p => p.IsOwn).Select(p => p.Name).Distinct().Take(mostNames).Order(StringComparer.OrdinalIgnoreCase).Select(n => new MessageField(FieldSource.Property, n)),
            .. BulkEditViewModel.FieldsOf(bodies).Where(f => !JsonFields.IsInList(f.Key)).Take(mostNames).Select(f => new MessageField(FieldSource.Body, f.Key)),
        ];
    }
}

public sealed record QueueView(MessageField Group, IReadOnlyList<MessageField> Columns)
{
    public static QueueView Usual { get; } = new(MessageField.Error, []);
}

public sealed class RowFields
{
    public const int Most = 3;
    public MessageField Group { get; set; } = MessageField.Error;
    public IReadOnlyList<MessageField> Columns { get; set; } = [];
}

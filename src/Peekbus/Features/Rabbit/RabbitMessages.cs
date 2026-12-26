using System.Globalization;
using System.Text;
using System.Text.Json;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Rabbit;

internal static class RabbitMessages
{
    private const string Deaths = "x-death";
    private const string MassTransitErrors = "_error";
    private static readonly string[] Extra = ["app_id", "user_id", "expiration", "priority", "delivery_mode", "content_encoding", "cluster_id"];
    internal static readonly HashSet<string> Counted = ["x-delivery-count", "x-acquired-count"];

    public static bool IsAdded(string header) => header is Deaths or "x-dotnet-pub-seq-no" or "CC" or "BCC" || Counted.Contains(header)
        || header.StartsWith("x-first-death-", StringComparison.Ordinal) || header.StartsWith("x-last-death-", StringComparison.Ordinal);

    public static bool IsHistory(string header) => header is Deaths
        || header.StartsWith("x-first-death-", StringComparison.Ordinal) || header.StartsWith("x-last-death-", StringComparison.Ordinal);

    internal static JsonElement Death(JsonElement headers) => Part(headers, Deaths) is { ValueKind: JsonValueKind.Array } deaths && deaths.GetArrayLength() > 0 ? deaths[0] : default;

    public static IReadOnlyList<BusMessage> ToBusMessages(IReadOnlyList<RabbitMessage> messages, string queue)
    {
        var marks = new RabbitMarks();
        var unpacker = new Unpacker();
        return [.. messages.Select((message, index) =>
        {
            var body = message.PayloadEncoding == "base64" ? Convert.FromBase64String(message.Payload) : Encoding.UTF8.GetBytes(message.Payload);
            return ToBusMessage(message, index + 1, queue, marks.Next(RabbitMarks.Look(message, body)), body, unpacker);
        })];
    }

    public static BusMessage ToBusMessage(RabbitMessage message, long position, string queue, long key, byte[] body, Unpacker? unpacker = null)
    {
        var isWhole = body.Length == message.PayloadBytes;
        var text = isWhole ? unpacker?.Read(body) : null;
        var properties = message.Properties.ValueKind == JsonValueKind.Object ? message.Properties : default;
        var headers = Part(properties, "headers");
        var death = Death(headers);
        var origin = Text(death, "queue") is { Length: > 0 } place ? place : queue.EndsWith(MassTransitErrors, StringComparison.OrdinalIgnoreCase) ? queue[..^MassTransitErrors.Length] : "";
        var routingKey = Part(death, "routing-keys") is { ValueKind: JsonValueKind.Array } keys && keys.GetArrayLength() > 0 ? keys[0].ToString() : message.RoutingKey;
        var type = Text(properties, "type");
        return new BusMessage
        {
            Sequence = position,
            Key = key,
            Origin = origin,
            Enqueued = Time(death, "time") ?? Time(properties, "timestamp") ?? default,
            Body = text ?? body,
            FullSize = text?.Length ?? message.PayloadBytes,
            PackedSize = text is null ? 0 : body.Length,
            Subject = type.Length > 0 ? type : routingKey.Length > 0 ? routingKey : message.Exchange,
            IsSubjectOwn = type.Length > 0,
            Exchange = message.Exchange,
            RoutingKey = message.RoutingKey,
            MessageId = Text(properties, "message_id"),
            CorrelationId = Text(properties, "correlation_id"),
            ContentType = Text(properties, "content_type"),
            ReplyTo = Text(properties, "reply_to"),
            DeliveryCount = (int)Math.Min(int.MaxValue, Number(headers, "x-delivery-count") ?? Number(death, "count") ?? 0),
            DeadLetterReason = Reason(Text(headers, "x-first-death-reason") is { Length: > 0 } first ? first : Text(death, "reason")),
            DeadLetterDescription = origin.Length > 0 ? $"Came from {origin}" : "",
            IsEditable = isWhole && (Text(properties, "content_encoding") is "" || text is not null),
            Properties = [.. Flat(headers), .. Rest(properties), new MessageProperty("redelivered", message.Redelivered ? "true" : "false") { IsOwn = false }],
        };
    }

    private static string Reason(string reason) => reason switch
    {
        "rejected" => "Rejected by the app",
        "expired" => "Waited too long",
        "maxlen" => "Queue was full",
        "delivery_limit" => "Failed too often",
        _ => reason,
    };

    private static IEnumerable<MessageProperty> Flat(JsonElement headers) => headers.ValueKind != JsonValueKind.Object ? [] :
        headers.EnumerateObject().Where(h => !Counted.Contains(h.Name)).Select(h => new MessageProperty(h.Name, h.Value.ToString(), Raw(h.Value)) { IsOwn = !IsAdded(h.Name) });

    private static object? Raw(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => value.TryGetInt64(out var whole) ? (object)whole : value.GetDouble(),
        JsonValueKind.Object or JsonValueKind.Array => value,
        _ => null,
    };

    private static IEnumerable<MessageProperty> Rest(JsonElement properties)
    {
        foreach (var name in Extra)
            if (Text(properties, name) is { Length: > 0 } value) yield return new MessageProperty(name, value) { IsOwn = false };
    }

    private static JsonElement Part(JsonElement parent, string name) => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var part) ? part : default;
    private static string Text(JsonElement parent, string name) => Part(parent, name) is { ValueKind: JsonValueKind.String or JsonValueKind.Number } value ? value.ToString() : "";
    private static long? Number(JsonElement parent, string name) => long.TryParse(Text(parent, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static DateTimeOffset? Time(JsonElement parent, string name)
    {
        if (Number(parent, name) is not ({ } seconds and > 0)) return null;
        try
        {
            return seconds > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(seconds) : DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

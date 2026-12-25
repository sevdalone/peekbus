using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Peekbus.Features.Bus;
using RabbitMQ.Client;

namespace Peekbus.Features.Rabbit;

internal static class RabbitOutgoing
{
    private const int Persistent = 2;
    private const int LongestShortText = 255;

    public static bool Fits(Outgoing message) =>
        new[] { message.MessageId, message.Subject, message.CorrelationId, message.ContentType, message.ReplyTo }.Concat(message.Carried.Values).Concat(message.Properties.Keys).All(t => Encoding.UTF8.GetByteCount(t) <= LongestShortText);

    public static BasicProperties Properties(Outgoing message)
    {
        var written = new BasicProperties { Persistent = true, MessageId = message.IdFor(0, 1) };
        if (message.Subject.Length > 0) written.Type = message.Subject;
        if (message.CorrelationId.Length > 0) written.CorrelationId = message.CorrelationId;
        if (message.ContentType.Length > 0) written.ContentType = message.ContentType;
        if (message.ReplyTo.Length > 0) written.ReplyTo = message.ReplyTo;
        if (message.Carried.GetValueOrDefault("app_id") is { Length: > 0 } app) written.AppId = app;
        if (message.Carried.GetValueOrDefault("content_encoding") is { Length: > 0 } encoding) written.ContentEncoding = encoding;
        if (byte.TryParse(message.Carried.GetValueOrDefault("priority"), NumberStyles.None, CultureInfo.InvariantCulture, out var priority)) written.Priority = priority;
        if (message.Properties.Count > 0) written.Headers = message.Properties.Where(p => !RabbitMessages.IsAdded(p.Key)).ToDictionary(p => p.Key, p => p.Value is JsonElement part ? Plain(part) : p.Value);
        return written;
    }

    private static object? Plain(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().GroupBy(p => p.Name).ToDictionary(g => g.Key, g => Plain(g.Last().Value)),
        JsonValueKind.Array => value.EnumerateArray().Select(Plain).ToList(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => value.TryGetInt64(out var whole) ? (object)whole : value.GetDouble(),
        _ => null,
    };

    public static byte[] Write(Outgoing message, string routingKey, string id)
    {
        var buffer = new ArrayBufferWriter<byte>(message.Body.Length * 4 / 3 + 512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("routing_key", routingKey);
            writer.WriteBase64String("payload", message.Body.Span);
            writer.WriteString("payload_encoding", "base64");
            writer.WriteStartObject("properties");
            void Text(string name, string value)
            {
                if (value.Length > 0) writer.WriteString(name, value);
            }
            writer.WriteNumber("delivery_mode", Persistent);
            Text("message_id", id);
            Text("type", message.Subject);
            Text("correlation_id", message.CorrelationId);
            Text("content_type", message.ContentType);
            Text("reply_to", message.ReplyTo);
            foreach (var (name, value) in message.Carried)
                if (name == "priority" && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var priority)) writer.WriteNumber(name, priority);
                else Text(name, value);
            writer.WriteStartObject("headers");
            foreach (var (name, value) in message.Properties) Write(writer, name, value);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void Write(Utf8JsonWriter writer, string name, object value)
    {
        writer.WritePropertyName(name);
        switch (value)
        {
            case bool answer: writer.WriteBooleanValue(answer); break;
            case long number: writer.WriteNumberValue(number); break;
            case double number: writer.WriteNumberValue(number); break;
            case JsonElement part: part.WriteTo(writer); break;
            default: writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
        }
    }
}

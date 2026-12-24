using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Rabbit;

internal static class RabbitOutgoing
{
    private const int Persistent = 2;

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

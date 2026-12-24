using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using RabbitMQ.Client;

namespace Peekbus.Features.Rabbit;

internal static class RabbitTable
{
    public static JsonElement ToJson(IReadOnlyBasicProperties properties)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            void Text(bool isSet, string name, string? value)
            {
                if (isSet && value is not null) writer.WriteString(name, value);
            }
            Text(properties.IsMessageIdPresent(), "message_id", properties.MessageId);
            Text(properties.IsCorrelationIdPresent(), "correlation_id", properties.CorrelationId);
            Text(properties.IsTypePresent(), "type", properties.Type);
            Text(properties.IsContentTypePresent(), "content_type", properties.ContentType);
            Text(properties.IsContentEncodingPresent(), "content_encoding", properties.ContentEncoding);
            Text(properties.IsReplyToPresent(), "reply_to", properties.ReplyTo);
            Text(properties.IsAppIdPresent(), "app_id", properties.AppId);
            Text(properties.IsUserIdPresent(), "user_id", properties.UserId);
            Text(properties.IsExpirationPresent(), "expiration", properties.Expiration);
            Text(properties.IsClusterIdPresent(), "cluster_id", properties.ClusterId);
            if (properties.IsTimestampPresent()) writer.WriteNumber("timestamp", properties.Timestamp.UnixTime);
            if (properties.IsPriorityPresent()) writer.WriteNumber("priority", properties.Priority);
            if (properties.IsDeliveryModePresent()) writer.WriteNumber("delivery_mode", (int)properties.DeliveryMode);
            if (properties.IsHeadersPresent() && properties.Headers is { } headers)
            {
                writer.WritePropertyName("headers");
                Write(writer, headers);
            }
            writer.WriteEndObject();
        }
        using var json = JsonDocument.Parse(buffer.WrittenMemory, new JsonDocumentOptions { MaxDepth = 512 });
        return json.RootElement.Clone();
    }

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case string text: writer.WriteStringValue(text); break;
            case byte[] bytes: writer.WriteStringValue(Encoding.UTF8.GetString(bytes)); break;
            case BinaryTableValue binary: writer.WriteStringValue(Encoding.UTF8.GetString(binary.Bytes ?? [])); break;
            case bool answer: writer.WriteBooleanValue(answer); break;
            case AmqpTimestamp time: writer.WriteNumberValue(time.UnixTime); break;
            case ulong number: writer.WriteNumberValue(number); break;
            case decimal number: writer.WriteNumberValue(number); break;
            case double or float when Convert.ToDouble(value, CultureInfo.InvariantCulture) is var number && double.IsFinite(number): WriteFraction(writer, number); break;
            case sbyte or byte or short or ushort or int or uint or long: writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture)); break;
            case IDictionary<string, object?> table:
                writer.WriteStartObject();
                foreach (var (name, part) in table)
                {
                    writer.WritePropertyName(name);
                    Write(writer, part);
                }
                writer.WriteEndObject();
                break;
            case IEnumerable list:
                writer.WriteStartArray();
                foreach (var part in list) Write(writer, part);
                writer.WriteEndArray();
                break;
            default: writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
        }
    }

    private static void WriteFraction(Utf8JsonWriter writer, double number)
    {
        var text = number.ToString("R", CultureInfo.InvariantCulture);
        writer.WriteRawValue(text.AsSpan().ContainsAny('.', 'E') ? text : $"{text}.0");
    }
}

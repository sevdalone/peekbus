using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Peekbus.Features.Bus;
using Peekbus.Platform;

namespace Peekbus.Features.Export;

public enum ExportFormat { Json, Csv }

public static partial class MessageExport
{
    private const int FlushAt = 64 * 1024;
    private const int LongestCharacter = 4;
    private static readonly UTF8Encoding Strict = new(false, true);
    private static readonly string[] Columns =
        ["sequence", "enqueued", "scheduledFor", "subject", "messageId", "correlationId", "sessionId", "contentType", "replyTo", "to", "exchange", "routingKey", "origin", "deliveryCount", "error", "deadLetterReason", "deadLetterDescription", "properties", "body", "bodyEncoding", "bodyFullSize", "bodyCompression", "state"];

    public static void Save(string path, ExportFormat format, IReadOnlyList<BusMessage> messages)
    {
        var draft = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(draft, AppFolder.PrivateDraft())) Write(file, format, messages);
            File.Move(draft, path, true);
        }
        catch
        {
            AppFolder.TryDelete(draft);
            throw;
        }
    }

    public static void Write(Stream file, ExportFormat format, IReadOnlyList<BusMessage> messages)
    {
        if (format == ExportFormat.Json) WriteJson(file, messages);
        else WriteCsv(file, messages);
    }

    private static void WriteJson(Stream file, IReadOnlyList<BusMessage> messages)
    {
        using var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        json.WriteStartArray();
        foreach (var message in messages)
        {
            json.WriteStartObject();
            json.WriteNumber("sequence", message.Sequence);
            if (message.IsTimed) json.WriteString("enqueued", message.Enqueued.UtcDateTime);
            if (message.ScheduledFor is { } time) json.WriteString("scheduledFor", time.UtcDateTime);
            Text("subject", message.IsSubjectOwn ? message.Subject : "");
            Text("messageId", message.MessageId);
            Text("correlationId", message.CorrelationId);
            Text("sessionId", message.SessionId);
            Text("contentType", message.ContentType);
            Text("replyTo", message.ReplyTo);
            Text("replyToSessionId", message.ReplyToSessionId);
            Text("to", message.To);
            Text("exchange", message.Exchange);
            Text("routingKey", message.RoutingKey);
            Text("origin", message.Origin);
            json.WriteNumber("deliveryCount", message.DeliveryCount);
            Text("error", message.Error);
            Text("deadLetterReason", message.DeadLetterReason);
            Text("deadLetterDescription", message.DeadLetterDescription);
            json.WritePropertyName("properties");
            WriteProperties(json, message);
            if (message.Properties.Any(p => !p.IsOwn))
            {
                json.WriteStartArray("brokerProperties");
                foreach (var property in message.Properties.Where(p => !p.IsOwn)) json.WriteStringValue(property.Name);
                json.WriteEndArray();
            }
            json.WritePropertyName("body");
            var (body, isBase64) = Read(message);
            if (!isBase64 && IsStructure(message.Body.Span)) json.WriteRawValue(message.Body.Span, true);
            else json.WriteStringValue(body);
            Text("bodyEncoding", Encoding(message, isBase64));
            if (message.IsCut) json.WriteNumber("bodyFullSize", message.FullSize);
            Text("bodyCompression", Compression(message));
            Text("state", message.State);
            json.WriteEndObject();
            if (json.BytesPending > FlushAt) json.Flush();
        }
        json.WriteEndArray();

        void Text(string name, string value)
        {
            if (value.Length > 0) json.WriteString(name, value);
        }
    }

    private static void WriteProperties(Utf8JsonWriter json, BusMessage message)
    {
        json.WriteStartObject();
        foreach (var property in message.Properties)
        {
            json.WritePropertyName(property.Name);
            switch (property.Raw)
            {
                case bool yes: json.WriteBooleanValue(yes); break;
                case byte or sbyte or short or ushort or int or uint or long: json.WriteNumberValue(Convert.ToInt64(property.Raw, CultureInfo.InvariantCulture)); break;
                case ulong large: json.WriteNumberValue(large); break;
                case decimal exact: json.WriteNumberValue(exact); break;
                case double number when double.IsFinite(number): json.WriteNumberValue(number); break;
                case float number when float.IsFinite(number): json.WriteNumberValue(number); break;
                case JsonElement part: json.WriteRawValue(part.GetRawText()); break;
                default: json.WriteStringValue(property.Value); break;
            }
        }
        json.WriteEndObject();
    }

    private static string Encoding(BusMessage message, bool isBase64) => message.IsPlaceholder ? "unreadable" : isBase64 ? "base64" : "";

    private static string Compression(BusMessage message) => message.IsPacked ? "gzip" : "";

    private static bool IsStructure(ReadOnlySpan<byte> body)
    {
        var start = body.TrimStart(" \t\r\n"u8);
        if (start.IsEmpty || start[0] is not ((byte)'{' or (byte)'[')) return false;
        try
        {
            var reader = new Utf8JsonReader(body);
            while (reader.Read())
            {
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static (string Text, bool IsBase64) Read(BusMessage message)
    {
        var body = message.Body.Span;
        for (var cut = 0; cut < (message.IsCut ? LongestCharacter : 1) && cut <= body.Length; cut++)
        {
            try
            {
                return (Strict.GetString(body[..^cut]), false);
            }
            catch (DecoderFallbackException)
            {
            }
        }
        return (Convert.ToBase64String(body), true);
    }

    private static void WriteCsv(Stream file, IReadOnlyList<BusMessage> messages)
    {
        using var csv = new StreamWriter(file, new UTF8Encoding(true), FlushAt, true);
        csv.Write(string.Join(',', Columns));
        csv.Write("\r\n");
        foreach (var message in messages)
        {
            var (body, isBase64) = Read(message);
            string[] cells =
            [
                message.Sequence.ToString(CultureInfo.InvariantCulture), message.IsTimed ? Time(message.Enqueued) : "", message.ScheduledFor is { } time ? Time(time) : "",
                message.IsSubjectOwn ? message.Subject : "", message.MessageId, message.CorrelationId, message.SessionId, message.ContentType, message.ReplyTo, message.To, message.Exchange, message.RoutingKey, message.Origin,
                message.DeliveryCount.ToString(CultureInfo.InvariantCulture), message.Error, message.DeadLetterReason, message.DeadLetterDescription,
                Properties(message), body, Encoding(message, isBase64), message.IsCut ? message.FullSize.ToString(CultureInfo.InvariantCulture) : "", Compression(message), message.State,
            ];
            for (var i = 0; i < cells.Length; i++)
            {
                if (i > 0) csv.Write(',');
                csv.Write(Cell(cells[i]));
            }
            csv.Write("\r\n");
        }
    }

    private static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static string Properties(BusMessage message)
    {
        if (message.Properties.Count == 0) return "";
        using var text = new MemoryStream();
        using (var json = new Utf8JsonWriter(text, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) WriteProperties(json, message);
        return System.Text.Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length);
    }

    private static string Cell(string value)
    {
        if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) value = Formula().Replace(value, "$1'");
        return value.AsSpan().IndexOfAny(",\"\r\n") < 0 ? value : $"\"{value.Replace("\"", "\"\"")}\"";
    }

    [GeneratedRegex(@"(^|[;\t\r\n]""*)(?=[=+\-@＝＋－＠])|^(?=[\t\r\n])")]
    private static partial Regex Formula();
}

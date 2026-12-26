using System.Text;
using System.Text.Json;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Import;

public sealed class UnreadableFileException(string message) : Exception(message);

public sealed record MessageFile(string Name, IReadOnlyList<Outgoing> Messages)
{
    public const long MostBytes = 256L * 1024 * 1024;
    private const int MostDepth = 512;
    private static readonly HashSet<string> Kept = ["app_id", "priority", "content_encoding"];

    public int Cut { get; init; }
    public int Unreadable { get; init; }
    public int Scheduled { get; init; }
    public int Unsure { get; init; }

    public MessageFile Without(IReadOnlySet<Outgoing> sent, int unsure) => this with { Messages = [.. Messages.Where(m => !sent.Contains(m))], Unsure = unsure };

    public static MessageFile Open(string path)
    {
        var name = Path.GetFileName(path);
        if (Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase)) throw new UnreadableFileException("Peekbus can’t import CSV, because spreadsheets change the messages. Export them as JSON and import that file.");
        try
        {
            if (new FileInfo(path).Length > MostBytes) throw new UnreadableFileException($"{name} is larger than 256 MB. Export fewer messages at a time.");
            return Read(name, File.ReadAllBytes(path));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            throw new UnreadableFileException($"Peekbus couldn’t open {name}. Check that it still exists and that you may read it.");
        }
    }

    public static MessageFile Read(string name, ReadOnlyMemory<byte> file)
    {
        if (file.Span.StartsWith(Encoding.UTF8.Preamble)) file = file[Encoding.UTF8.Preamble.Length..];
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(file, new JsonDocumentOptions { MaxDepth = MostDepth });
        }
        catch (JsonException)
        {
            throw new UnreadableFileException($"{name} isn’t valid JSON. Peekbus imports files it exported as JSON.");
        }
        using (json)
        {
            var root = json.RootElement;
            IEnumerable<JsonElement> parts = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray() : [root];
            var messages = new List<Outgoing>();
            var (cut, unreadable, scheduled) = (0, 0, 0);
            foreach (var part in parts)
            {
                if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("bodyFullSize", out _)) cut++;
                else if (Message(part) is { } message)
                {
                    messages.Add(message);
                    if (part.TryGetProperty("scheduledFor", out _)) scheduled++;
                }
                else unreadable++;
            }
            if (messages.Count + cut == 0) throw new UnreadableFileException($"Peekbus found no messages in {name}. It imports files it exported as JSON: a list where each message has a body.");
            return new MessageFile(name, messages) { Cut = cut, Unreadable = unreadable, Scheduled = scheduled };
        }
    }

    private static Outgoing? Message(JsonElement part)
    {
        try
        {
            if (part.ValueKind != JsonValueKind.Object || Body(part) is not { } body) return null;
            var brokers = Brokers(part);
            var (own, kept) = (new Dictionary<string, object>(), new Dictionary<string, string>());
            if (part.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
                foreach (var property in properties.EnumerateObject())
                    if (!brokers.Contains(property.Name))
                    {
                        if (Value(property.Value) is { } value) own[property.Name] = value;
                    }
                    else if (Kept.Contains(property.Name)) kept[property.Name] = property.Value.ToString();
            return new Outgoing(body)
            {
                Subject = Text(part, "subject"), MessageId = Text(part, "messageId"), CorrelationId = Text(part, "correlationId"), SessionId = Text(part, "sessionId"), ContentType = Text(part, "contentType"),
                ReplyTo = Text(part, "replyTo"), ReplyToSessionId = Text(part, "replyToSessionId"), To = Text(part, "to"), Properties = own, Carried = kept,
            };
        }
        catch (Exception broken) when (broken is InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static byte[]? Body(JsonElement part) => Text(part, "bodyCompression") switch
    {
        "" => Written(part),
        "gzip" => Written(part) is { } body ? Packed.Pack(body) : null,
        _ => null,
    };

    private static byte[]? Written(JsonElement part)
    {
        if (!part.TryGetProperty("body", out var body)) return null;
        if (body.ValueKind != JsonValueKind.String) return Encoding.UTF8.GetBytes(body.GetRawText());
        return Text(part, "bodyEncoding") switch
        {
            "" => Encoding.UTF8.GetBytes(body.GetString()!),
            "base64" => body.GetBytesFromBase64(),
            _ => null,
        };
    }

    private static HashSet<string> Brokers(JsonElement part) =>
        part.TryGetProperty("brokerProperties", out var names) && names.ValueKind == JsonValueKind.Array ? [.. names.EnumerateArray().Select(n => n.ToString())] : [];

    private static string Text(JsonElement part, string name) =>
        part.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : "";

    private static object? Value(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => value.TryGetInt64(out var whole) ? (object)whole : value.GetDouble(),
        JsonValueKind.Object or JsonValueKind.Array => value.Clone(),
        _ => null,
    };
}

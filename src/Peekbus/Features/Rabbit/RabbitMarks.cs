using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Peekbus.Features.Rabbit;

internal sealed class RabbitMarks
{
    private const int Shown = RabbitBus.BodyLimit;
    private static readonly string[] Told = ["message_id", "correlation_id", "type", "content_type", "content_encoding", "reply_to", "app_id", "timestamp"];
    private static readonly string[] Died = ["queue", "reason", "time", "count"];

    private readonly Dictionary<string, int> _seen = [];

    public long Next(string look)
    {
        var turn = _seen[look] = _seen.GetValueOrDefault(look) + 1;
        return BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes($"{look}#{turn}")));
    }

    public static string Look(RabbitMessage message, ReadOnlySpan<byte> body)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        void AddPart(JsonElement parent, string name)
        {
            Add(name);
            Add(parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var part) && IsPlain(part) ? $"{Kind(part)}{part}" : "");
        }
        Add(message.Exchange);
        Add(message.RoutingKey);
        Add($"{message.PayloadBytes}");
        foreach (var name in Told) AddPart(message.Properties, name);
        if (message.Properties.ValueKind == JsonValueKind.Object && message.Properties.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
        {
            foreach (var header in headers.EnumerateObject().Where(h => IsPlain(h.Value) && !RabbitMessages.Counted.Contains(h.Name)).OrderBy(h => h.Name, StringComparer.Ordinal)) AddPart(headers, header.Name);
            if (RabbitMessages.Death(headers) is { ValueKind: JsonValueKind.Object } death)
                foreach (var name in Died) AddPart(death, name);
        }
        hash.AppendData(body[..Math.Min(body.Length, Shown)]);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool IsPlain(JsonElement value) => value.ValueKind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False || value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _);
    private static char Kind(JsonElement value) => value.ValueKind switch { JsonValueKind.String => 's', JsonValueKind.Number => 'n', _ => 'b' };
}

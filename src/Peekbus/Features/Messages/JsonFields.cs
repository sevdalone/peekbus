using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Messages;

public sealed record JsonField(string Key, string Label, FieldKind Kind)
{
    private const char PropertyMark = '\u001d';
    public static JsonField Of(string property, FieldKind kind) => new(PropertyMark + property, Plain.Show(property), kind);
    public bool IsProperty => Key.StartsWith(PropertyMark);
    public string Property => Key[1..];
    public string Note => IsProperty ? "property" : "";
}

public readonly record struct FieldSpot(string Key, int Start, int Length, JsonTokenType Type);

public static class JsonFields
{
    private const char Separator = '\u001f';
    private const string EachItem = "\u001e";

    public static List<FieldSpot>? Read(ReadOnlySpan<byte> json)
    {
        if (!Utf8.IsValid(json)) return null;
        var spots = new List<FieldSpot>();
        var parents = new Stack<(string Prefix, bool IsList)>();
        var name = "";
        try
        {
            var reader = new Utf8JsonReader(json);
            while (reader.Read())
            {
                if (reader.TokenType is not (JsonTokenType.EndArray or JsonTokenType.EndObject or JsonTokenType.PropertyName) && parents.TryPeek(out var parent) && parent.IsList) name = parent.Prefix + EachItem;
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        name = parents.Peek().Prefix + reader.GetString();
                        break;
                    case JsonTokenType.StartObject or JsonTokenType.StartArray:
                        parents.Push((parents.Count == 0 ? "" : name + Separator, reader.TokenType == JsonTokenType.StartArray));
                        break;
                    case JsonTokenType.EndObject or JsonTokenType.EndArray:
                        parents.Pop();
                        break;
                    case var type when parents.Count > 0:
                        spots.Add(new FieldSpot(name, (int)reader.TokenStartIndex, (int)(reader.BytesConsumed - reader.TokenStartIndex), type));
                        break;
                }
            }
            return spots;
        }
        catch (Exception broken) when (broken is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static string[] Path(string key) => key.Split(Separator);

    public static string? Find(ReadOnlySpan<byte> json, string[] path)
    {
        if (!json.TrimStart(" \t\r\n"u8).StartsWith("{"u8)) return null;
        try
        {
            var reader = new Utf8JsonReader(json);
            reader.Read();
            for (var level = 0; reader.Read() && reader.TokenType == JsonTokenType.PropertyName;)
            {
                var isWanted = reader.ValueTextEquals(path[level]);
                reader.Read();
                if (!isWanted) reader.Skip();
                else if (level == path.Length - 1) return reader.TokenType switch
                {
                    JsonTokenType.String => reader.GetString(),
                    JsonTokenType.StartObject or JsonTokenType.StartArray => null,
                    _ => Encoding.UTF8.GetString(reader.ValueSpan),
                };
                else if (reader.TokenType == JsonTokenType.StartObject) level++;
                else return null;
            }
        }
        catch (Exception broken) when (broken is JsonException or InvalidOperationException)
        {
        }
        return null;
    }

    public static bool IsInList(string key) => Path(key).Contains(EachItem);

    public static string Label(string key)
    {
        var label = new StringBuilder();
        foreach (var part in Path(key))
        {
            if (part == EachItem) label.Append("[]");
            else label.Append(label.Length == 0 ? "" : ".").Append(part.Length == 0 || part.Contains('.') ? $"[\"{part}\"]" : part);
        }
        return label.ToString();
    }

    public static FieldKind KindOf(JsonTokenType type) => type switch
    {
        JsonTokenType.Number => FieldKind.Number,
        JsonTokenType.True or JsonTokenType.False => FieldKind.YesNo,
        _ => FieldKind.Text,
    };

    public static string? Literal(FieldKind kind, string value)
    {
        if (kind == FieldKind.Text) return $"\"{JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\"";
        var typed = value.Trim();
        if (kind == FieldKind.YesNo) return typed.ToLowerInvariant() is "true" or "false" ? typed.ToLowerInvariant() : null;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(typed));
            return reader.Read() && reader.TokenType == JsonTokenType.Number && !reader.Read() ? typed : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static byte[] Replace(ReadOnlySpan<byte> json, IEnumerable<(FieldSpot Spot, byte[] Literal)> changes)
    {
        var written = new ArrayBufferWriter<byte>(json.Length + 64);
        var from = 0;
        foreach (var (spot, literal) in changes.OrderBy(c => c.Spot.Start))
        {
            written.Write(json[from..spot.Start]);
            written.Write(literal);
            from = spot.Start + spot.Length;
        }
        written.Write(json[from..]);
        return written.WrittenSpan.ToArray();
    }
}

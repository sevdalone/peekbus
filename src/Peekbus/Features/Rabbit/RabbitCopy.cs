using System.Collections;
using Peekbus.Features.Bus;
using RabbitMQ.Client;

namespace Peekbus.Features.Rabbit;

internal static class RabbitCopy
{
    private const byte Version = 1;

    private enum Kind : byte { Null, Text, Bytes, Binary, Bool, Time, SByte, Byte, Short, UShort, Int, UInt, Long, ULong, Decimal, Double, Float, Table, List }

    public static ReadOnlyMemory<byte> Pack(IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body)
    {
        using var buffer = new MemoryStream(body.Length + 512);
        using var writer = new BinaryWriter(buffer);
        writer.Write(Version);
        Write(writer, Fields(properties));
        writer.Write(body.Length);
        writer.Write(body.Span);
        writer.Flush();
        return buffer.ToArray();
    }

    public static (BasicProperties Properties, ReadOnlyMemory<byte> Body) Unpack(ReadOnlyMemory<byte> copy)
    {
        using var reader = new BinaryReader(new MemoryStream(copy.ToArray()));
        if (reader.ReadByte() != Version) throw new InvalidDataException("A newer Peekbus wrote this copy.");
        var fields = (Dictionary<string, object?>)Read(reader)!;
        var properties = new BasicProperties();
        foreach (var (name, value) in fields)
            switch (name)
            {
                case "message_id": properties.MessageId = (string)value!; break;
                case "correlation_id": properties.CorrelationId = (string)value!; break;
                case "type": properties.Type = (string)value!; break;
                case "content_type": properties.ContentType = (string)value!; break;
                case "content_encoding": properties.ContentEncoding = (string)value!; break;
                case "reply_to": properties.ReplyTo = (string)value!; break;
                case "app_id": properties.AppId = (string)value!; break;
                case "expiration": properties.Expiration = (string)value!; break;
                case "timestamp": properties.Timestamp = (AmqpTimestamp)value!; break;
                case "priority": properties.Priority = (byte)value!; break;
                case "headers": properties.Headers = (Dictionary<string, object?>)value!; break;
            }
        return (properties, reader.ReadBytes(reader.ReadInt32()));
    }

    private static Dictionary<string, object?> Fields(IReadOnlyBasicProperties properties)
    {
        var fields = new Dictionary<string, object?>();
        void Add(bool isSet, string name, object? value)
        {
            if (isSet && value is not null) fields[name] = value;
        }
        Add(properties.IsMessageIdPresent(), "message_id", properties.MessageId);
        Add(properties.IsCorrelationIdPresent(), "correlation_id", properties.CorrelationId);
        Add(properties.IsTypePresent(), "type", properties.Type);
        Add(properties.IsContentTypePresent(), "content_type", properties.ContentType);
        Add(properties.IsContentEncodingPresent(), "content_encoding", properties.ContentEncoding);
        Add(properties.IsReplyToPresent(), "reply_to", properties.ReplyTo);
        Add(properties.IsAppIdPresent(), "app_id", properties.AppId);
        Add(properties.IsExpirationPresent(), "expiration", properties.Expiration);
        Add(properties.IsTimestampPresent(), "timestamp", properties.Timestamp);
        Add(properties.IsPriorityPresent(), "priority", properties.Priority);
        Add(properties.IsHeadersPresent(), "headers", properties.Headers);
        return fields;
    }

    private static void Write(BinaryWriter writer, object? value)
    {
        void Mark(Kind kind) => writer.Write((byte)kind);
        void Sized(Kind kind, byte[] bytes)
        {
            Mark(kind);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
        switch (value)
        {
            case null: Mark(Kind.Null); break;
            case string text: Mark(Kind.Text); writer.Write(text); break;
            case byte[] bytes: Sized(Kind.Bytes, bytes); break;
            case BinaryTableValue binary: Sized(Kind.Binary, binary.Bytes ?? []); break;
            case bool answer: Mark(Kind.Bool); writer.Write(answer); break;
            case AmqpTimestamp time: Mark(Kind.Time); writer.Write(time.UnixTime); break;
            case sbyte number: Mark(Kind.SByte); writer.Write(number); break;
            case byte number: Mark(Kind.Byte); writer.Write(number); break;
            case short number: Mark(Kind.Short); writer.Write(number); break;
            case ushort number: Mark(Kind.UShort); writer.Write(number); break;
            case int number: Mark(Kind.Int); writer.Write(number); break;
            case uint number: Mark(Kind.UInt); writer.Write(number); break;
            case long number: Mark(Kind.Long); writer.Write(number); break;
            case ulong number: Mark(Kind.ULong); writer.Write(number); break;
            case decimal number: Mark(Kind.Decimal); writer.Write(number); break;
            case double number: Mark(Kind.Double); writer.Write(number); break;
            case float number: Mark(Kind.Float); writer.Write(number); break;
            case IDictionary<string, object?> table:
                Mark(Kind.Table);
                writer.Write(table.Count);
                foreach (var (name, part) in table)
                {
                    writer.Write(name);
                    Write(writer, part);
                }
                break;
            case IEnumerable list:
                var parts = list.Cast<object?>().ToList();
                Mark(Kind.List);
                writer.Write(parts.Count);
                foreach (var part in parts) Write(writer, part);
                break;
            default: throw new CopyFailedException($"Peekbus can’t copy a header of type {value.GetType().Name}, so it stopped.");
        }
    }

    private static object? Read(BinaryReader reader)
    {
        switch ((Kind)reader.ReadByte())
        {
            case Kind.Null: return null;
            case Kind.Text: return reader.ReadString();
            case Kind.Bytes: return reader.ReadBytes(reader.ReadInt32());
            case Kind.Binary: return new BinaryTableValue(reader.ReadBytes(reader.ReadInt32()));
            case Kind.Bool: return reader.ReadBoolean();
            case Kind.Time: return new AmqpTimestamp(reader.ReadInt64());
            case Kind.SByte: return reader.ReadSByte();
            case Kind.Byte: return reader.ReadByte();
            case Kind.Short: return reader.ReadInt16();
            case Kind.UShort: return reader.ReadUInt16();
            case Kind.Int: return reader.ReadInt32();
            case Kind.UInt: return reader.ReadUInt32();
            case Kind.Long: return reader.ReadInt64();
            case Kind.ULong: return reader.ReadUInt64();
            case Kind.Decimal: return reader.ReadDecimal();
            case Kind.Double: return reader.ReadDouble();
            case Kind.Float: return reader.ReadSingle();
            case Kind.Table:
                var table = new Dictionary<string, object?>();
                for (var left = reader.ReadInt32(); left > 0; left--) table[reader.ReadString()] = Read(reader);
                return table;
            case Kind.List:
                var list = new List<object?>();
                for (var left = reader.ReadInt32(); left > 0; left--) list.Add(Read(reader));
                return list;
            default: throw new InvalidDataException("This copy is damaged.");
        }
    }
}

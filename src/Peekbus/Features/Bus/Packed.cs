using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Unicode;

namespace Peekbus.Features.Bus;

public sealed class Unpacker
{
    internal const int MostPerBody = 4 * 1024 * 1024;
    private const int MostAtOnce = 64 * 1024 * 1024;
    private const int Smallest = 18;
    private int _left = MostAtOnce;

    public byte[]? Read(ReadOnlyMemory<byte> body)
    {
        if (!Packed.Is(body.Span) || body.Length < Smallest) return null;
        var size = BinaryPrimitives.ReadUInt32LittleEndian(body.Span[^4..]);
        if (size > Math.Min(MostPerBody, _left)) return null;
        try
        {
            using var packed = new MemoryStream(body.ToArray(), false);
            using var unpacking = new GZipStream(packed, CompressionMode.Decompress);
            using var text = new MemoryStream((int)size);
            var part = new byte[16 * 1024];
            for (int read; (read = unpacking.Read(part)) > 0;)
            {
                if (text.Length + read > size) return null;
                text.Write(part, 0, read);
            }
            if (text.Length != size) return null;
            _left -= (int)size;
            return Utf8.IsValid(text.GetBuffer().AsSpan(0, (int)text.Length)) ? text.ToArray() : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}

public static class Packed
{
    private static ReadOnlySpan<byte> Mark => [0x1f, 0x8b, 0x08];

    public static bool Is(ReadOnlySpan<byte> body) => body.StartsWith(Mark);

    public static byte[] Pack(ReadOnlySpan<byte> body)
    {
        using var packed = new MemoryStream();
        using (var packing = new GZipStream(packed, CompressionLevel.Optimal)) packing.Write(body);
        return packed.ToArray();
    }

    public static byte[] Like(ReadOnlyMemory<byte> original, string edited)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(edited);
        return new Unpacker().Read(original) is null ? body : Pack(body);
    }
}

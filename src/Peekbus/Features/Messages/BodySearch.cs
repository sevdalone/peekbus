using System.Buffers;
using System.Text;

namespace Peekbus.Features.Messages;

public sealed class BodySearch
{
    private readonly string _text;
    private readonly byte[] _ascii;
    private readonly SearchValues<byte>? _first;

    public BodySearch(string text)
    {
        _text = text;
        _ascii = Ascii.IsValid(text) ? Encoding.ASCII.GetBytes(text) : [];
        if (_ascii.Length > 0)
            _first = SearchValues.Create([(byte)char.ToLowerInvariant((char)_ascii[0]), (byte)char.ToUpperInvariant((char)_ascii[0])]);
    }

    public bool Matches(ReadOnlySpan<byte> body)
    {
        if (_text.Length == 0) return true;
        if (_first is null) return Encoding.UTF8.GetString(body).Contains(_text, StringComparison.OrdinalIgnoreCase);
        while (body.Length >= _ascii.Length)
        {
            var at = body.IndexOfAny(_first);
            if (at < 0 || at + _ascii.Length > body.Length) return false;
            if (Ascii.EqualsIgnoreCase(body.Slice(at, _ascii.Length), _ascii)) return true;
            body = body[(at + 1)..];
        }
        return false;
    }
}

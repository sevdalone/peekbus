using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace Peekbus.Features.Messages;

internal sealed class JsonColors(Func<string, IBrush> brushFor) : DocumentColorizingTransformer
{
    protected override void ColorizeLine(DocumentLine line)
    {
        if (line.Length is 0 or > 4000) return;
        var text = CurrentContext.Document.GetText(line);
        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '"')
            {
                var end = i + 1;
                while (end < text.Length && text[end] != '"') end += text[end] == '\\' ? 2 : 1;
                end = Math.Min(end + 1, text.Length);
                var next = end;
                while (next < text.Length && text[next] == ' ') next++;
                Paint(line, i, end, next < text.Length && text[next] == ':' ? "CodeKey" : "CodeString");
                i = end;
            }
            else if (char.IsAsciiDigit(text[i]) || (text[i] == '-' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])))
            {
                var end = i + 1;
                while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '.' or '+' or '-')) end++;
                Paint(line, i, end, "CodeNumber");
                i = end;
            }
            else if (char.IsAsciiLetter(text[i]))
            {
                var end = i + 1;
                while (end < text.Length && char.IsAsciiLetterOrDigit(text[end])) end++;
                if (text.AsSpan(i, end - i) is "true" or "false" or "null") Paint(line, i, end, "CodeNumber");
                i = end;
            }
            else i++;
        }
    }

    private void Paint(DocumentLine line, int start, int end, string brush) =>
        ChangeLinePart(line.Offset + start, line.Offset + end, element => element.TextRunProperties.SetForegroundBrush(brushFor(brush)));
}

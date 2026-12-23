using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Peekbus.Features.Ai;

public sealed class AnswerText : SelectableTextBlock
{
    public static readonly StyledProperty<string> AnswerProperty = AvaloniaProperty.Register<AnswerText, string>(nameof(Answer), "");

    public string Answer
    {
        get => GetValue(AnswerProperty);
        set => SetValue(AnswerProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AnswerProperty) Show(Answer ?? "");
    }

    private void Show(string answer)
    {
        var inlines = new InlineCollection();
        var isCode = false;
        var isFirst = true;
        foreach (var raw in answer.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                isCode = !isCode;
                continue;
            }
            if (!isFirst) inlines.Add(new LineBreak());
            isFirst = false;
            if (isCode)
            {
                inlines.Add(Code(line));
                continue;
            }
            var text = line.TrimStart();
            var indent = line[..^text.Length];
            if (text.StartsWith('#') && text.TrimStart('#') is { Length: > 0 } heading && heading[0] == ' ') Add(inlines, heading.Trim(), true);
            else if (text.StartsWith("- ", StringComparison.Ordinal) || text.StartsWith("* ", StringComparison.Ordinal)) Add(inlines, $"{indent}•  {text[2..]}", false);
            else Add(inlines, line, false);
        }
        Inlines = inlines;
    }

    private void Add(InlineCollection inlines, string text, bool isStrong)
    {
        while (text.Length > 0)
        {
            var (at, mark) = Next(text);
            var end = at < 0 ? -1 : text.IndexOf(mark, at + mark.Length, StringComparison.Ordinal);
            if (end < 0)
            {
                inlines.Add(Plain(text, isStrong));
                return;
            }
            if (at > 0) inlines.Add(Plain(text[..at], isStrong));
            var inside = text[(at + mark.Length)..end];
            if (mark == "`") inlines.Add(Code(inside));
            else Add(inlines, inside, true);
            text = text[(end + mark.Length)..];
        }
    }

    private static (int At, string Mark) Next(string text)
    {
        var strong = text.IndexOf("**", StringComparison.Ordinal);
        var code = text.IndexOf('`');
        return strong >= 0 && (code < 0 || strong < code) ? (strong, "**") : (code, "`");
    }

    private static Run Plain(string text, bool isStrong) => new(text) { FontWeight = isStrong ? FontWeight.SemiBold : FontWeight.Normal };

    private Run Code(string text)
    {
        var run = new Run(text) { FontSize = 12.5 };
        if (this.TryFindResource("Mono", out var mono) && mono is FontFamily family) run.FontFamily = family;
        return run;
    }
}

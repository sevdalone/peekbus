using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Messages;

public sealed partial class InspectorView : UserControl
{
    private InspectorViewModel? _inspector;

    public InspectorView()
    {
        InitializeComponent();
        Editor.TextArea.TextView.LineTransformers.Add(new JsonColors(this));
        Editor.TextArea.TextView.BackgroundRenderers.Add(new ChangedLineMarker(this));
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.TextArea.Margin = new Avalonia.Thickness(14, 0, 0, 0);
        Editor.TextArea.TextView.Margin = new Avalonia.Thickness(10, 0, 0, 0);
        foreach (var line in Editor.TextArea.LeftMargins.OfType<Avalonia.Controls.Shapes.Line>()) line.IsVisible = false;
        ActualThemeVariantChanged += (_, _) => Editor.TextArea.TextView.Redraw();
        DataContextChanged += (_, _) =>
        {
            _inspector = (DataContext as ShellViewModel)?.Inspector;
            if (_inspector is not null) _inspector.ChangesShown += () => Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        };
    }

    public void FocusEditor()
    {
        _inspector?.ShowBodyCommand.Execute(null);
        Editor.TextArea.Focus();
    }

    private async void OnCopy(object? sender, RoutedEventArgs click)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(Editor.Text);
        CopyIcon.Kind = "check";
        DispatcherTimer.RunOnce(() => CopyIcon.Kind = "copy", TimeSpan.FromSeconds(1.5));
    }

    private void OnResend(object? sender, RoutedEventArgs click)
    {
        if (DataContext is not ShellViewModel { Messages: { Selected: { } row } messages } shell) return;
        messages.CheckAll(false);
        row.IsChecked = true;
        shell.PlanResend();
    }

    private IBrush Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var found) && found is IBrush brush ? brush : Brushes.Gray;

    private sealed class JsonColors(InspectorView view) : DocumentColorizingTransformer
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
            ChangeLinePart(line.Offset + start, line.Offset + end, element => element.TextRunProperties.SetForegroundBrush(view.Brush(brush)));
    }

    private sealed class ChangedLineMarker(InspectorView view) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext context)
        {
            if (view._inspector is not { ChangedLines.Count: > 0 } inspector || !textView.VisualLinesValid) return;
            foreach (var line in textView.VisualLines)
                if (inspector.ChangedLines.Contains(line.FirstDocumentLine.LineNumber))
                    context.FillRectangle(view.Brush("GoodSoft"), new Avalonia.Rect(0, line.VisualTop - textView.ScrollOffset.Y, textView.Bounds.Width, line.Height));
        }
    }
}

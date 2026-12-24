using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Peekbus.Features.Messages;

namespace Peekbus.Features.Compose;

public sealed partial class ComposeView : UserControl
{
    public ComposeView()
    {
        InitializeComponent();
        Editor.TextArea.TextView.LineTransformers.Add(new JsonColors(Brush));
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.TextArea.Margin = new Thickness(8, 0, 0, 0);
        Editor.TextArea.TextView.Margin = new Thickness(10, 0, 0, 0);
        foreach (var line in Editor.TextArea.LeftMargins.OfType<Avalonia.Controls.Shapes.Line>()) line.IsVisible = false;
        ActualThemeVariantChanged += (_, _) => Editor.TextArea.TextView.Redraw();
        Editor.TextArea.GotFocus += (_, _) => EditorEdge.BorderBrush = Brush("Accent");
        Editor.TextArea.LostFocus += (_, _) => EditorEdge.ClearValue(Border.BorderBrushProperty);
        Scroller.SizeChanged += (_, change) => ((Control)Scroller.Content!).MinHeight = Math.Max(0, change.NewSize.Height - 20);
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => (DataContext is ComposeViewModel { NeedsRoutingKey: true } ? RoutingKeyBox : SubjectBox).Focus(), DispatcherPriority.Loaded);
    }

    private IBrush Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var found) && found is IBrush brush ? brush : Brushes.Gray;
}

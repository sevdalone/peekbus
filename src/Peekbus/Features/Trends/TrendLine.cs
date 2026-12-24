using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Peekbus.Features.Trends;

public sealed class TrendLine : Control
{
    public static readonly StyledProperty<Trend?> TrendProperty = AvaloniaProperty.Register<TrendLine, Trend?>(nameof(Trend));
    public static readonly StyledProperty<bool> ShowsActiveProperty = AvaloniaProperty.Register<TrendLine, bool>(nameof(ShowsActive));
    public static readonly StyledProperty<IBrush?> StrokeProperty = AvaloniaProperty.Register<TrendLine, IBrush?>(nameof(Stroke));
    public static readonly StyledProperty<IBrush?> BaseProperty = AvaloniaProperty.Register<TrendLine, IBrush?>(nameof(Base));

    static TrendLine() => AffectsRender<TrendLine>(TrendProperty, ShowsActiveProperty, StrokeProperty, BaseProperty);

    public Trend? Trend { get => GetValue(TrendProperty); set => SetValue(TrendProperty, value); }
    public bool ShowsActive { get => GetValue(ShowsActiveProperty); set => SetValue(ShowsActiveProperty, value); }
    public IBrush? Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public IBrush? Base { get => GetValue(BaseProperty); set => SetValue(BaseProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Trend is not { Readings.Count: > 1 } trend) return;
        const double edge = 3;
        var (width, height) = (Bounds.Width - 2 * edge, Bounds.Height - 2 * edge);
        var counts = trend.Readings.Select(r => (double)(ShowsActive ? r.Active : r.DeadLetters)).ToList();
        var most = Math.Max(1, counts.Max());
        var (start, span) = (trend.Readings[0].Time, Math.Max(1, trend.Span.TotalSeconds));
        Point At(int i) => new(edge + width * (trend.Readings[i].Time - start).TotalSeconds / span, edge + height * (1 - counts[i] / most));
        if (Base is not null) context.DrawLine(new Pen(Base), new Point(0, Bounds.Height - 0.5), new Point(Bounds.Width, Bounds.Height - 0.5));
        var line = new StreamGeometry();
        using (var draw = line.Open())
        {
            draw.BeginFigure(At(0), false);
            for (var i = 1; i < counts.Count; i++) draw.LineTo(At(i));
            draw.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(Stroke, 1.75, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), line);
        context.DrawEllipse(Stroke, null, At(counts.Count - 1), 2.75, 2.75);
    }
}

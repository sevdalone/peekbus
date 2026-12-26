using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Flow;

public sealed class FlowMapCanvas : Control
{
    private static readonly Cursor Hand = new(StandardCursorType.Hand);
    public static readonly StyledProperty<FlowPlan> PlanProperty = AvaloniaProperty.Register<FlowMapCanvas, FlowPlan>(nameof(Plan), FlowPlan.Empty);
    public static readonly StyledProperty<FlowNode?> SelectedProperty = AvaloniaProperty.Register<FlowMapCanvas, FlowNode?>(nameof(Selected), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<IReadOnlyDictionary<string, Shelf>?> TracedProperty = AvaloniaProperty.Register<FlowMapCanvas, IReadOnlyDictionary<string, Shelf>?>(nameof(Traced));

    private const double Side = 18;
    private const double Gap = 9;
    private const double Dot = 5.5;
    private const double Bend = 9;
    private const double FadedLine = 0.3;
    private const double FadedText = 0.6;
    private const double NarrowColumn = 330;
    private const int Tracks = 5;

    private static readonly Color[] LightLines = [Color.Parse("#1762B8"), Color.Parse("#0B7550"), Color.Parse("#7447B8"), Color.Parse("#8A5B00"), Color.Parse("#0E7080"), Color.Parse("#566473")];
    private static readonly Color[] DarkLines = [Color.Parse("#7DB4F5"), Color.Parse("#6CCB9F"), Color.Parse("#C0A2F2"), Color.Parse("#E0B25C"), Color.Parse("#69C6D6"), Color.Parse("#A9B7C4")];

    private Rect _view;
    private FlowNode? _hovered;

    static FlowMapCanvas()
    {
        AffectsRender<FlowMapCanvas>(PlanProperty, SelectedProperty, TracedProperty);
        AffectsMeasure<FlowMapCanvas>(PlanProperty);
        FocusableProperty.OverrideDefaultValue<FlowMapCanvas>(true);
    }

    public FlowMapCanvas()
    {
        EffectiveViewportChanged += (_, change) =>
        {
            _view = change.EffectiveViewport;
            InvalidateVisual();
        };
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public event Action? OpenAsked;

    public FlowPlan Plan
    {
        get => GetValue(PlanProperty);
        set => SetValue(PlanProperty, value);
    }

    public FlowNode? Selected
    {
        get => GetValue(SelectedProperty);
        set => SetValue(SelectedProperty, value);
    }

    public IReadOnlyDictionary<string, Shelf>? Traced
    {
        get => GetValue(TracedProperty);
        set => SetValue(TracedProperty, value);
    }

    protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 900 : available.Width, Plan.Height);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SelectedProperty) return;
        AutomationProperties.SetName(this, Selected is { } node ? Spoken(node) : "Flow map. Use the arrow keys to move along a path.");
        if (Selected is { } chosen) this.BringIntoView(new Rect(0, chosen.Y - FlowLayout.RowHeight * 1.5, 1, FlowLayout.RowHeight * 3));
    }

    private static string Spoken(FlowNode node)
    {
        var place = node.Entity;
        var counts = place is { HoldsMessages: true } ? $", {place.CountText(Shelf.DeadLetters)} dead letters, {place.CountText(Shelf.Active)} active" : "";
        var next = node.After.Count > 0 ? $", goes to {string.Join(", ", node.After.Select(a => a.Label))}" : "";
        return $"{place?.Kind.ToString() ?? "Unknown place"} {place?.Key ?? node.Label}{counts}{next}";
    }

    private double Left(FlowColumn column) => column switch
    {
        FlowColumn.Topics => Side,
        FlowColumn.Subscriptions => Side + (Bounds.Width - 2 * Side) * 0.29,
        _ => Side + (Bounds.Width - 2 * Side) * 0.66,
    };

    private double Room(FlowColumn column) => column switch
    {
        FlowColumn.Topics => Left(FlowColumn.Subscriptions) - Side - 44,
        FlowColumn.Subscriptions => Left(FlowColumn.Targets) - Left(FlowColumn.Subscriptions) - 74,
        _ => Bounds.Width - Side - Left(FlowColumn.Targets),
    };

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (Plan.Nodes.Count == 0) return;
        var paint = new Paint(this);
        var faded = new Paint(this, isFaded: true);
        var lit = Lit();
        var (from, to) = _view.Height > 0 ? (_view.Top - FlowLayout.RowHeight, _view.Bottom + FlowLayout.RowHeight) : (0, Bounds.Height);
        bool Fades(FlowNode node) => lit is not null && !lit.Contains(node);

        foreach (var pass in new[] { true, false })
            foreach (var node in Plan.Nodes)
                foreach (var next in node.After)
                {
                    var fades = Fades(node) || Fades(next);
                    if (fades != pass || Math.Max(node.Y, next.Y) < from || Math.Min(node.Y, next.Y) > to) continue;
                    DrawLink(context, fades ? faded : paint, node, next);
                }
        foreach (var node in Plan.Nodes)
        {
            if (node.Y < from || node.Y > to) continue;
            DrawNode(context, Fades(node) ? faded : paint, node);
        }
        if (Plan.LooseQueuesAt >= from && Plan.LooseQueuesAt <= to)
            context.DrawText(paint.Text(Plan.Nodes.Any(n => n.Entity?.IsRabbit == true) ? "Queues without a binding" : "Queues no topic forwards to", paint.Ink, 14, FontWeight.SemiBold), new Point(Side, Plan.LooseQueuesAt));
    }

    private void DrawLink(DrawingContext context, Paint paint, FlowNode from, FlowNode to)
    {
        var pen = new Pen(paint.Line(from.Line), 3, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var start = Left(from.Column) + Span(paint, from) + Gap;
        var end = Left(to.Column) + (to.Column == FlowColumn.Topics ? 0 : Dot);
        var bend = from.Column == FlowColumn.Topics ? end - 22 : Left(to.Column) - 16 - to.Track % Tracks * 8;
        start = Math.Min(start, bend - 2);
        var shape = new StreamGeometry();
        using (var draw = shape.Open())
        {
            draw.BeginFigure(new Point(start, from.Y), false);
            var distance = to.Y - from.Y;
            if (Math.Abs(distance) > 1)
            {
                var radius = Math.Min(Bend, Math.Abs(distance) / 2);
                var down = Math.Sign(distance);
                draw.LineTo(new Point(Math.Max(start, bend - radius), from.Y));
                draw.QuadraticBezierTo(new Point(bend, from.Y), new Point(bend, from.Y + down * radius));
                draw.LineTo(new Point(bend, to.Y - down * radius));
                draw.QuadraticBezierTo(new Point(bend, to.Y), new Point(bend + radius, to.Y));
            }
            draw.LineTo(new Point(end, to.Y));
            draw.EndFigure(false);
        }
        context.DrawGeometry(null, pen, shape);
    }

    private double Span(Paint paint, FlowNode node)
    {
        if (IsPlate(node)) return Plate(paint, node).Width;
        var (name, detail, more) = Texts(paint, node);
        return 2 * Dot + Gap + name.Width + (detail is null ? 0 : Gap + detail.Width) + (more is null ? 0 : Gap + more.Width);
    }

    private static bool IsPlate(FlowNode node) => node is { Column: FlowColumn.Topics, Line: >= 0 };

    private Rect Plate(Paint paint, FlowNode node) =>
        new(Left(FlowColumn.Topics), node.Y - 12, Math.Min(paint.Text(node.Label, paint.Ink, 13, FontWeight.SemiBold, Room(FlowColumn.Topics) - 20).Width + 20, Room(FlowColumn.Topics)), 24);

    private (FormattedText Name, FormattedText? Detail, FormattedText? More) Texts(Paint paint, FlowNode node)
    {
        var room = Room(node.Column) - 2 * Dot - Gap;
        var place = node.Entity;
        FormattedText? detail = null, more = null;
        if (place is not null && Traced?.TryGetValue(place.Key, out var shelf) == true)
            detail = paint.Text(shelf switch { Shelf.Active => "waiting here", Shelf.NotForwarded => "not forwarded", _ => "dead letter here" }, shelf != Shelf.Active ? paint.Danger : paint.Accent, 12, FontWeight.SemiBold);
        else if (place is { HoldsMessages: true })
        {
            if (place.DeadLetters > 0) detail = paint.Text($"{place.CountText(Shelf.DeadLetters)} dead", paint.Danger, 12, FontWeight.SemiBold);
            if (place.Active > 0 && Room(node.Column) >= NarrowColumn - 80) more = paint.Text($"{place.CountText(Shelf.Active)} active", paint.Muted, 12, FontWeight.Normal);
        }
        if (more is null && node.Note.Length > 0) more = paint.Text(node.Note, paint.Muted, 12, FontWeight.Normal, Math.Max(40, room / 2));
        var taken = (detail is null ? 0 : detail.Width + Gap) + (more is null ? 0 : more.Width + Gap);
        return (paint.Text(node.Label, paint.Ink, 13, FontWeight.Medium, Math.Max(48, room - taken)), detail, more);
    }

    private void DrawNode(DrawingContext context, Paint paint, FlowNode node)
    {
        var isChosen = node == Selected;
        if (IsPlate(node))
        {
            var plate = Plate(paint, node);
            context.DrawRectangle(paint.Line(node.Line), isChosen ? new Pen(paint.Ink, 2) : null, new RoundedRect(plate, 6));
            var title = paint.Text(node.Label, paint.OnLine, 13, FontWeight.SemiBold, plate.Width - 20);
            context.DrawText(title, new Point(plate.Left + 10, node.Y - title.Height / 2));
            if (node.Note.Length > 0 && node.After.Count == 0)
            {
                var note = paint.Text(node.Note, paint.Muted, 12, FontWeight.Normal);
                context.DrawText(note, new Point(plate.Right + Gap, node.Y - note.Height / 2));
            }
            return;
        }
        var x = Left(node.Column);
        var (name, detail, more) = Texts(paint, node);
        if (isChosen || node == _hovered)
            context.DrawRectangle(isChosen ? paint.Chosen : paint.Hover, isChosen ? new Pen(paint.Accent, 1.5) : null,
                new RoundedRect(new Rect(x - 7, node.Y - 14, Span(paint, node) + 14, 28), 7));
        var isDead = node.Entity is { HoldsMessages: true, DeadLetters: > 0 };
        var ring = isDead ? paint.Danger : node.Line >= 0 ? paint.Line(node.Line) : paint.Edge;
        context.DrawEllipse(isDead ? paint.Danger : paint.Surface, new Pen(ring, 2.5), new Point(x + Dot, node.Y), Dot, Dot);
        var at = x + 2 * Dot + Gap;
        context.DrawText(name, new Point(at, node.Y - name.Height / 2));
        at += name.Width + Gap;
        if (detail is not null)
        {
            context.DrawText(detail, new Point(at, node.Y - detail.Height / 2));
            at += detail.Width + Gap;
        }
        if (more is not null) context.DrawText(more, new Point(at, node.Y - more.Height / 2));
    }

    private HashSet<FlowNode>? Lit()
    {
        if (Selected is { } chosen && Plan.Nodes.Contains(chosen)) return Path(chosen);
        if (Traced is not { Count: > 0 } traced) return null;
        return [.. Plan.Nodes.Where(n => n.Entity is { } place && traced.ContainsKey(place.Key)).SelectMany(Path)];
    }

    private static HashSet<FlowNode> Path(FlowNode node)
    {
        var path = new HashSet<FlowNode> { node };
        void Follow(FlowNode at, Func<FlowNode, List<FlowNode>> way)
        {
            foreach (var next in way(at))
                if (path.Add(next)) Follow(next, way);
        }
        Follow(node, n => n.Before);
        Follow(node, n => n.After);
        return path;
    }

    private FlowNode? At(Point point)
    {
        var paint = new Paint(this);
        return Plan.Nodes.FirstOrDefault(n => Math.Abs(n.Y - point.Y) <= FlowLayout.RowHeight / 2 && point.X >= Left(n.Column) - 7 && point.X <= Left(n.Column) + Span(paint, n) + 7);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var node = At(e.GetPosition(this));
        if (node == _hovered) return;
        _hovered = node;
        Cursor = node is null ? Cursor.Default : Hand;
        ToolTip.SetTip(this, node is null ? null : node.Entity?.Key ?? node.Label);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = null;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        Selected = At(e.GetPosition(this));
        if (Selected is not null && e.ClickCount == 2) OpenAsked?.Invoke();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyModifiers != KeyModifiers.None || Plan.Nodes.Count == 0) return;
        if (e.Key == Key.Enter && Selected is not null) OpenAsked?.Invoke();
        else if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right) Selected = Next(e.Key) ?? Selected;
        else return;
        e.Handled = true;
    }

    private FlowNode? Next(Key key)
    {
        if (Selected is not { } from) return Plan.Nodes[0];
        var isLoose = from.Line < 0 && from.Before.Count == 0;
        return key switch
        {
            Key.Down => Plan.Nodes.Where(n => n.Column == from.Column && n.Y > from.Y).MinBy(n => n.Y),
            Key.Up => Plan.Nodes.Where(n => n.Column == from.Column && n.Y < from.Y).MaxBy(n => n.Y),
            _ when isLoose => Plan.Nodes.FirstOrDefault(n => n.Y == from.Y && n.Column == from.Column + (key == Key.Right ? 1 : -1)),
            Key.Right => from.After.MinBy(n => Math.Abs(n.Y - from.Y)),
            _ => from.Before.MinBy(n => Math.Abs(n.Y - from.Y)),
        };
    }

    private sealed class Paint
    {
        private readonly FlowMapCanvas _owner;
        private readonly Typeface _regular, _medium, _strong;
        private readonly IBrush[] _lines;

        public Paint(FlowMapCanvas owner, bool isFaded = false)
        {
            _owner = owner;
            var isDark = owner.ActualThemeVariant == ThemeVariant.Dark;
            var family = owner.TryFindResource("Sans", owner.ActualThemeVariant, out var sans) && sans is FontFamily found ? found : FontFamily.Default;
            (_regular, _medium, _strong) = (new Typeface(family), new Typeface(family, weight: FontWeight.Medium), new Typeface(family, weight: FontWeight.SemiBold));
            (Ink, Muted, Danger, Accent) = (Brush("Ink"), Brush("InkMuted"), Brush("Danger"), Brush("Accent"));
            (Surface, Edge, Chosen, Hover) = (Brush("Surface"), Brush("EdgeStrong"), Brush("Chosen"), Brush("Hover"));
            OnLine = Brush("OnAccent");
            var lines = isDark ? DarkLines : LightLines;
            if (isFaded)
            {
                (Ink, Muted, Danger, Accent, OnLine) = (Mix(Ink, FadedText), Mix(Muted, FadedText), Mix(Danger, FadedText), Mix(Accent, FadedText), Mix(Ink, FadedText + 0.1));
                Edge = Mix(Edge, FadedLine);
                _lines = [.. lines.Select(c => Mix(new ImmutableSolidColorBrush(c), FadedLine))];
            }
            else _lines = [.. lines.Select(c => new ImmutableSolidColorBrush(c))];
        }

        public IBrush Ink { get; }
        public IBrush Muted { get; }
        public IBrush Danger { get; }
        public IBrush Accent { get; }
        public IBrush Surface { get; }
        public IBrush Edge { get; }
        public IBrush Chosen { get; }
        public IBrush Hover { get; }
        public IBrush OnLine { get; }

        public IBrush Line(int index) => _lines[Math.Max(0, index) % _lines.Length];

        public FormattedText Text(string text, IBrush brush, double size, FontWeight weight, double room = double.PositiveInfinity)
        {
            var typeface = weight == FontWeight.SemiBold ? _strong : weight == FontWeight.Medium ? _medium : _regular;
            var shaped = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, brush);
            if (double.IsInfinity(room) || shaped.Width <= room) return shaped;
            shaped.MaxTextWidth = room;
            shaped.MaxLineCount = 1;
            shaped.Trimming = TextTrimming.CharacterEllipsis;
            return shaped;
        }

        private IBrush Mix(IBrush brush, double share)
        {
            if (brush is not ISolidColorBrush { Color: var top } || Surface is not ISolidColorBrush { Color: var under }) return brush;
            byte Blend(byte a, byte b) => (byte)(a * share + b * (1 - share));
            return new ImmutableSolidColorBrush(Color.FromRgb(Blend(top.R, under.R), Blend(top.G, under.G), Blend(top.B, under.B)));
        }

        private IBrush Brush(string name) => _owner.TryFindResource(name, _owner.ActualThemeVariant, out var found) && found is IBrush brush ? brush : Brushes.Gray;
    }
}

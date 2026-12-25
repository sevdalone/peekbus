using Avalonia;
using Avalonia.Controls;

namespace Peekbus.Features.Messages;

public sealed class CellsPanel : Panel
{
    private const double LeastWidth = 70;
    private const double OutOfSight = -10_000;
    public static readonly AttachedProperty<double> ShareProperty = AvaloniaProperty.RegisterAttached<CellsPanel, Control, double>("Share", 3);
    public static readonly AttachedProperty<bool> IsSpareProperty = AvaloniaProperty.RegisterAttached<CellsPanel, Control, bool>("IsSpare");

    static CellsPanel()
    {
        ClipToBoundsProperty.OverrideDefaultValue<CellsPanel>(true);
        AffectsParentMeasure<CellsPanel>(ShareProperty, IsSpareProperty);
    }

    public static double GetShare(Control cell) => cell.GetValue(ShareProperty);
    public static void SetShare(Control cell, double share) => cell.SetValue(ShareProperty, share);
    public static bool GetIsSpare(Control cell) => cell.GetValue(IsSpareProperty);
    public static void SetIsSpare(Control cell, bool isSpare) => cell.SetValue(IsSpareProperty, isSpare);

    public int LeftOut { get; private set; }

    private List<Control> Fitting(double width)
    {
        var cells = Children.Where(c => c.IsVisible).ToList();
        while (width / cells.Count < LeastWidth && cells.FindLastIndex(GetIsSpare) is >= 0 and var last) cells.RemoveAt(last);
        return cells;
    }

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsFinite(available.Width) ? available.Width : 0;
        var cells = Fitting(width);
        var shares = cells.Sum(GetShare);
        foreach (var cell in cells) cell.Measure(new Size(width * GetShare(cell) / shares, available.Height));
        foreach (var cell in Children.Except(cells)) cell.Measure(default);
        return new Size(0, cells.Count == 0 ? 0 : cells.Max(c => c.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var cells = Fitting(final.Width);
        var shares = cells.Sum(GetShare);
        LeftOut = Children.Count(c => c.IsVisible) - cells.Count;
        var at = 0.0;
        foreach (var cell in cells)
        {
            var width = final.Width * GetShare(cell) / shares;
            cell.Arrange(new Rect(at, 0, width, final.Height));
            at += width;
        }
        foreach (var cell in Children.Except(cells)) cell.Arrange(new Rect(OutOfSight, 0, 0, 0));
        return final;
    }
}

using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Peekbus.Features.Export;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Messages;

public sealed partial class MessagesView : UserControl
{
    public MessagesView()
    {
        InitializeComponent();
        SizeChanged += (_, change) =>
        {
            Classes.Set("narrow", change.NewSize.Width < 620);
            TrendPlace.IsVisible = change.NewSize.Width >= 620;
            FitSearch();
        };
        DeadTab.SizeChanged += (_, _) => FitSearch();
        ActiveTab.SizeChanged += (_, _) => FitSearch();
        NotForwardedTab.SizeChanged += (_, _) => FitSearch();
        Table.AddHandler(KeyDownEvent, OnTableKey, RoutingStrategies.Tunnel);
        Table.SelectionChanged += (_, _) =>
        {
            if (Table.SelectedItem == _lastSelected) return;
            _lastSelected = Table.SelectedItem;
            Dispatcher.UIThread.Post(KeepFocus, DispatcherPriority.Loaded);
        };
        Table.AddHandler(PointerPressedEvent, OnTablePress, RoutingStrategies.Tunnel);
        Table.Items.CollectionChanged += OnRowsChanged;
        ExportFlyout.Content = _export;
        _export.Chosen += OnExport;
        FieldFlyout.Content = _picker;
        _picker.Finished += () =>
        {
            FieldFlyout.Hide();
            FocusTable();
        };
        SavedFlyout.Content = _saved;
        _saved.Finished += () =>
        {
            SavedFlyout.Hide();
            FocusTable();
        };
        HeaderCells.LayoutUpdated += (_, _) =>
        {
            if (_picker.DataContext is FieldPicker picker) picker.IsTight = HeaderCells.LeftOut > 0;
        };
        ToolTip.SetTip(ExportButton, $"Save these messages to a file ({(OperatingSystem.IsMacOS() ? "⌘E" : "Ctrl E")})");
        ToolTip.SetTip(ImportButton, $"Send the messages of an exported file ({(OperatingSystem.IsMacOS() ? "⌘I" : "Ctrl I")})");
        SearchBox.AddHandler(KeyDownEvent, OnSearchKey, RoutingStrategies.Tunnel);
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs change)
    {
        if (change is not { Action: NotifyCollectionChangedAction.Add, NewItems.Count: var added } || Table.Scroll is not ScrollViewer { Offset.Y: > 0 } scroll || Table.ItemCount == added) return;
        var height = scroll.Extent.Height / (Table.ItemCount - added - _rowsAbove);
        if (change.NewStartingIndex * height >= scroll.Offset.Y + _rowsAbove * height) return;
        _rowsAbove += added;
        if (_rowsAbove > added) return;
        var place = scroll.Offset.Y;
        Dispatcher.UIThread.Post(() =>
        {
            place += _rowsAbove * height;
            _rowsAbove = 0;
            Table.UpdateLayout();
            scroll.Offset = scroll.Offset.WithY(place);
        }, DispatcherPriority.Send);
    }

    private void FitSearch()
    {
        var tabs = new[] { DeadTab, ActiveTab, NotForwardedTab }.Where(t => t.IsVisible).Sum(t => t.Bounds.Width + t.Margin.Left + t.Margin.Right);
        SearchBox.Width = Math.Clamp(Bounds.Width - SideMargins - tabs, 72, 260);
        SearchIcon.IsVisible = SearchBox.Width >= RoomForIcon;
        SearchBox.PlaceholderText = SearchBox.Width switch { < RoomForHint => "Find", < RoomForFullHint => "Search", _ => "Search messages" };
    }

    private const double SideMargins = 40;
    private const double RoomForIcon = 110;
    private const double RoomForHint = 90;
    private const double RoomForFullHint = 160;
    private readonly ExportView _export = new();

    private readonly FieldPickerView _picker = new();
    private readonly SavedSearchesView _saved = new();
    private int _rowsAbove;
    private object? _lastSelected;

    private Flyout FieldFlyout => (Flyout)Resources["FieldFlyout"]!;

    private Flyout SavedFlyout => (Flyout)Resources["SavedFlyout"]!;

    private void OnSavedAsked(object? sender, RoutedEventArgs click)
    {
        if (DataContext is not ShellViewModel shell) return;
        _saved.DataContext = shell.Messages.PickSearch();
        SavedFlyout.ShowAt(SearchBox);
    }

    private void OnGroupAsked(object? sender, RoutedEventArgs click) => AskFields(GroupButton, m => m.PickGroup(out _));

    private void OnColumnsAsked(object? sender, RoutedEventArgs click) => AskFields(ColumnsButton, m => m.PickColumns(out _));

    private void AskFields(Control place, Func<MessagesViewModel, FieldPicker> picker)
    {
        if (DataContext is not ShellViewModel { Messages: { HasLoaded: true } messages }) return;
        _picker.DataContext = picker(messages);
        FieldFlyout.Placement = place == GroupButton ? PlacementMode.BottomEdgeAlignedLeft : PlacementMode.BottomEdgeAlignedRight;
        FieldFlyout.ShowAt(place);
    }

    private Flyout ExportFlyout => (Flyout)Resources["ExportFlyout"]!;

    public event Action? EditAsked;

    public void AskExport()
    {
        if (DataContext is not ShellViewModel { CanExport: true } shell) return;
        _export.DataContext = shell.Export;
        ExportFlyout.ShowAt(shell.Messages.IsBulkEditing ? BulkPanel : !shell.Messages.HasChecked ? ExportButton : ExportChecked.IsEffectivelyVisible ? ExportChecked : Selection);
    }

    private void OnExportAsked(object? sender, RoutedEventArgs click) => AskExport();

    private async void OnExport(ExportFormat format)
    {
        ExportFlyout.Hide();
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not ShellViewModel { Export: { } export }) return;
        var messages = export.Chosen();
        var (extension, name) = format == ExportFormat.Json ? ("json", "JSON") : ("csv", "CSV");
        var chosen = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export messages", SuggestedFileName = export.SuggestName(), DefaultExtension = extension, ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(name) { Patterns = [$"*.{extension}"], AppleUniformTypeIdentifiers = [format == ExportFormat.Json ? "public.json" : "public.comma-separated-values-text"] }],
        });
        FocusTable();
        if (chosen is null) return;
        if (chosen.TryGetLocalPath() is { } path) await export.Save(path, format, messages);
        else export.Refuse("Peekbus can only export to a folder on this computer.");
    }

    private void OnImportAsked(object? sender, RoutedEventArgs click) => AskImport();

    public async void AskImport()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not ShellViewModel { CanImport: true } shell) return;
        var chosen = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import messages", FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"], AppleUniformTypeIdentifiers = ["public.json"], MimeTypes = ["application/json"] }],
        });
        if (chosen.Count == 0) FocusTable();
        else if (chosen[0].TryGetLocalPath() is { } path) await shell.Import(path);
        else shell.Export.Refuse("Peekbus can only import a file from this computer.");
    }

    private void KeepFocus()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (IsEffectivelyVisible && Table.SelectedIndex >= 0 && (focused is null or TopLevel || focused == Table)) FocusTable();
    }

    public void FocusTable()
    {
        if (Table.SelectedIndex >= 0) Table.ContainerFromIndex(Table.SelectedIndex)?.Focus(NavigationMethod.Directional);
        else Table.Focus();
    }

    public void FocusSearch() => SearchBox.Focus();

    private void OnChip(object? sender, RoutedEventArgs click)
    {
        if (sender is Control { DataContext: ErrorChip chip } && DataContext is ShellViewModel shell) shell.Messages.ToggleChipCommand.Execute(chip);
    }

    private void OnTablePress(object? sender, PointerPressedEventArgs press)
    {
        if (press.Source is Control { DataContext: MessageRow } pressed && pressed.FindAncestorOfType<CheckBox>(true) is null) (DataContext as ShellViewModel)?.Details?.Close();
        if (press.KeyModifiers == KeyModifiers.Shift && (press.Source as Control)?.DataContext is MessageRow row) (DataContext as ShellViewModel)?.Messages.CheckThrough(row);
    }

    private void OnSearchKey(object? sender, KeyEventArgs key)
    {
        if (key.Key is not (Key.Escape or Key.Down or Key.Enter) || DataContext is not ShellViewModel shell) return;
        if (key.Key == Key.Escape) shell.Messages.Search = "";
        FocusTable();
        key.Handled = true;
    }

    private void OnEditTogether(object? sender, RoutedEventArgs click) => Dispatcher.UIThread.Post(FocusBulk, DispatcherPriority.Loaded);

    private void FocusBulk() => (BulkFields.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault() is { SelectedItem: null } field ? field : (Control?)BulkFields.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.Classes.Contains("value")))?.Focus(NavigationMethod.Tab);

    private void OnValueKey(object? sender, KeyEventArgs key)
    {
        if (key.Key != Key.Enter || key.KeyModifiers != KeyModifiers.None || DataContext is not ShellViewModel { Messages.Bulk: { } bulk }) return;
        key.Handled = true;
        if (bulk.ReviewCommand.CanExecute(null)) bulk.ReviewCommand.Execute(null);
    }

    private void OnTableKey(object? sender, KeyEventArgs key)
    {
        if (DataContext is not ShellViewModel shell) return;
        var command = Shortcuts.Command;
        if (key.Key is Key.Up or Key.Down || key is { Key: Key.E, KeyModifiers: KeyModifiers.None }) shell.Details?.Close();
        switch (key.Key)
        {
            case Key.Space when key.KeyModifiers == KeyModifiers.None:
                shell.Messages.ToggleSelected();
                break;
            case Key.A when key.KeyModifiers == command && shell.Messages.CanSelect:
                shell.Messages.CheckAll(true);
                break;
            case Key.Down or Key.Up when key.KeyModifiers == KeyModifiers.Shift:
                var next = Table.SelectedIndex + (key.Key == Key.Down ? 1 : -1);
                if (next < 0 || next >= shell.Messages.Rows.Count) return;
                shell.Messages.CheckThrough(shell.Messages.Rows[next]);
                Table.SelectedIndex = next;
                Table.ScrollIntoView(next);
                FocusTable();
                break;
            case Key.E when key.KeyModifiers == KeyModifiers.Shift && shell.Messages.CanEditTogether:
                shell.EditTogether();
                Dispatcher.UIThread.Post(FocusBulk, DispatcherPriority.Loaded);
                break;
            case Key.E when key.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift && shell.Messages.IsBulkEditing:
                FocusBulk();
                break;
            case Key.E when key.KeyModifiers == KeyModifiers.None:
                EditAsked?.Invoke();
                break;
            case Key.C when key.KeyModifiers == KeyModifiers.None && shell.Messages.CanCompareTwo:
                shell.ComparePair();
                break;
            case Key.L when key.KeyModifiers == KeyModifiers.None:
                shell.Messages.ToggleLive();
                break;
            case Key.G when key.KeyModifiers == KeyModifiers.None:
                OnGroupAsked(null, key);
                break;
            case Key.S when key.KeyModifiers == KeyModifiers.None:
                shell.ShowDetails();
                break;
            case Key.R when key.KeyModifiers == KeyModifiers.None:
                shell.PlanResend();
                break;
            case Key.Delete or Key.Back when key.KeyModifiers == KeyModifiers.None:
                shell.PlanDelete();
                break;
            default:
                return;
        }
        key.Handled = true;
    }
}

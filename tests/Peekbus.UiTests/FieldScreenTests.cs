using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.Messages;

namespace Peekbus.UiTests;

public sealed class FieldScreenTests
{
    [AvaloniaTheory, InlineData("Light", 1440), InlineData("Dark", 1440), InlineData("Light", 980), InlineData("Dark", 980)]
    public async Task Group_and_columns_are_chosen_from_the_list(string theme, int width)
    {
        using var stage = await Stage.Sample(theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light, width);
        var messages = stage.Shell.Messages;
        await stage.Click(stage.Find<Button>("GroupButton"));
        await stage.Until(() => Picker(stage) is { IsReading: false });
        await stage.Settle();
        stage.Shoot($"fields-1-group-{theme}-{width}");
        await stage.Type("subject");
        await stage.Press(Key.Enter);
        await stage.Until(() => messages.GroupLabel == "Subject" && messages.Chips.Count > 0);
        messages.ToggleChipCommand.Execute(messages.Chips[0]);
        await stage.Settle();
        stage.Shoot($"fields-2-grouped-{theme}-{width}");
        messages.ToggleChipCommand.Execute(messages.Chips[0]);
        await stage.Click(stage.Find<Button>("ColumnsButton"));
        await stage.Until(() => Picker(stage) is { PicksOne: false, IsReading: false });
        await stage.Settle();
        await stage.Press(Key.Enter);
        await stage.Press(Key.Down);
        await stage.Press(Key.Enter);
        await stage.Press(Key.Down);
        await stage.Press(Key.Enter);
        await stage.Settle();
        Assert.NotNull(messages.Column3);
        stage.Shoot($"fields-3-picking-{theme}-{width}");
        await stage.Press(Key.Escape);
        await stage.Settle();
        stage.Shoot($"fields-4-columns-{theme}-{width}");
    }

    private static FieldPicker? Picker(Stage stage) => stage.Window.GetVisualDescendants().OfType<FieldPickerView>().FirstOrDefault()?.DataContext as FieldPicker;
}

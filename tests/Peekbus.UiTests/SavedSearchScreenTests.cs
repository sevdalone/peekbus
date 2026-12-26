using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.Messages;

namespace Peekbus.UiTests;

public sealed class SavedSearchScreenTests
{
    [AvaloniaTheory, InlineData("Light", 1440), InlineData("Dark", 980)]
    public async Task A_search_is_saved_and_used_again(string theme, int width)
    {
        using var stage = await Stage.Sample(theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light, width);
        var messages = stage.Shell.Messages;
        await stage.Click(stage.Find<Button>("SavedButton"));
        await stage.Settle();
        stage.Shoot($"saved-1-empty-{theme}-{width}");
        await stage.Press(Key.Escape);
        messages.ToggleChipCommand.Execute(messages.Chips[0]);
        messages.Search = "ORD-7";
        var found = messages.Rows.Count;
        await stage.Settle();
        await stage.Click(stage.Find<Button>("SavedButton"));
        await stage.Settle();
        stage.Shoot($"saved-2-save-{theme}-{width}");
        await stage.Press(Key.Enter);
        await stage.Settle();
        Assert.Single(messages.PickSearch().Items);
        await stage.Press(Key.Escape);
        messages.ToggleChipCommand.Execute(messages.Chips[0]);
        messages.Search = "customer";
        messages.PickSearch().SaveCommand.Execute(null);
        messages.Search = "";
        await stage.Click(stage.Find<Button>("SavedButton"));
        await stage.Settle();
        await stage.Press(Key.Down);
        await stage.Settle();
        stage.Shoot($"saved-3-list-{theme}-{width}");
        await stage.Press(Key.Enter);
        await stage.Settle();
        Assert.Equal(("ORD-7", found), (messages.Search, messages.Rows.Count));
        Assert.DoesNotContain(stage.Window.GetVisualDescendants().OfType<SavedSearchesView>(), v => v.IsEffectivelyVisible);
        stage.Shoot($"saved-4-used-{theme}-{width}");
    }
}

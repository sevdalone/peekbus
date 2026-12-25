using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.Bus;
using Peekbus.Features.EntitySettings;
using Peekbus.Features.Messages;

namespace Peekbus.UiTests;

public sealed class PairAndSettingsTests
{
    [AvaloniaTheory, InlineData("Light", 1440), InlineData("Dark", 1440), InlineData("Light", 980), InlineData("Dark", 980)]
    public async Task Two_messages_stand_side_by_side(string theme, int width)
    {
        using var stage = await Stage.Sample(theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light, width);
        stage.Find<ListBox>("Table").ContainerFromIndex(0)!.Focus();
        await stage.Press(Key.Space);
        Assert.False(stage.Find<Button>("ComparePair").IsVisible);
        await stage.Press(Key.Down);
        await stage.Press(Key.Space);
        await stage.Settle();
        stage.Shoot($"pair-0-bar-{theme}-{width}");
        await stage.Press(Key.C);
        await stage.Settle();
        var pair = stage.Shell.Pair!;
        Assert.True(stage.Find<ListBox>("PairRows").IsEffectivelyVisible);
        Assert.False(stage.Shell.ShowsSide);
        stage.Shoot($"pair-1-differs-{theme}-{width}");
        pair.ShowsAll = true;
        await stage.Settle();
        stage.Shoot($"pair-2-all-{theme}-{width}");
        await stage.Press(Key.Escape);
        Assert.Null(stage.Shell.Pair);
        Assert.Equal(2, stage.Shell.Messages.CheckedCount);
        await stage.Click(stage.Find<Button>("ComparePair"));
        Assert.NotNull(stage.Shell.Pair);
    }

    [AvaloniaTheory, InlineData("Light", 1440), InlineData("Dark", 1440), InlineData("Light", 980), InlineData("Dark", 980)]
    public async Task Settings_open_next_to_the_messages(string theme, int width)
    {
        using var stage = await Stage.Sample(theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light, width);
        await stage.Click(stage.Find<Button>("SettingsOf"));
        await stage.Until(() => stage.Shell.Details is { HasAnswer: true });
        Assert.True(stage.Shell.IsShowingDetails);
        Assert.False(stage.Shell.IsInspecting);
        stage.Shoot($"settings-{theme}-{width}");
        await stage.Shell.OpenEntityCommand.ExecuteAsync(new BusEntity(EntityKind.Topic, "orders"));
        await stage.Until(() => stage.Shell.Details is { Title: "orders", HasAnswer: true });
        stage.Shoot($"settings-topic-{theme}-{width}");
        await stage.Press(Key.Escape);
        Assert.Null(stage.Shell.Details);
    }

    [AvaloniaFact]
    public async Task Settings_make_room_for_a_message_and_for_a_review()
    {
        using var stage = await Stage.Sample();
        stage.Find<ListBox>("Table").ContainerFromIndex(0)!.Focus();
        await stage.Press(Key.S);
        Assert.True(stage.Shell.IsShowingDetails);
        await stage.Press(Key.Down);
        Assert.True(stage.Shell.IsInspecting);
        await stage.Press(Key.S);
        stage.Shell.PlanResend();
        await stage.Settle();
        Assert.Equal((true, false, false), (stage.Shell.IsPlanning, stage.Shell.IsShowingDetails, stage.Shell.IsInspecting));
        await stage.Press(Key.Escape);
        Assert.True(stage.Shell.IsShowingDetails);
        await stage.Click((Control)stage.Find<ListBox>("Table").ContainerFromIndex(3)!);
        Assert.True(stage.Shell.IsInspecting);
    }

    [AvaloniaFact]
    public async Task Settings_that_fail_can_be_tried_again()
    {
        var fails = true;
        await using var bus = new SlowBus { One = () => fails ? throw new InvalidOperationException("No permission.") : Task.FromResult(new OneDescribed([new("Status", "Active")])) };
        var page = new EntitySettingsViewModel(bus, () => { });
        await page.Follow(new BusEntity(EntityKind.Queue, "q"));
        Assert.Equal((false, false), (page.HasAnswer, page.IsReading));
        Assert.Contains("No permission", page.Problem);
        fails = false;
        await page.ReadCommand.ExecuteAsync(null);
        Assert.Equal((true, ""), (page.HasAnswer, page.Problem));
    }
}

using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.Bus;
using Peekbus.Features.Messages;

namespace Peekbus.UiTests;

public sealed class BulkEditTests
{
    private static async Task<(Stage Stage, BulkEditViewModel Bulk)> Editing(string theme = "Light", int width = 1440)
    {
        var stage = await Stage.Sample(theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light, width);
        stage.Shell.Messages.ToggleChipCommand.Execute(stage.Shell.Messages.Chips[0]);
        stage.Shell.Messages.CheckAll(true);
        await stage.Settle();
        stage.Shoot($"bulk-0-bar-{theme}-{width}");
        await stage.Click(stage.Find<Button>("EditTogether"));
        await stage.Settle();
        return (stage, stage.Shell.Messages.Bulk!);
    }

    private static async Task Set(Stage stage, BulkEditViewModel bulk, string label, string value)
    {
        bulk.Changes[^1].Field = bulk.Fields.Single(f => f.Label == label);
        bulk.Changes[^1].Value = value;
        await bulk.Working;
        await stage.Settle();
    }

    private static ComboBox FieldBox(Stage stage) => stage.Window.GetVisualDescendants().OfType<ComboBox>().First(c => c.Classes.Contains("field"));

    [AvaloniaTheory, InlineData("Light", 1440), InlineData("Dark", 980)]
    public async Task Properties_and_list_fields_change_too(string theme, int width)
    {
        var (stage, bulk) = await Editing(theme, width);
        using var _ = stage;
        await Set(stage, bulk, "lines[].qty", "5");
        bulk.AddFieldCommand.Execute(null);
        await Set(stage, bulk, "Source", "importer");
        Assert.Equal($"{stage.Shell.Messages.CheckedCount} will change", bulk.Summary);
        Assert.Equal("qty: [5, 5], Source: \"importer\"", stage.Shell.Messages.Rows[0].Bulk!.After);
        stage.Shoot($"bulk-list-{theme}-{width}");
        FieldBox(stage).IsDropDownOpen = true;
        await stage.Settle();
        stage.Shoot($"bulk-list-fields-{theme}-{width}");
        FieldBox(stage).IsDropDownOpen = false;
        stage.Shell.Inspector.ShowPropertiesCommand.Execute(null);
        await stage.Settle();
        stage.Shoot($"bulk-list-properties-{theme}-{width}");
        foreach (var row in stage.Shell.Messages.Rows.Skip(1)) row.IsChecked = false;
        bulk.Remove(bulk.Changes[0]);
        await bulk.Working;
        stage.Shell.PlanResend();
        await stage.Settle();
        Assert.Equal([("Source: storefront", false), ("Source: importer", true)], stage.Shell.Plan!.EditedLines.Select(l => (l.Text, l.IsAdded)));
        stage.Shoot($"bulk-list-review-{theme}-{width}");
        stage.Shell.Plan.Close();
        var (messages, inspector) = (stage.Shell.Messages, stage.Shell.Inspector);
        messages.EndBulk(true);
        await stage.Settle();
        Assert.Equal((1, "1 property changed", true), (messages.EditCount, inspector.EditText, inspector.MayDiscard));
        Assert.Equal(("storefront", "importer"), inspector.Properties.Single(p => p.Name == "Source") is var shown ? (shown.Before, shown.Value) : default);
        inspector.DiscardEditsCommand.Execute(null);
        Assert.Equal((0, "", false), (messages.EditCount, inspector.EditText, messages.Selected!.IsEdited));
    }

    [AvaloniaTheory, InlineData("Light", 1440), InlineData("Dark", 1440), InlineData("Light", 980), InlineData("Dark", 980)]
    public async Task One_field_changes_in_every_ticked_message(string theme, int width)
    {
        var (stage, bulk) = await Editing(theme, width);
        using var _ = stage;
        var count = stage.Shell.Messages.CheckedCount;
        Assert.True(FieldBox(stage).IsKeyboardFocusWithin);
        stage.Shoot($"bulk-1-start-{theme}-{width}");
        await Set(stage, bulk, "payment.gateway", "backup");
        Assert.Equal($"{count} will change", bulk.Summary);
        Assert.Equal(count, stage.Shell.Messages.EditCount);
        stage.Shoot($"bulk-2-set-{theme}-{width}");
        await stage.Click(stage.Find<Button>("ReviewBulk"));
        await stage.Until(() => stage.Shell.Plan is not null);
        var targets = stage.Find<ComboBox>("TargetBox");
        Assert.Equal("orders", stage.Shell.Plan!.Target!.Name);
        targets.SelectedItem = stage.Shell.Plan.Targets.Single(t => t.Name == "payment-capture");
        await stage.Settle();
        Assert.Equal("payment-capture", stage.Shell.Plan.Plan.Target!.Name);
        Assert.Same(stage.Shell.Plan.Target, targets.SelectedItem);
        Assert.True(stage.Shell.Plan.IsLocked);
        stage.Shoot($"bulk-3-review-{theme}-{width}");
        targets.IsDropDownOpen = true;
        await stage.Settle();
        stage.Shoot($"bulk-4-targets-{theme}-{width}");
        targets.IsDropDownOpen = false;
        await stage.Settle();
        stage.Shell.Plan.RunCommand.Execute(null);
        await Task.Delay(450, TestContext.Current.CancellationToken);
        stage.Shell.Plan.RunCommand.Execute(null);
        await stage.Until(() => stage.Shell.Plan is { IsDone: true });
        Assert.Equal("They went to payment-capture.", stage.Shell.Plan.ResultText);
        await stage.Until(() => stage.Shell.Messages.Entity!.DeadLetters == 214 - count);
        Assert.Null(stage.Shell.Messages.Bulk);
        Assert.Equal(0, stage.Shell.Messages.EditCount);
        stage.Shoot($"bulk-5-done-{theme}-{width}");
        await stage.Shell.Messages.Open(new BusEntity(EntityKind.Queue, "payment-capture") { Active = 6 + count }, Shelf.Active, MessageFilter.None);
        await stage.Shell.Messages.Whole;
        Assert.Equal(count, stage.Shell.Messages.Rows.Count(r => Encoding.UTF8.GetString(r.Message.Body.Span).Contains("\"backup\"")));
    }

    [AvaloniaFact]
    public async Task A_second_field_and_a_wrong_value()
    {
        var (stage, bulk) = await Editing();
        using var _ = stage;
        await Set(stage, bulk, "payment.gateway", "backup");
        bulk.AddFieldCommand.Execute(null);
        await stage.Settle();
        await Set(stage, bulk, "payment.timeoutSeconds", "soon");
        Assert.Equal("payment.timeoutSeconds is a number, so type a number", bulk.HoldReason);
        Assert.False(bulk.ReviewCommand.CanExecute(null));
        Assert.Equal(0, stage.Shell.Messages.EditCount);
        stage.Shoot("bulk-6-wrong");
        stage.Shell.PlanResend();
        Assert.Null(stage.Shell.Plan);
        await Set(stage, bulk, "payment.timeoutSeconds", "90");
        Assert.Equal("payment.gateway becomes \"backup\", payment.timeoutSeconds becomes 90", bulk.Detail);
        stage.Shoot("bulk-7-two");
        stage.Shell.PlanResend();
        await stage.Settle();
        await Set(stage, bulk, "payment.timeoutSeconds", "soon");
        Assert.False(stage.Shell.Plan!.RunCommand.CanExecute(null));
        stage.Shoot("bulk-8-held");
        await Set(stage, bulk, "payment.timeoutSeconds", "60");
        Assert.True(stage.Shell.Plan!.RunCommand.CanExecute(null));
        Assert.Contains("becomes 60", stage.Shell.Plan.Plan.Steps[0].Detail);
        bulk.Changes[1].RemoveCommand.Execute(null);
        await bulk.Working;
        Assert.Equal("payment.gateway becomes \"backup\"", stage.Shell.Plan!.Plan.Steps[0].Detail);
    }

    [AvaloniaFact]
    public async Task Escape_asks_before_it_drops_the_edit()
    {
        var (stage, bulk) = await Editing();
        using var _ = stage;
        await Set(stage, bulk, "payment.gateway", "backup");
        Assert.Contains("\"backup\"", stage.Shell.Inspector.Document.Text);
        Assert.False(stage.Shell.Inspector.IsEditable);
        await stage.Press(Key.Escape);
        Assert.True(stage.Shell.IsAsking);
        stage.Shoot("bulk-9-asks");
        stage.Shell.AcceptQuestionCommand.Execute(null);
        await stage.Settle();
        Assert.Equal((null, 0), (stage.Shell.Messages.Bulk, stage.Shell.Messages.EditCount));
        Assert.Contains("\"primary\"", stage.Shell.Inspector.Document.Text);
        Assert.True(stage.Shell.Inspector.IsEditable);
        Assert.True(stage.Shell.Messages.HasChecked);
    }

    [AvaloniaFact]
    public async Task Everything_works_from_the_keyboard()
    {
        using var stage = await Stage.Sample();
        stage.Find<ListBox>("Table").ContainerFromIndex(0)!.Focus();
        await stage.Press(Key.Space);
        await stage.Press(Key.Down);
        await stage.Press(Key.Space);
        await stage.Press(Key.E, KeyModifiers.Shift);
        await stage.Settle();
        Assert.True(FieldBox(stage).IsKeyboardFocusWithin);
        await stage.Press(Key.Down);
        await stage.Press(Key.Down);
        await stage.Press(Key.Tab);
        await stage.Type("web");
        await stage.Settle();
        Assert.Equal("2 will change", stage.Shell.Messages.Bulk!.Summary);
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Plan is not null);
        FieldBox(stage).Focus();
        FieldBox(stage).IsDropDownOpen = true;
        await stage.Settle();
        await stage.Press(Key.Escape);
        Assert.False(FieldBox(stage).IsDropDownOpen);
        Assert.NotNull(stage.Shell.Plan);
        await stage.Press(Key.Escape);
        Assert.Null(stage.Shell.Plan);
        Assert.NotNull(stage.Shell.Messages.Bulk);
    }

    [AvaloniaFact]
    public async Task A_destination_that_disappears_closes_the_review()
    {
        using var stage = await Stage.Sample();
        stage.Shell.Messages.CheckAll(true);
        stage.Shell.PlanResend();
        await stage.Settle();
        stage.Shell.Plan!.Target = stage.Shell.Plan.Targets.Single(t => t.Name == "refunds");
        Assert.Equal("refunds", stage.Shell.Plan.Plan.Destination);
        stage.Shell.Messages.Rows[0].IsChecked = false;
        Assert.Equal("refunds", stage.Shell.Plan.Plan.Destination);
        stage.Shell.PlanResend("gone");
        Assert.Null(stage.Shell.Plan);
    }

    [AvaloniaFact]
    public async Task Ticking_and_untick_moves_messages_in_and_out()
    {
        var (stage, bulk) = await Editing();
        using var _ = stage;
        var count = stage.Shell.Messages.CheckedCount;
        await Set(stage, bulk, "payment.gateway", "backup");
        stage.Shell.PlanResend();
        await stage.Settle();
        stage.Shell.Messages.Rows[0].IsChecked = false;
        await bulk.Working;
        await stage.Settle();
        Assert.Equal((count - 1, count - 1), (stage.Shell.Messages.EditCount, stage.Shell.Plan!.EditedCount));
        Assert.Equal(BulkState.NotSelected, stage.Shell.Messages.Rows[0].Bulk!.State);
        Assert.False(stage.Shell.Messages.Rows[0].IsEdited);
        stage.Shell.RefreshCommand.Execute(null);
        await stage.Until(() => !stage.Shell.IsRefreshing && stage.Shell.Messages.CheckedCount == count - 1);
        await bulk.Working;
        Assert.Equal(count - 1, stage.Shell.Messages.EditCount);
    }
}

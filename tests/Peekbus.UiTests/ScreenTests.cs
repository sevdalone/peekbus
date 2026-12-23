using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;

namespace Peekbus.UiTests;

public class ScreenTests
{
    private static ThemeVariant Theme(string name) => name == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task First_run(string theme)
    {
        using var stage = await Stage.Welcome(Theme(theme));
        Assert.True(stage.Shell.IsConnecting);
        stage.Shoot($"1-connect-{theme}");
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task Workbench_opens_on_the_worst_entity(string theme)
    {
        using var stage = await Stage.Sample(Theme(theme));
        Assert.Equal("billing", stage.Shell.Messages.Entity!.Name);
        Assert.Equal(Shelf.DeadLetters, stage.Shell.Messages.Shelf);
        Assert.Equal("billing", stage.Shell.Tree.Selected!.Name);
        stage.Shoot($"2-workbench-{theme}");
    }

    [AvaloniaFact]
    public async Task Small_window_still_works()
    {
        using var stage = await Stage.Sample(width: 980, height: 560);
        stage.Shoot("3-small");
    }

    [AvaloniaFact]
    public async Task Keyboard_alone_resends_filtered_messages()
    {
        using var stage = await Stage.Sample();
        await stage.Press(Key.K, Stage.Command);
        Assert.True(stage.Shell.Commands.IsOpen);
        stage.Shoot("4-command-start");
        await stage.Type("resend billing where error is InvalidCurrency");
        stage.Shoot("5-command-typed");
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Plan is not null);
        var count = stage.Shell.Plan!.Plan.Count;
        Assert.Equal(stage.Shell.Messages.Rows.Count, count);
        Assert.All(stage.Shell.Messages.Rows, r => Assert.Equal("InvalidCurrency", r.Error));
        Assert.True(stage.Shell.IsReadOnly);
        stage.Shoot("6-plan");
        await stage.Until(() => stage.Find<Button>("RunButton").IsFocused);
        await stage.Press(Key.Enter);
        Assert.True(stage.Shell.IsUnlocked);
        Assert.False(stage.Shell.Plan.IsRunning || stage.Shell.Plan.IsDone);
        stage.Shoot("6-plan-unlocked");
        await Task.Delay(450, TestContext.Current.CancellationToken);
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Plan is { IsDone: true });
        await stage.Until(() => stage.Shell.Messages.Entity!.DeadLetters == 214 - count);
        stage.Shoot("7-result");
    }

    [AvaloniaFact]
    public async Task Selecting_and_editing()
    {
        using var stage = await Stage.Sample();
        stage.Find<ListBox>("Table").ContainerFromIndex(0)!.Focus();
        await stage.Press(Key.Space);
        await stage.Press(Key.Down);
        await stage.Press(Key.Space);
        Assert.Equal(2, stage.Shell.Messages.CheckedCount);
        await stage.Press(Key.E);
        var text = stage.Shell.Inspector.Document.Text;
        stage.Shell.Inspector.Document.Text = text.Replace("\"primary\"", "\"fallback\"").Replace("30", "90");
        await stage.Settle();
        Assert.Equal("2 lines changed", stage.Shell.Inspector.EditText);
        stage.Shoot("8-edited");
        await stage.Press(Key.Escape);
        await stage.Press(Key.R);
        await stage.Until(() => stage.Shell.Plan is not null);
        Assert.Equal(2, stage.Shell.Plan!.Plan.Count);
        Assert.Equal(1, stage.Shell.Plan.EditedCount);
        stage.Shoot("9-plan-edited");
        await stage.Press(Key.Escape);
        Assert.Null(stage.Shell.Plan);
        Assert.Equal(2, stage.Shell.Messages.CheckedCount);
    }

    [AvaloniaFact]
    public async Task Typing_e_or_r_in_the_editor_only_types()
    {
        using var stage = await Stage.Sample();
        stage.Find<ListBox>("Table").ContainerFromIndex(0)!.Focus();
        await stage.Press(Key.E);
        await stage.Press(Key.R);
        await stage.Press(Key.Back);
        Assert.Null(stage.Shell.Plan);
    }

    [AvaloniaFact]
    public async Task Purge_needs_the_name_typed()
    {
        using var stage = await Stage.Sample();
        stage.Shell.PlanPurgeCommand.Execute(null);
        await stage.Settle();
        Assert.False(stage.Shell.Plan!.RunCommand.CanExecute(null));
        await stage.Until(() => stage.Find<TextBox>("NameBox").IsFocused);
        await stage.Type("Sample shop/billin");
        Assert.False(stage.Shell.Plan.RunCommand.CanExecute(null));
        stage.Shoot("10-purge");
        await stage.Type("g");
        Assert.True(stage.Shell.Plan.RunCommand.CanExecute(null));
        await stage.Shell.Plan.RunCommand.ExecuteAsync(null);
        await Task.Delay(450, TestContext.Current.CancellationToken);
        await stage.Shell.Plan.RunCommand.ExecuteAsync(null);
        await stage.Until(() => stage.Shell.Messages.IsEmpty);
        stage.Shoot("11-empty");
    }

    [AvaloniaFact]
    public async Task Selecting_a_topic_explains_itself()
    {
        using var stage = await Stage.Sample();
        stage.Shell.Tree.Selected = stage.Shell.Tree.Rows.First(r => r.Name == "payments");
        await stage.Settle();
        Assert.True(stage.Shell.Messages.IsTopic);
        stage.Shoot("12-topic");
    }

    [AvaloniaFact]
    public async Task Search_filters_as_you_type()
    {
        using var stage = await Stage.Sample();
        await stage.Press(Key.F, Stage.Command);
        await stage.Type("ord-70007");
        Assert.Single(stage.Shell.Messages.Rows);
        stage.Shoot("13-search");
        await stage.Type("zzz");
        Assert.True(stage.Shell.Messages.IsEmpty);
    }

    [AvaloniaFact]
    public async Task Bad_connection_string_is_explained()
    {
        using var stage = await Stage.Welcome();
        stage.Shell.Connect!.ConnectionString = "nonsense";
        stage.Shell.Connect.ConnectCommand.Execute(null);
        await stage.Settle();
        Assert.NotEqual("", stage.Shell.Connect.Problem);
        stage.Shoot("14-connect-error");
        Assert.True(stage.Shell.IsConnecting);
        Assert.Empty(stage.Shell.Connections);
    }

    [AvaloniaFact]
    public async Task An_order_is_found_everywhere()
    {
        using var stage = await Stage.Sample();
        var order = System.Text.Json.JsonDocument.Parse(stage.Shell.Messages.Rows[0].Message.Body).RootElement.GetProperty("orderId").GetString()!;
        await stage.Press(Key.K, Stage.Command);
        await stage.Type($"find {order} everywhere");
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Everywhere is { IsSearching: false });
        Assert.NotEmpty(stage.Shell.Everywhere!.Hits);
        Assert.False(stage.Shell.Inspector.IsEditable);
        stage.Shoot("15-everywhere");
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Everywhere is null && stage.Shell.Messages.Rows.Count > 0);
        Assert.Equal(order, stage.Shell.Messages.Search);
    }

    [AvaloniaFact]
    public async Task Leaving_with_an_unsent_edit_asks_first()
    {
        using var stage = await Stage.Sample();
        stage.Shell.Inspector.Document.Text += " ";
        stage.Shell.UseCommand.Execute(Peekbus.Features.Connections.Connection.Sample);
        await stage.Settle();
        Assert.True(stage.Shell.IsAsking);
        Assert.Equal(1, stage.Shell.Messages.EditCount);
        stage.Shoot("16-question");
        await stage.Press(Key.Escape);
        Assert.False(stage.Shell.IsAsking);
        stage.Shell.Inspector.DiscardEditsCommand.Execute(null);
    }

    [AvaloniaFact]
    public async Task Cancelling_a_one_message_review_leaves_no_tick_behind()
    {
        using var stage = await Stage.Sample();
        stage.Find<ListBox>("Table").ContainerFromIndex(0)!.Focus();
        await stage.Press(Key.R);
        Assert.Equal(1, stage.Shell.Messages.CheckedCount);
        await stage.Press(Key.Escape);
        Assert.Equal(0, stage.Shell.Messages.CheckedCount);
    }

    [AvaloniaFact]
    public async Task The_keyboard_still_works_after_a_refresh_and_a_command()
    {
        using var stage = await Stage.Sample();
        await stage.Press(Key.Space);
        Assert.Equal(1, stage.Shell.Messages.CheckedCount);
        await stage.Shell.RefreshCommand.ExecuteAsync(null);
        await stage.Settle();
        await stage.Press(Key.Down);
        await stage.Press(Key.Space);
        Assert.Equal(2, stage.Shell.Messages.CheckedCount);
        await stage.Press(Key.K, Stage.Command);
        await stage.Type("payment-capture");
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Messages.Entity!.Name == "payment-capture" && stage.Shell.Messages.Rows.Count > 0);
        await stage.Press(Key.Space);
        Assert.Equal(1, stage.Shell.Messages.CheckedCount);
    }

    [AvaloniaFact]
    public async Task The_review_follows_the_ticks()
    {
        using var stage = await Stage.Sample();
        stage.Shell.Messages.Rows[0].IsChecked = true;
        stage.Shell.Messages.Rows[1].IsChecked = true;
        stage.Shell.PlanResendCommand.Execute(null);
        stage.Shell.Messages.Rows[1].IsChecked = false;
        Assert.Equal([stage.Shell.Messages.Rows[0].Message.Sequence], stage.Shell.Plan!.Sequences);
        stage.Shell.Messages.Rows[0].IsChecked = false;
        Assert.Null(stage.Shell.Plan);
        await stage.Settle();
    }

    private static readonly IReadOnlyList<FoundNamespace> Shops = [.. new[] { ("shop-dev", "Shop development"), ("shop-prod", "Shop production"), ("shop-test", "Shop development"), ("warehouse-dev", "Warehouse"), ("warehouse-events-west-europe", "Warehouse"), ("warehouse-prod", "Warehouse"), ("web-analytics", "Marketing") }
        .Select(n => new FoundNamespace(n.Item1, $"{n.Item1}.servicebus.windows.net", n.Item2, "westeurope", n.Item1.EndsWith("prod") ? "Premium" : "Standard"))];

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task Signing_in_lists_namespaces_to_choose_from(string theme)
    {
        using var stage = await Stage.Welcome(Theme(theme));
        stage.Azure.Answer = _ => Task.FromResult(Shops);
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        await stage.Settle();
        stage.Shoot($"17-sign-in-{theme}");
        Assert.True(stage.Find<Button>("ConnectButton") is { IsEffectivelyEnabled: true, IsFocused: true });
        await stage.Press(Key.Enter);
        await stage.Until(() => form.IsChoosing && stage.Find<TextBox>("NamespaceFilter").IsFocused);
        Assert.Equal("shop-dev", form.Chosen!.Name);
        stage.Shoot($"18-namespaces-{theme}");
        await stage.Type("ware");
        await stage.Press(Key.Down);
        Assert.Equal(3, form.Namespaces.Count);
        Assert.Equal("warehouse-events-west-europe", form.Chosen!.Name);
        await stage.Type("zzz");
        Assert.True(form.FoundNothing);
        stage.Shoot($"19-namespaces-none-{theme}");
    }

    [AvaloniaFact]
    public async Task An_account_without_namespaces_can_type_a_name()
    {
        using var stage = await Stage.Welcome();
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        await form.ConnectCommand.ExecuteAsync(null);
        await stage.Settle();
        Assert.True(form.IsNaming && stage.Find<TextBox>("HostBox").IsFocused);
        Assert.Contains("no Service Bus namespaces", form.Problem);
        stage.Shoot("20-type-a-name");
        await form.ConnectCommand.ExecuteAsync(null);
        Assert.Equal("Type the namespace name first.", form.Problem);
        stage.Azure.Answer = _ => throw new Azure.RequestFailedException(403, "no");
        form.ShowListCommand.Execute(null);
        await form.ConnectCommand.ExecuteAsync(null);
        Assert.True(form.IsNaming);
        Assert.Contains("doesn’t let this account list", form.Problem);
    }

    [AvaloniaFact]
    public async Task A_sign_in_that_never_finishes_can_be_stopped()
    {
        using var stage = await Stage.Welcome();
        stage.Azure.Answer = async cancel => { await Task.Delay(Timeout.Infinite, cancel); return Shops; };
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        form.ConnectCommand.Execute(null);
        await stage.Settle();
        Assert.True(form.IsChecking);
        stage.Shoot("21-signing-in");
        await stage.Press(Key.Escape);
        await stage.Settle();
        Assert.False(form.IsChecking);
        Assert.Equal("", form.Problem);
        stage.Azure.Answer = _ => Task.FromResult(Shops);
        await form.ConnectCommand.ExecuteAsync(null);
        Assert.True(form.IsChoosing);
    }

    [AvaloniaFact]
    public async Task The_sample_shows_the_way_out_and_back()
    {
        using var stage = await Stage.Sample();
        Assert.True(stage.Find<Button>("LeaveSample").IsEffectivelyVisible);
        stage.Find<Button>("LeaveSample").Command!.Execute(null);
        await stage.Settle();
        Assert.True(stage.Shell.IsConnecting);
        Assert.False(stage.Shell.IsSample);
        await stage.Press(Key.Escape);
        Assert.True(stage.Shell.IsSample);
    }
}

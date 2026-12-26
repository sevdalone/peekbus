using Avalonia;
using Avalonia.Headless;
using Peekbus.Features.Ai;
using Peekbus.Features.Flow;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.Bus;
using Peekbus.Features.Compose;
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
        Assert.True(stage.Shell.IsReadOnly);
        await Task.Delay(850, TestContext.Current.CancellationToken);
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
    public async Task Purge_needs_the_count_typed()
    {
        using var stage = await Stage.Sample();
        stage.Shell.PlanPurgeCommand.Execute(null);
        await stage.Settle();
        await stage.Until(() => stage.Find<TextBox>("CountBox").IsFocused);
        await stage.Press(Key.Enter);
        Assert.True(stage.Shell.IsUnlocked);
        await stage.Type("21");
        Assert.False(stage.Shell.Plan!.RunCommand.CanExecute(null));
        stage.Shoot("10-purge");
        await stage.Type("4");
        Assert.True(stage.Shell.Plan.RunCommand.CanExecute(null));
        stage.Shoot("10-purge-typed");
        await Task.Delay(450, TestContext.Current.CancellationToken);
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Messages.IsEmpty);
        stage.Shoot("11-empty");
    }

    [AvaloniaTheory, InlineData("light", 1440), InlineData("dark", 1440), InlineData("narrow", 980)]
    public async Task Live_messages_say_why_there_is_no_delete(string name, int width)
    {
        using var stage = await Stage.Sample(name == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, width, width < 1000 ? 560 : 900);
        Assert.False(stage.Find<TextBlock>("LiveNote").IsEffectivelyVisible);
        stage.Shell.ShowActiveCommand.Execute(null);
        await stage.Settle();
        await stage.Until(() => stage.Shell.Inspector.HasMessage);
        Assert.True(stage.Find<TextBlock>("LiveNote").IsEffectivelyVisible);
        stage.Shoot($"live-note-{name}");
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
        await stage.Settle();
        Assert.Equal("All subscriptions", stage.Find<ComboBox>("SubscriptionBox").SelectedItem);
        stage.Shoot($"18-namespaces-{theme}");
        await stage.Type("ware");
        await stage.Press(Key.Down);
        Assert.Equal(3, form.Namespaces.Count);
        Assert.Equal("warehouse-events-west-europe", form.Chosen!.Name);
        await stage.Type("zzz");
        Assert.True(form.FoundNothing);
        stage.Shoot($"19-namespaces-none-{theme}");
        form.Filter = "";
        form.Subscription = "Warehouse";
        Assert.Equal((3, "3 of 7 namespaces"), (form.Namespaces.Count, form.CountText));
        await stage.Settle();
        stage.Shoot($"67-subscription-{theme}");
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task A_browser_sign_in_is_remembered_and_can_be_ended(string theme)
    {
        using var stage = await Stage.Welcome(Theme(theme));
        stage.Azure.Answer = _ => Task.FromResult(Shops);
        stage.Azure.Browser.Add(FakeAzure.Sam);
        stage.Azure.Unread = [new(FakeAzure.Sam with { Tenant = "w", TenantName = "Warehouse Ltd" }, true)];
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        await stage.Until(() => form.IsChoosing && !form.IsChecking);
        await stage.Settle();
        Assert.Equal("Sign in to Warehouse Ltd", form.RenewLabel);
        stage.Shoot($"66-namespaces-missing-{theme}");
        stage.Azure.Unread = [];
        await stage.Click(stage.Find<Button>("RenewButton"));
        await stage.Until(() => !form.IsChecking && !form.ShowsMissing);
        await form.SignOutCommand.ExecuteAsync(form.People.Single());
        Assert.True(form.IsWelcoming);
        Assert.Empty(stage.Azure.Browser);
        Assert.Empty(form.Namespaces);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task An_empty_list_says_why_and_offers_the_way_on(string theme)
    {
        using var stage = await Stage.Welcome(Theme(theme));
        stage.Azure.Browser.Add(FakeAzure.Sam);
        stage.Azure.Unread = [new(FakeAzure.Sam, true)];
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        await stage.Until(() => form.IsEmpty && !form.IsChecking && stage.Find<Button>("RenewButton").IsFocused);
        Assert.Equal("Sign in again", form.RenewLabel);
        Assert.False(stage.Find<TextBox>("NamespaceFilter").IsEffectivelyVisible);
        Assert.False(stage.Find<Button>("ConnectButton").IsEffectivelyVisible);
        stage.Shoot($"70-empty-list-{theme}");
        stage.Azure.Unread = [new(FakeAzure.Sam, false)];
        await stage.Click(stage.Find<Button>("RenewButton"));
        await stage.Until(() => form.MissingText.StartsWith("Azure didn’t answer") && !form.IsChecking);
        Assert.Equal("Read again", form.RenewLabel);
        stage.Azure.Unread = [];
        stage.Azure.Answer = _ => Task.FromResult(Shops);
        await stage.Click(stage.Find<Button>("RenewButton"));
        await stage.Until(() => form.Namespaces.Count == 7 && stage.Find<Button>("ConnectButton").IsEffectivelyVisible);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task The_command_line_is_offered_but_the_browser_comes_first(string theme)
    {
        using var stage = await Stage.Welcome(Theme(theme));
        stage.Azure.Answer = _ => Task.FromResult(Shops);
        stage.Azure.CommandLine.Add(new AzureAccount("s", "shop.example", "ops@shop.example"));
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        await stage.Settle();
        stage.Shoot($"68-sign-in-both-{theme}");
        stage.Azure.Unread = [new(new AzureAccount("t", "old.example", "old@shop.example"), true)];
        await stage.Click(stage.Find<Button>("CommandLineButton"));
        await stage.Until(() => form.IsChoosing && !form.IsChecking);
        Assert.Equal("s", Assert.Single(stage.Azure.Asked).Subscription);
        Assert.Contains("az login --tenant old.example", form.MissingText);
        stage.Azure.Unread = [];
        stage.Find<Button>("AddAccountButton").BringIntoView();
        await stage.Settle();
        await stage.Click(stage.Find<Button>("AddAccountButton"));
        await stage.Until(() => form.People.Count == 2 && !form.IsChecking);
        Assert.Equal(["sam", ""], stage.Azure.Asked.Select(a => a.Home));
        await stage.Settle();
        stage.Shoot($"69-two-accounts-{theme}");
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

    [AvaloniaFact]
    public async Task A_large_namespace_opens_at_once_and_fills_in()
    {
        using var stage = await Stage.Welcome();
        var bus = new SlowBus();
        stage.Connector = _ => bus;
        stage.Azure.Answer = _ => Task.FromResult(Shops);
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        await form.ConnectCommand.ExecuteAsync(null);
        form.ConnectCommand.Execute(null);
        await stage.Settle();
        Assert.Equal("Connecting to shop-dev.servicebus.windows.net", form.Activity);
        stage.Shoot("22-connecting");
        bus.Checked.SetResult();
        await stage.Until(() => stage.Shell.IsLoading && bus.Progress is not null);
        Assert.False(stage.Shell.IsConnecting);
        stage.Shoot("23-reading");
        var all = await new SampleBus(TimeProvider.System).ListEntities(null, default);
        bus.Progress!.Report(new Listing([.. all.Where(e => e.Kind != EntityKind.Subscription)], 40, 180));
        await stage.Until(() => stage.Shell.Tree.Rows.Count > 0);
        Assert.Equal("Reading subscriptions, 40 of 180 topics", stage.Shell.Status);
        stage.Shoot("24-filling-in");
        stage.Shell.Tree.Selected = stage.Shell.Tree.Rows.First(r => r.Name == "webhook-out");
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        bus.Listed.SetResult();
        await stage.Until(() => !stage.Shell.IsRefreshing);
        Assert.Equal("webhook-out", stage.Shell.Messages.Title);
        Assert.Contains(stage.Shell.Tree.Rows, r => r.Name == "orders" && r.Dead == 214);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task A_compressed_message_reads_like_any_other(string theme)
    {
        using var stage = await Stage.Sample(theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light);
        stage.Shell.Tree.Selected = stage.Shell.Tree.Rows.First(r => r.Name == "webhook-out");
        await stage.Until(() => stage.Shell.Messages is { Title: "webhook-out", Rows.Count: > 0 });
        Assert.Contains("\"gateway\"", stage.Shell.Inspector.Document.Text);
        Assert.Contains(stage.Shell.Inspector.Facts, f => f.Value.StartsWith("Compressed with gzip"));
        stage.Shoot($"packed-{theme}");
        stage.Shell.SendCopyCommand.Execute(null);
        await stage.Settle();
        Assert.Equal("Valid JSON, goes out compressed like the original", stage.Shell.Compose!.BodyNote);
        stage.Shoot($"packed-copy-{theme}");
    }

    [AvaloniaTheory, InlineData("light", 1440), InlineData("dark", 980)]
    public async Task Messages_that_were_not_delivered_have_their_own_tab(string theme, int width)
    {
        using var stage = await Stage.Sample(theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light);
        stage.Window.Width = width;
        stage.Shell.Tree.Select(new BusEntity(EntityKind.Queue, "pick-and-pack"));
        await stage.Until(() => stage.Shell.Messages is { Title: "pick-and-pack", Rows.Count: 3 });
        Assert.True(stage.Shell.Messages is { IsNotDeliveredTab: true, IsDeadTab: false, CanChange: true });
        stage.Shoot($"not-delivered-{theme}");
        var search = stage.Window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "SearchBox");
        var place = stage.Window.GetVisualDescendants().OfType<Peekbus.Features.Messages.MessagesView>().Single();
        Assert.True(search.TranslatePoint(new Point(search.Bounds.Width, 0), place)!.Value.X <= place.Bounds.Width);
        stage.Shell.PlanResend();
        await stage.Settle();
        var plan = stage.Shell.Plan!;
        Assert.Equal(("label-printing", "where they were going", false), (plan.Target!.Name, plan.Target.Note, plan.HasTargetNote));
        Assert.Equal(["pick-and-pack", "label-printing"], plan.Plan.Steps.Select(s => s.Title));
        stage.Shoot($"not-delivered-review-{theme}");
        plan.Target = plan.Targets.Single(t => t.Name == "refunds");
        await stage.Settle();
        Assert.Equal(("refunds", "Not to label-printing, where they were going"), (stage.Shell.Plan!.Target!.Name, stage.Shell.Plan.TargetNote));
        stage.Shell.Plan.Close();
        stage.Shell.ToggleLockCommand.Execute(null);
        stage.Shell.PlanResend();
        await stage.Shell.Plan!.RunCommand.ExecuteAsync(null);
        await stage.Until(() => stage.Shell.Messages.Rows.Count == 2);
        Assert.Equal("1 message resent", stage.Shell.Plan!.Title);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task A_resend_can_start_with_a_few(string theme)
    {
        using var stage = await Stage.Sample(theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light);
        stage.Shell.Messages.CheckAll(true);
        stage.Shell.PlanResend();
        await stage.Settle();
        stage.Shell.Plan!.StartsWithFew = true;
        await stage.Settle();
        stage.Shoot($"few-1-review-{theme}");
        stage.Shell.PlanResend();
        await stage.Settle();
        var plan = stage.Shell.Plan!;
        Assert.True(plan.StartsWithFew);
        stage.Shell.ToggleLockCommand.Execute(null);
        var run = plan.RunCommand.ExecuteAsync(null);
        await stage.Until(() => plan.IsPaused && plan.FewText.Contains("waiting"));
        await stage.Settle();
        Assert.False(stage.Shell.PausesCounts);
        stage.Shoot($"few-2-waiting-{theme}");
        plan.FewText = "2 of 5 came back as dead letters.";
        plan.FewCameBack = true;
        await stage.Settle();
        stage.Shoot($"few-3-back-{theme}");
        await stage.Click(stage.Find<Button>("ContinueButton"));
        await run;
        Assert.Equal("214 messages resent", plan.Title);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task A_resend_can_go_slowly_and_be_stopped(string theme)
    {
        using var stage = await Stage.Sample(theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light);
        stage.Shell.Messages.CheckAll(true);
        stage.Shell.PlanResend();
        await stage.Settle();
        var box = stage.Find<ComboBox>("SpeedBox");
        box.SelectedItem = stage.Shell.Plan!.Speeds.Single(s => s.PerSecond == 10);
        await stage.Settle();
        stage.Shoot($"speed-{theme}");
        box.IsDropDownOpen = true;
        await stage.Settle();
        stage.Shoot($"speed-open-{theme}");
        box.IsDropDownOpen = false;
        stage.Shell.Plan.Target = stage.Shell.Plan.Targets.Single(t => t.Name == "refunds");
        await stage.Settle();
        var plan = stage.Shell.Plan!;
        Assert.Equal(("refunds", 10), (plan.Target!.Name, plan.PerSecond));
        stage.Shell.ToggleLockCommand.Execute(null);
        var run = plan.RunCommand.ExecuteAsync(null);
        await stage.Until(() => plan.ProgressText.EndsWith("left"));
        stage.Shoot($"speed-running-{theme}");
        Assert.True(plan.IsRunning && !stage.Shell.PausesCounts);
        await stage.Shell.RefreshCounts();
        Assert.InRange(stage.Shell.Messages.Entity!.DeadLetters, 1, 213);
        Assert.Same(plan, stage.Shell.Plan);
        Assert.True(plan.IsRunning);
        plan.StopCommand.Execute(null);
        await run;
        Assert.InRange(plan.DoneCount, 1, 213);
        Assert.Contains("still in dead letters", plan.ResultText);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task Deferred_messages_can_be_fixed_among_active_ones(string theme)
    {
        using var stage = await Stage.Sample(theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light);
        stage.Shell.Tree.Select(new BusEntity(EntityKind.Subscription, "audit", "orders"));
        await stage.Until(() => stage.Shell.Messages is { Title: "audit", Rows.Count: 5 });
        var messages = stage.Shell.Messages;
        Assert.True(messages.Selected!.IsDeferred && stage.Shell.CanFix && stage.Shell.Inspector.IsEditable && !messages.ShowsLiveNote);
        stage.Shoot($"deferred-{theme}");
        messages.Selected = messages.Rows.First(r => !r.IsDeferred);
        await stage.Settle();
        Assert.True(messages.ShowsLiveNote && !stage.Shell.CanFix && !stage.Shell.Inspector.IsEditable);
        stage.Shoot($"deferred-active-{theme}");
        messages.CheckAll(true);
        Assert.False(messages.CanChange);
        messages.CheckAll(false);
        foreach (var row in messages.Rows.Where(r => r.IsDeferred)) row.IsChecked = true;
        Assert.True(messages is { CanChange: true, CanEditTogether: false });
        stage.Shell.PlanDelete();
        await stage.Settle();
        Assert.Contains("An app set these aside", stage.Shell.Plan!.Plan.Caution);
        stage.Shoot($"deferred-review-{theme}");
        stage.Shell.ToggleLockCommand.Execute(null);
        await stage.Shell.Plan.RunCommand.ExecuteAsync(null);
        await stage.Until(() => messages.Rows.Count == 3);
        Assert.DoesNotContain(messages.Rows, r => r.IsDeferred);
    }

    private static IReadOnlyList<BusEntity> LongNames()
    {
        string[] places = ["shop.storefront.contracts.portal.account", "shop.storefront.contracts.events", "shop.storefront.server.features.checkout.payments", "shop.storefront.server.features.catalogue.pricing", "shop.storefront.server.domain.auditing"];
        string[] events = ["accessdeniedevent", "expiredpasswordresetlinkusedevent", "ordercreatedevent", "pricechangedevent", "auditrecordcreatedevent", "userloggedinevent", "paymentcapturedevent"];
        string[] queues = ["audit-writer", "email-sender", "payment-capture", "price-updater", "search-indexer"];
        var topics = places.SelectMany(p => events.Select(e => $"{p}/{e}")).ToList();
        return [
            .. topics.Where(t => !t.Contains("auditing") || t.EndsWith("ordercreatedevent")).Select(t => new BusEntity(EntityKind.Topic, t)),
            new BusEntity(EntityKind.Topic, "shop.storefront.contracts.events/basketabandonedevent"),
            .. topics.Skip(1).Select((t, i) => new BusEntity(EntityKind.Subscription, queues[i % 5], t) { ForwardsTo = queues[i % 5], DeadLetters = i == 9 ? 3 : 0 }),
            .. queues.Select((q, i) => new BusEntity(EntityKind.Queue, q) { DeadLetters = i == 2 ? 128 : i == 0 ? 4 : 0, Active = i }),
            new BusEntity(EntityKind.Queue, "payment-capture_error") { Active = 17 },
        ];
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task Long_names_stay_readable(string theme)
    {
        using var stage = await Stage.Welcome(Theme(theme));
        var bus = new SlowBus { Entities = LongNames() };
        bus.Checked.SetResult();
        bus.Listed.SetResult();
        stage.Connector = _ => bus;
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        form.TypeNameCommand.Execute(null);
        form.Host = "shop-dev";
        await form.ConnectCommand.ExecuteAsync(null);
        await stage.Until(() => stage.Shell.Messages.Title == "payment-capture");
        var tree = stage.Shell.Tree;
        Assert.Equal(["Most dead letters", "payment-capture", "audit-writer", "search-indexer", "Queues"], tree.Rows.Take(5).Select(r => r.Name));
        Assert.Contains(tree.Rows, r => r is { Name: "accessdeniedevent", Context: "contracts.portal.account" });
        Assert.Contains(tree.Rows, r => r is { Name: "basketabandonedevent", HasContext: false });
        stage.Shoot($"25-long-names-{theme}");
        var second = tree.Rows.Last(r => r.Name == "payment-capture" && r.IsEntity);
        tree.Selected = second;
        await stage.Settle();
        Assert.Same(second, tree.Selected);
        tree.Selected = tree.Rows.Last(r => r.Name == "ordercreatedevent");
        await stage.Settle();
        var target = Assert.Single(stage.Shell.Subscriptions);
        stage.Shoot($"26-topic-{theme}");
        await stage.Shell.OpenTargetCommand.ExecuteAsync(target);
        Assert.Equal(target.ForwardsTo, stage.Shell.Messages.Title);
        Assert.Equal(target.ForwardsTo, tree.Selected!.Name);
    }

    private static async Task ClickInMenu(Stage stage, string text)
    {
        var button = stage.Find<Button>("ConnectionButton");
        button.Flyout!.ShowAt(button);
        await stage.Settle();
        var content = (Control)((Flyout)button.Flyout).Content!;
        var item = content.GetVisualDescendants().OfType<Button>().Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text));
        ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(item)).Invoke();
        await stage.Settle();
        Assert.False(button.Flyout.IsOpen);
    }

    [AvaloniaFact]
    public async Task Every_item_in_the_namespace_menu_works()
    {
        using var stage = await Stage.Welcome();
        foreach (var name in new[] { "shop-dev", "shop-prod" })
        {
            if (!stage.Shell.IsConnecting) await ClickInMenu(stage, "Add a connection");
            var form = stage.Shell.Connect!;
            form.UseSignInCommand.Execute(null);
            form.TypeNameCommand.Execute(null);
            form.Host = name;
            await form.ConnectCommand.ExecuteAsync(null);
            await stage.Until(() => stage.Shell.ConnectionName == name && stage.Shell.Messages.Rows.Count > 0);
        }
        await ClickInMenu(stage, "shop-dev");
        await stage.Until(() => stage.Shell.ConnectionName == "shop-dev");
        await ClickInMenu(stage, "Forget this connection");
        Assert.True(stage.Shell.IsAsking);
        stage.Shell.AcceptQuestionCommand.Execute(null);
        await stage.Until(() => stage.Shell.ConnectionName == "shop-prod");
        Assert.Equal("shop-prod", Assert.Single(stage.Shell.Connections).Name);
    }

    private static async Task<Stage> Connected(SlowBus bus, string theme)
    {
        var stage = await Stage.Welcome(Theme(theme));
        bus.Checked.SetResult();
        bus.Listed.SetResult();
        stage.Connector = _ => bus;
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        form.TypeNameCommand.Execute(null);
        form.Host = "shop-dev";
        await form.ConnectCommand.ExecuteAsync(null);
        await stage.Until(() => stage.Shell.Messages.Title.Length > 0);
        return stage;
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task The_list_can_be_sorted_and_remembers_it(string theme)
    {
        using var stage = await Connected(new SlowBus { Entities = LongNames() }, theme);
        var tree = stage.Shell.Tree;
        var button = stage.Find<Button>("SortButton");
        button.Flyout!.ShowAt(button);
        await stage.Settle();
        var items = ((MenuFlyout)button.Flyout).Items.OfType<MenuItem>().ToList();
        Assert.Equal([true, false, false], items.Select(i => i.IsChecked));
        stage.Shoot($"27-sort-menu-{theme}");
        await stage.Click(items[1]);
        Assert.False(button.Flyout.IsOpen);
        Assert.Equal(["Queues", "payment-capture", "audit-writer", "email-sender"], tree.Rows.Take(4).Select(r => r.Name));
        button.Flyout.ShowAt(button);
        await stage.Settle();
        await stage.Click(items[2]);
        Assert.Equal(["Queues", "payment-capture_error", "search-indexer"], tree.Rows.Take(3).Select(r => r.Name));
        Assert.Equal("17", tree.Rows[1].ActiveText);
        Assert.True(tree.SortsByActive);
        await stage.Settle();
        var list = stage.Find<ListBox>("List");
        Assert.Equal(0, list.Scroll!.Offset.Y);
        Assert.Equal(0, list.ContainerFromIndex(0)!.Bounds.Y);
        stage.Shoot($"28-sorted-by-active-{theme}");
        list.ContainerFromItem(tree.Selected!)!.Focus();
        for (var i = 0; i < 25; i++) await stage.Press(Key.Down);
        Assert.True(list.Scroll.Offset.Y > 0);
        Assert.True(list.ContainerFromItem(tree.Selected!)!.IsKeyboardFocusWithin);
        var last = tree.Rows[^1];
        await stage.Shell.OpenEntityCommand.ExecuteAsync(last.Entity);
        await stage.Settle();
        Assert.NotNull(list.ContainerFromItem(tree.Selected!));
        Assert.True(list.Scroll.Offset.Y > 0);
        Assert.Equal(Peekbus.Features.Entities.EntitySort.Active, stage.NewTree().Sort);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task A_large_queue_is_usable_while_the_rest_loads(string theme)
    {
        var rest = new TaskCompletionSource();
        var bus = new SlowBus { Entities = [new BusEntity(EntityKind.Queue, "payment-capture") { DeadLetters = 8_000 }], Dead = 8_000, Rest = rest };
        using var stage = await Connected(bus, theme);
        await stage.Until(() => stage.Shell.Messages.Rows.Count >= 50);
        Assert.Equal("order-8000", stage.Shell.Messages.Rows[0].Id);
        Assert.InRange(stage.Shell.Messages.Rows.Count, 50, 100);
        stage.Shoot($"29-loading-the-rest-{theme}");
        var table = stage.Find<ListBox>("Table");
        stage.Shell.Messages.Selected = stage.Shell.Messages.Rows[30];
        await stage.Settle();
        var offset = table.Scroll!.Offset;
        Assert.True(offset.Y > 0);
        rest.SetResult();
        await stage.Until(() => !stage.Shell.Messages.IsLoading);
        Assert.Equal(8_000, stage.Shell.Messages.Rows.Count);
        Assert.Equal(offset, table.Scroll.Offset);
        Assert.Equal("order-7970", stage.Shell.Messages.Selected!.Id);
        stage.Shoot($"30-all-loaded-{theme}");
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task About_opens_from_the_icon_in_the_top_bar(string theme)
    {
        using var stage = await Stage.Sample(Theme(theme));
        await stage.Click(stage.Find<Button>("AboutButton"));
        await stage.Settle();
        var button = stage.Find<Button>("AboutButton");
        Assert.True(button.Flyout!.IsOpen);
        Assert.StartsWith("Version 0.", ((Peekbus.Features.About.AboutView)((Flyout)button.Flyout).Content!).GetVisualDescendants().OfType<SelectableTextBlock>().Single().Text);
        stage.Shoot($"31-about-{theme}");
        await stage.Press(Key.Escape);
        Assert.False(button.Flyout.IsOpen);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task Ai_apps_need_permission_for_each_namespace(string theme)
    {
        using var stage = await Stage.Welcome(Theme(theme));
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        form.TypeNameCommand.Execute(null);
        form.Host = "shop-prod";
        await form.ConnectCommand.ExecuteAsync(null);
        await stage.Until(() => stage.Shell.ConnectionName == "shop-prod" && stage.Shell.Messages.Rows.Count > 0);
        Assert.False(stage.Shell.Connection!.AiMayRead);
        await ClickInMenu(stage, "AI apps");
        await stage.Settle();
        stage.Shoot($"32-ai-apps-{theme}");
        var apps = stage.Window.GetVisualDescendants().OfType<RadioButton>().ToList();
        Assert.Equal("Claude Code", ((AiApp)apps.Single(a => a.IsChecked == true).DataContext!).Name);
        await stage.Click(apps.Single(a => ((AiApp)a.DataContext!).Name == "VS Code"));
        Assert.Contains("\"stdio\"", (string)stage.Find<Button>("CopySetup").Tag!);
        stage.Shoot($"65-ai-apps-vscode-{theme}");
        await stage.Click(stage.Find<CheckBox>("Allow"));
        Assert.True(Assert.Single(stage.Shell.Connections).AiMayRead);
        await stage.Click(stage.Find<CheckBox>("Allow"));
        Assert.False(Assert.Single(stage.Shell.Connections).AiMayRead);
        await stage.Press(Key.Escape);
        Assert.True(stage.Shell.IsWorking);
        Assert.NotEmpty(stage.Shell.Messages.Rows);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task Ask_explains_how_to_get_a_model(string theme)
    {
        using var stage = await Stage.Sample(Theme(theme));
        await stage.Click(stage.Find<Button>("AskAiButton"));
        await stage.Until(() => stage.Shell.Ask is { IsLooking: false });
        Assert.True(stage.Shell.Ask!.IsSettingUp);
        stage.Shoot($"33-ask-setup-{theme}");
        stage.Shell.Ask.Cloud.Key = "sk-test";
        await stage.Click(stage.Find<Button>("SaveKey"));
        await stage.Until(() => stage.Shell.Ask.NeedsPermission);
        Assert.Empty(stage.Shell.Ask.Cloud.Key);
        stage.Shoot($"34-ask-permission-{theme}");
        Assert.Empty(stage.Ai.Sent);
    }

    [AvaloniaTheory, InlineData("light", 1440), InlineData("dark", 1440), InlineData("light", 980)]
    public async Task Any_cloud_service_can_be_set_up(string theme, int width)
    {
        using var stage = await Stage.Sample(Theme(theme), width: width);
        stage.Ai.Services[AiProvider.Claude] = new AiService(AiProvider.Claude, "", []);
        await stage.Click(stage.Find<Button>("AskAiButton"));
        await stage.Until(() => stage.Shell.Ask is { IsLooking: false });
        var ask = stage.Shell.Ask!;
        ask.ToggleSetupCommand.Execute(null);
        var cloud = ask.Cloud;
        CloudChoice Choice(AiProvider provider) => cloud.Choices.Single(c => c.Service.Provider == provider);
        Assert.Equal((AiProvider.Claude, true), (cloud.Service.Provider, cloud.IsSaved));
        Assert.True(ask.ShowsPermission);
        await stage.Settle();
        stage.Shoot($"60-cloud-saved-{theme}-{width}");
        await stage.Click(stage.Window.GetVisualDescendants().OfType<RadioButton>().Single(r => r.DataContext == Choice(AiProvider.Gemini)));
        Assert.Equal((true, false), (cloud.IsMissing, ask.ShowsPermission));
        stage.Shoot($"61-cloud-gemini-{theme}-{width}");
        Choice(AiProvider.AzureOpenAi).IsChosen = true;
        Assert.Single(cloud.Choices, c => c.IsChosen);
        cloud.Key = "k";
        Assert.False(cloud.SaveKeyCommand.CanExecute(null));
        (cloud.Address, cloud.ModelNames) = ("http://my-resource.openai.azure.com", "shop-gpt");
        await stage.Settle();
        await stage.Click(stage.Find<Button>("SaveKey"));
        Assert.NotEmpty(cloud.AddressProblem);
        Assert.False(stage.Ai.Services.ContainsKey(AiProvider.AzureOpenAi));
        stage.Shoot($"62-cloud-azure-{theme}-{width}");
        Choice(AiProvider.Other).IsChosen = true;
        Assert.Equal(("", "", ""), (cloud.Key, cloud.Address, cloud.AddressProblem));
        (cloud.Key, cloud.Address, cloud.ModelNames) = ("k", "https://openrouter.ai/api/v1", "large, small");
        stage.Ai.Refusal = "openrouter.ai didn’t accept this key. Check it, then save it again.";
        await stage.Settle();
        await stage.Click(stage.Find<Button>("SaveKey"));
        await stage.Until(() => cloud.KeyProblem.Length > 0);
        Assert.Equal("k", cloud.Key);
        stage.Shoot($"63-cloud-refused-{theme}-{width}");
        stage.Ai.Refusal = "";
        await stage.Click(stage.Find<Button>("SaveKey"));
        await stage.Until(() => ask.Model?.Provider == AiProvider.Other);
        Assert.Equal((true, false), (cloud.IsSaved, ask.HasPermission));
        Assert.Equal(["large", "small"], stage.Ai.Services[AiProvider.Other].Models);
        await stage.Settle();
        stage.Shoot($"64-cloud-other-{theme}-{width}");
        ask.Chosen = ask.Found.Single(m => m.Provider == AiProvider.Claude);
        Assert.Equal((AiProvider.Claude, true), (cloud.Service.Provider, ask.ShowsPermission));
        ask.Chosen = ask.Found.Single(m => m.Provider == AiProvider.Other);
        await stage.Settle();
        await stage.Click(stage.Find<Button>("ForgetKey"));
        await stage.Until(() => ask.Model?.Provider == AiProvider.Claude);
        Assert.True(cloud.IsMissing);
        Assert.Empty(stage.Ai.Sent);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task A_question_in_the_command_bar_is_answered_with_its_lookups(string theme)
    {
        using var stage = await Stage.Sample(Theme(theme));
        stage.Ai.Models.Add(FakeAi.Local);
        stage.Ai.Models.Add(FakeAi.Claude);
        await stage.Press(Key.K, Stage.Command);
        await stage.Type("why is billing failing?");
        stage.Shoot($"35-ask-suggested-{theme}");
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Ask is { Exchanges.Count: 1, IsWorking: false });
        var exchange = Assert.Single(stage.Shell.Ask!.Exchanges);
        Assert.Equal("why is billing failing?", exchange.Question);
        Assert.Equal(2, exchange.Lookups.Count);
        Assert.All(exchange.Lookups, l => Assert.False(l.HasFailed));
        Assert.True(stage.Find<TextBox>("QuestionBox").IsFocused);
        stage.Shoot($"36-ask-answer-{theme}");
        var models = stage.Find<ComboBox>("Models");
        models.IsDropDownOpen = true;
        await stage.Settle();
        stage.Shoot($"41-ask-models-{theme}");
        models.IsDropDownOpen = false;
        await stage.Settle();
        exchange.Lookups[1].ToggleCommand.Execute(null);
        await stage.Settle();
        stage.Shoot($"37-ask-sent-{theme}");
        var results = Assert.IsType<Turn.LookedUp>(stage.Ai.Sent[^1][^1]).Results;
        Assert.Equal(results[1].Answer.Text, exchange.Lookups[1].Answer!.Text);
        stage.Shell.Ask.OpenLookupCommand.Execute(exchange.Lookups[1]);
        await stage.Until(() => stage.Shell.IsReadingEntity && stage.Shell.Messages.Entity?.Key == "orders/billing");
        await stage.Click(stage.Find<Button>("AskAiButton"));
        await stage.Settle();
        Assert.Same(exchange, Assert.Single(stage.Shell.Ask!.Exchanges));
    }

    [AvaloniaFact]
    public async Task Nothing_goes_to_a_cloud_model_without_permission()
    {
        using var stage = await Stage.Sample();
        stage.Ai.Models.Add(FakeAi.Claude);
        await stage.Press(Key.K, Stage.Command);
        await stage.Type("why is billing failing?");
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Ask is { NeedsPermission: true });
        Assert.Empty(stage.Ai.Sent);
        await stage.Click(stage.Find<Button>("AllowButton"));
        await stage.Until(() => stage.Find<TextBox>("QuestionBox").IsFocused);
        Assert.Empty(stage.Ai.Sent);
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Ask is { Exchanges.Count: 1, IsWorking: false });
        Assert.NotEmpty(stage.Ai.Sent);
        stage.Shell.Ask!.WantsSetup = true;
        await stage.Settle();
        stage.Shoot("38-ask-settings");
        await stage.Click(stage.Find<CheckBox>("Permission"));
        Assert.False(stage.Shell.Ask.HasPermission);
    }

    [AvaloniaFact]
    public async Task Escape_stops_the_answer_then_leaves()
    {
        using var stage = await Stage.Sample(width: 980);
        stage.Ai.Models.Add(FakeAi.Local);
        stage.Ai.Hold = new TaskCompletionSource();
        await stage.Click(stage.Find<Button>("AskAiButton"));
        await stage.Until(() => stage.Shell.Ask is { IsEmpty: true });
        stage.Shoot("39-ask-empty-narrow");
        var asking = stage.Shell.Ask!.AskNow("Which queues need attention first?");
        await stage.Until(() => stage.Shell.Ask.IsWorking);
        stage.Shoot("40-ask-working-narrow");
        await stage.Press(Key.Escape);
        await stage.Until(() => !stage.Shell.Ask.IsWorking);
        await asking;
        Assert.Equal("Stopped.", stage.Shell.Ask.Exchanges[0].Problem);
        stage.Ai.Hold = null;
        await stage.Shell.Ask.AskNow("Again?");
        Assert.Single(stage.Ai.Sent[1].OfType<Turn.Asked>());
        await stage.Press(Key.Escape);
        Assert.True(stage.Shell.IsReadingEntity);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task The_flow_map_follows_a_path_and_opens_it(string theme)
    {
        using var stage = await Stage.Sample(Theme(theme));
        await stage.Click(stage.Find<Button>("FlowButton"));
        await stage.Until(() => stage.Shell.IsMapping);
        await stage.Settle();
        stage.Shoot($"42-flow-{theme}");
        var map = stage.Shell.Flow!;
        map.Selected = map.Plan.Nodes.Single(n => n.Label == "webhook-out");
        await stage.Settle();
        stage.Shoot($"43-flow-path-{theme}");
        await stage.Press(Key.Left);
        Assert.Equal(FlowColumn.Subscriptions, map.Selected.Column);
        await stage.Press(Key.Left);
        Assert.Equal(FlowColumn.Topics, map.Selected.Column);
        map.Selected = map.Plan.Nodes.Single(n => n.Label == "billing");
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.IsReadingEntity && stage.Shell.Messages.Entity?.Key == "orders/billing" && stage.Shell.Messages.Shelf == Shelf.DeadLetters);
    }

    [AvaloniaFact]
    public async Task A_trace_shows_where_an_order_is_waiting()
    {
        using var stage = await Stage.Sample();
        var body = stage.Shell.Messages.Rows[0].Message.Text;
        var order = System.Text.RegularExpressions.Regex.Match(body, "ORD-[0-9]+").Value;
        await stage.Click(stage.Find<Button>("FlowButton"));
        await stage.Until(() => stage.Shell.IsMapping);
        var map = stage.Shell.Flow!;
        map.TraceText = order;
        await stage.Click(stage.Find<Button>("TraceButton"));
        await stage.Until(() => map is { IsTracing: false, HasTrace: true });
        Assert.Contains("orders/billing", map.Traced!.Keys);
        stage.Shoot("44-flow-trace");
        map.OpenSelected();
        await stage.Until(() => stage.Shell.IsReadingEntity && stage.Shell.Messages.Search == order && stage.Shell.Messages is { IsLoading: false, Rows.Count: > 0 });
        Assert.All(stage.Shell.Messages.Rows, r => Assert.Contains(order, r.Message.Text));
    }

    [AvaloniaFact]
    public async Task The_flow_map_works_in_a_narrow_window_and_escape_steps_back()
    {
        using var stage = await Stage.Sample(width: 980);
        await stage.Click(stage.Find<Button>("FlowButton"));
        await stage.Until(() => stage.Shell.IsMapping);
        await stage.Press(Key.Down);
        Assert.NotNull(stage.Shell.Flow!.Selected);
        stage.Shoot("45-flow-narrow");
        await stage.Press(Key.Escape);
        Assert.Null(stage.Shell.Flow!.Selected);
        stage.Shell.Flow.Filter = "no such thing";
        await stage.Settle();
        Assert.True(stage.Shell.Flow.IsEmpty);
        await stage.Press(Key.Escape);
        Assert.True(stage.Shell.IsReadingEntity);
    }

    [AvaloniaFact]
    public async Task A_huge_flow_map_draws_within_a_frame_or_two()
    {
        var many = Enumerable.Range(0, 1_000).SelectMany(t => Enumerable.Range(0, 6).Select(i => new BusEntity(EntityKind.Subscription, $"handler-{i}", $"shop.contracts.events/order-changed-{t}") { ForwardsTo = i % 2 == 0 ? $"shop.queue-{t * 7 % 600}" : "", DeadLetters = i * (t % 3) })
            .Prepend(new BusEntity(EntityKind.Topic, $"shop.contracts.events/order-changed-{t}"))).Concat(Enumerable.Range(0, 900).Select(q => new BusEntity(EntityKind.Queue, $"shop.queue-{q}"))).ToArray();
        using var stage = await Stage.Sample();
        await stage.Click(stage.Find<Button>("FlowButton"));
        await stage.Until(() => stage.Shell.IsMapping);
        stage.Shell.Flow!.Show(many);
        await stage.Settle();
        stage.Shoot("46-flow-huge");
        var scroller = stage.Find<FlowMapCanvas>("Map").FindAncestorOfType<ScrollViewer>()!;
        var samples = new List<double>();
        for (var i = 1; i <= 15; i++)
        {
            scroller.Offset = new Avalonia.Vector(0, i * 9_000);
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            samples.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        TestContext.Current.TestOutputHelper!.WriteLine($"frames: {string.Join(" ", samples.Order().Select(t => t.ToString("F1")))}");
        Assert.True(samples.Order().ElementAt(7) < 33, $"median {samples.Order().ElementAt(7):F1} ms");
    }

    [AvaloniaTheory, InlineData("light", 1440), InlineData("dark", 1440), InlineData("light", 980)]
    public async Task The_bottom_bar_says_when_reading_is_slowed(string theme, int width)
    {
        var bus = new SlowBus { Entities = [new BusEntity(EntityKind.Queue, "payment-capture") { DeadLetters = 8_000 }], Rest = new TaskCompletionSource(), Dead = 8_000 };
        using var stage = await Connected(bus, theme);
        stage.Window.Width = width;
        await stage.Until(() => stage.Shell.Messages.IsLoadingRest);
        var note = stage.Find<TextBlock>("SlowedNote");
        stage.Shell.CheckPace();
        await stage.Settle();
        Assert.False(note.IsEffectivelyVisible);
        bus.Slowed = _ => true;
        stage.Shell.CheckPace();
        await stage.Settle();
        Assert.True(note.IsEffectivelyVisible);
        stage.Shoot($"47-slowed-{theme}-{width}");
        bus.Slowed = countsToo => countsToo;
        stage.Shell.CheckPace();
        await stage.Settle();
        Assert.False(note.IsEffectivelyVisible);
        bus.Rest!.SetResult();
    }

    [AvaloniaFact]
    public async Task The_first_look_at_a_namespace_says_when_it_is_slowed()
    {
        using var stage = await Stage.Welcome();
        var bus = new SlowBus { Slowed = countsToo => countsToo };
        bus.Checked.SetResult();
        stage.Connector = _ => bus;
        var form = stage.Shell.Connect!;
        form.UseSignInCommand.Execute(null);
        form.TypeNameCommand.Execute(null);
        form.Host = "shop-dev";
        form.ConnectCommand.Execute(null);
        await stage.Until(() => stage.Shell.IsLoading && bus.Progress is not null);
        bus.Progress!.Report(new Listing([], 40, 180));
        stage.Shell.CheckPace();
        await stage.Settle();
        Assert.True(stage.Find<TextBlock>("SlowedNote").IsEffectivelyVisible);
        stage.Shoot("48-slowed-first-look");
        bus.Listed.SetResult();
        await stage.Until(() => !stage.Shell.IsRefreshing);
        stage.Shell.CheckPace();
        Assert.False(stage.Shell.IsSlowed);
    }

    [AvaloniaTheory, InlineData("light"), InlineData("dark")]
    public async Task A_new_message_repeats_at_an_interval_and_can_be_cancelled(string theme)
    {
        using var stage = await Stage.Sample(Theme(theme));
        await stage.Click(stage.Find<Button>("NewMessageButton"));
        var draft = stage.Shell.Compose!;
        Assert.Equal(("orders", EntityKind.Topic), (draft.Target.Name, draft.Target.Kind));
        Assert.True(stage.Find<TextBox>("SubjectBox").IsFocused);
        stage.Shoot($"49-new-message-{theme}");
        await stage.Type("OrderPlaced");
        draft.Document.Text = "{\n  \"orderId\": \"ORD-81007\",\n  \"total\": 24.50\n}";
        draft.AddPropertyCommand.Execute(null);
        (draft.Properties[0].Name, draft.Properties[0].Text) = ("Source", "manual");
        draft.AddPropertyCommand.Execute(null);
        (draft.Properties[1].Name, draft.Properties[1].Text, draft.Properties[1].KindIndex) = ("Attempt", "one", 1);
        await stage.Click(stage.Find<CheckBox>("RepeatBox"));
        Assert.Equal("Schedule 10 messages", draft.Title);
        Assert.False(draft.RunCommand.CanExecute(null));
        stage.Shoot($"50-repeat-error-{theme}");
        draft.Properties[1].Text = "1";
        await stage.Click(stage.Find<RadioButton>("LaterChoice"));
        Assert.False(draft.RunCommand.CanExecute(null));
        Assert.Equal("Schedule 10 messages", draft.Title);
        stage.Shoot($"51-later-{theme}");
        draft.When = "tomorrow 09:00";
        await stage.Settle();
        Assert.Equal(6, draft.Departures.Count);
        Assert.Equal(("10", "09:45", "Tomorrow"), (draft.Departures[^1].Number, draft.Departures[^1].Time, draft.Departures[^1].Day));
        stage.Shoot($"52-timetable-{theme}");
        await stage.Press(Key.Enter, Stage.Command);
        Assert.True(stage.Shell.IsUnlocked);
        Assert.False(draft.IsDone);
        await Task.Delay(450, TestContext.Current.CancellationToken);
        await stage.Press(Key.Enter, Stage.Command);
        await stage.Until(() => draft.IsDone);
        Assert.Equal("10 messages scheduled", draft.Title);
        Assert.False(draft.IsDirty);
        Assert.Equal("10 messages still to go", Assert.Single(draft.Pending).Title);
        stage.Shoot($"53-scheduled-{theme}");
        await stage.Press(Key.Enter, Stage.Command);
        Assert.Single(draft.Pending);
        await draft.CancelRunCommand.ExecuteAsync(draft.Pending[0]);
        Assert.Single(draft.Pending);
        Assert.StartsWith("Cancel 10 scheduled messages?", stage.Shell.Question!.Text);
        stage.Shoot($"53-cancel-scheduled-{theme}");
        stage.Shell.AcceptQuestionCommand.Execute(null);
        await stage.Until(() => draft.Pending.Count == 0);
        Assert.Empty(draft.Pending);
    }

    [AvaloniaFact]
    public async Task A_copy_starts_from_the_message_and_leaves_it_in_place()
    {
        using var stage = await Stage.Sample();
        var (before, active) = (stage.Shell.Messages.Entity!.DeadLetters, stage.Shell.Messages.Entity.Active);
        var source = stage.Shell.Inspector.Message!;
        await stage.Click(stage.Find<Button>("SendCopyButton"));
        var draft = stage.Shell.Compose!;
        Assert.Equal((source.Subject, source.SessionId, source.CorrelationId, ""), (draft.Subject, draft.SessionId, draft.CorrelationId, draft.MessageId));
        Assert.Equal(source.Properties.Count, draft.Properties.Count);
        Assert.False(draft.IsDirty);
        stage.Shoot("54-copy");
        stage.Shell.ToggleLockCommand.Execute(null);
        await draft.RunCommand.ExecuteAsync(null);
        await stage.Settle();
        Assert.Equal("1 message sent", draft.Title);
        await stage.Until(() => !stage.Shell.IsRefreshing && stage.Shell.Messages.Entity!.Active == active + 1);
        Assert.Same(draft, stage.Shell.Compose);
        stage.Shoot("55-sent");
        await stage.Press(Key.Escape);
        Assert.False(stage.Shell.IsComposing);
        Assert.Equal(before, stage.Shell.Messages.Entity!.DeadLetters);
    }

    [AvaloniaFact]
    public async Task A_draft_survives_looking_around_and_guards_the_exit()
    {
        using var stage = await Stage.Sample(width: 980, height: 560);
        await stage.Press(Key.N, Stage.Command);
        await stage.Type("OrderPlaced");
        stage.Shoot("56-new-message-narrow");
        await stage.Press(Key.Escape);
        Assert.False(stage.Shell.IsComposing);
        Assert.False(stage.Shell.MayLeave("Quit anyway", () => { }));
        Assert.Contains("1 unsent message", stage.Shell.Question!.Text);
        stage.Shell.DismissQuestionCommand.Execute(null);
        stage.Shell.SendCopyCommand.Execute(null);
        Assert.Contains("already writing", stage.Shell.Question!.Text);
        stage.Shell.DismissQuestionCommand.Execute(null);
        await stage.Press(Key.N, Stage.Command);
        Assert.Equal("OrderPlaced", stage.Shell.Compose!.Subject);
        stage.Shell.Compose.StartOverCommand.Execute(null);
        Assert.True(stage.Shell.MayLeave("Quit anyway", () => { }));
    }

    [AvaloniaFact]
    public async Task Scheduled_messages_are_marked_in_their_queue()
    {
        using var stage = await Stage.Sample();
        await stage.Press(Key.K, Stage.Command);
        await stage.Type("send to refunds");
        stage.Shoot("57-send-command");
        await stage.Press(Key.Enter);
        var draft = stage.Shell.Compose!;
        Assert.Equal("refunds", draft.Target.Name);
        draft.Document.Text = "{ \"refund\": 12 ";
        Assert.True(draft.IsBroken);
        draft.Document.Text = "{ \"refund\": 12 }";
        draft.Repeats = true;
        draft.CountText = "3";
        stage.Shell.ToggleLockCommand.Execute(null);
        await draft.RunCommand.ExecuteAsync(null);
        Assert.Equal("3 messages sent and scheduled", draft.Title);
        stage.Shoot("58-sent-and-scheduled");
        stage.Shell.OpenEntityCommand.Execute(draft.Target);
        await stage.Until(() => stage.Shell.Messages.Rows.Count == 3);
        Assert.Equal(2, stage.Shell.Messages.Rows.Count(r => r.IsScheduled));
        stage.Shoot("59-scheduled-rows");
    }
}

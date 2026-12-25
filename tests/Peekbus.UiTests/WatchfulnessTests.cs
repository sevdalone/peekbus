using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.About;
using Peekbus.Features.Alerts;
using Peekbus.Features.Bus;
using Peekbus.Features.Compose;
using Peekbus.Features.Connections;
using Peekbus.Features.Projects;
using Peekbus.Features.Shell;

namespace Peekbus.UiTests;

public sealed class WatchfulnessTests : IDisposable
{
    private readonly string _project = Directory.CreateTempSubdirectory("peekbus-code").FullName;

    private string Project()
    {
        var root = Path.Combine(_project, "shop");
        void Put(string name, string text)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        Put("src/Orders.Api/appsettings.Development.json", """{"ServiceBus":"Endpoint=sb://shop-dev.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=c2hvcC1rZXk="}""");
        Put("src/Billing.Worker/appsettings.Development.json", """{"ServiceBus":"Endpoint=sb://shop-dev.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=c2hvcC1rZXk="}""");
        Put("deploy/values.yaml", "bus: shop-prod.servicebus.windows.net");
        Put("compose.yaml", "RABBIT: amqp://warehouse:hunter2@rabbit.shop.example:5700/stock");
        return root;
    }

    private static async Task<Stage> Shop(IBus? bus = null, ThemeVariant? theme = null, int width = 1440, int height = 900)
    {
        var stage = await Stage.Welcome(theme, width, height);
        stage.Secrets.Remembers = true;
        if (bus is not null) stage.Connector = _ => bus;
        stage.Store.Keep(stage.Store.FromMicrosoftSignIn("shop-prod"));
        stage.Store.Keep(stage.Store.FromMicrosoftSignIn("shop-dev"));
        await stage.Shell.Start();
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        return stage;
    }

    [AvaloniaTheory, InlineData("light", 1440, 900), InlineData("dark", 1440, 900), InlineData("narrow", 980, 560)]
    public async Task AProjectFolderListsItsConnections(string name, int width, int height)
    {
        using var stage = await Stage.Welcome(name == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, width, height);
        stage.Store.Keep(stage.Store.FromMicrosoftSignIn("shop-prod"));
        var form = stage.Shell.Connect!;
        stage.Shell.Connect!.UseProjectCommand.Execute(null);
        await stage.Settle();
        stage.Shoot($"project-{name}-start");
        await form.ScanCommand.ExecuteAsync(Project());
        await stage.Settle();
        stage.Shoot($"project-{name}");
        Assert.Equal(["rabbit.shop.example stock", "shop-dev", "shop-prod"], form.Findings.Select(f => f.Name));
        Assert.Equal([false, false, true], form.Findings.Select(f => f.IsSaved));
        Assert.Equal("Found in 4 settings files of shop", form.ScanText);
        Assert.DoesNotContain(stage.Window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("hunter2") == true);
    }

    [AvaloniaFact]
    public async Task AFoundConnectionStringConnects()
    {
        using var stage = await Stage.Welcome();
        var form = stage.Shell.Connect!;
        stage.Shell.Connect!.UseProjectCommand.Execute(null);
        await stage.Settle();
        await form.ScanCommand.ExecuteAsync(Project());
        form.Picked = form.Findings.Single(f => f.Kind == FindingKind.ServiceBusString);
        await stage.Settle();
        Assert.Equal("Connect", form.ConnectLabel);
        await stage.Click(stage.Find<Button>("ConnectButton"));
        await stage.Until(() => stage.Shell.IsConnected);
        Assert.Equal("shop-dev", stage.Shell.ConnectionName);
    }

    [AvaloniaFact]
    public async Task AFoundRabbitServerFillsInTheForm()
    {
        using var stage = await Stage.Welcome();
        var form = stage.Shell.Connect!;
        stage.Shell.Connect!.UseProjectCommand.Execute(null);
        await stage.Settle();
        await form.ScanCommand.ExecuteAsync(Project());
        await stage.Settle();
        Assert.Equal("Continue", form.ConnectLabel);
        await stage.Click(stage.Find<Button>("ConnectButton"));
        Assert.True(form.UsesRabbit);
        Assert.Equal(("http://rabbit.shop.example:15672", "warehouse", "hunter2", "stock", "amqp://rabbit.shop.example:5700"),
            (form.RabbitAddress, form.RabbitUser, form.RabbitPassword, form.VirtualHost, form.MessagesAddress));
        Assert.True(form.SendsPasswordInClear);
        stage.Shoot("project-filled");
        stage.Shell.Connect!.UseProjectCommand.Execute(null);
        await stage.Settle();
        Assert.Equal("", form.Filled);
        Assert.Equal(3, form.Findings.Count);
    }

    [AvaloniaFact]
    public async Task AFoundNamespaceWithoutAKeyGoesToSignIn()
    {
        using var stage = await Stage.Welcome();
        var form = stage.Shell.Connect!;
        stage.Shell.Connect!.UseProjectCommand.Execute(null);
        await stage.Settle();
        await form.ScanCommand.ExecuteAsync(Project());
        form.Picked = form.Findings.Single(f => f.Kind == FindingKind.ServiceBusName);
        await form.ConnectCommand.ExecuteAsync(null);
        await stage.Settle();
        Assert.True(form.IsNaming);
        Assert.Equal("shop-prod.servicebus.windows.net", form.Host);
        stage.Shoot("project-signin");
    }

    [AvaloniaFact]
    public async Task AFolderWithoutAddressesSaysSo()
    {
        using var stage = await Stage.Welcome();
        stage.Shell.Connect!.UseProjectCommand.Execute(null);
        await stage.Settle();
        await stage.Shell.Connect!.ScanCommand.ExecuteAsync(_project);
        await stage.Settle();
        Assert.Contains("no settings files", stage.Shell.Connect.ScanText);
        Assert.True(stage.Find<Button>("FolderButton").IsVisible);
        stage.Shoot("project-empty");
    }

    [AvaloniaTheory, InlineData("light", 1440, 900), InlineData("dark", 1440, 900), InlineData("narrow", 980, 560)]
    public async Task ProductionIsMarkedBeforeAPurgeAndASend(string name, int width, int height)
    {
        using var stage = await Shop(null, name == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, width, height);
        await stage.Shell.UseCommand.ExecuteAsync(stage.Store.Load().Single(c => c.Name == "shop-prod"));
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        Border[] Marks() => [.. stage.Window.GetVisualDescendants().OfType<Border>().Where(b => b is { Name: "ProductionMark", IsEffectivelyVisible: true })];
        Assert.Empty(Marks());
        stage.Shell.PlanDelete();
        stage.Shell.ToggleProductionCommand.Execute(null);
        await stage.Settle();
        Assert.True(stage.Store.Load().Single(c => c.Name == "shop-prod").IsProduction);
        Assert.Equal(2, Marks().Length);
        stage.Shell.ToggleLockCommand.Execute(null);
        await stage.Settle();
        stage.Shoot($"production-{name}");
        stage.Shell.Plan!.Close();
        stage.Shell.NewMessage();
        await stage.Settle();
        Assert.Equal(2, Marks().Length);
        stage.Shoot($"production-{name}-send");
    }

    [AvaloniaFact]
    public async Task ALongNameLeavesRoomForTheMark()
    {
        using var stage = await Stage.Welcome(null, 980, 560);
        stage.Store.Keep(stage.Store.FromMicrosoftSignIn("shop-warehouse-and-orders-production-westeurope-01"));
        stage.Store.Change(stage.Store.Load()[0].Id, c => c with { IsProduction = true });
        await stage.Shell.Start();
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        var mark = stage.Window.GetVisualDescendants().OfType<Border>().First(b => b is { Name: "ProductionMark", IsEffectivelyVisible: true });
        var box = stage.Find<TextBox>("CommandBox");
        Assert.True(mark.TranslatePoint(new(mark.Bounds.Width, 0), stage.Window)!.Value.X < box.TranslatePoint(default, stage.Window)!.Value.X);
        await stage.Click(stage.Find<Button>("ConnectionButton"));
        stage.Shoot("production-long-name");
    }

    [AvaloniaTheory, InlineData("light", 1440, 900), InlineData("dark", 1440, 900), InlineData("narrow", 980, 560)]
    public async Task NewDeadLettersRaiseANote(string name, int width, int height)
    {
        var bus = new GrowingBus();
        using var stage = await Shop(bus, name == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, width, height);
        var alerts = new List<DeadLetterAlert>();
        stage.Shell.Alerted += alerts.Add;
        await stage.Shell.RefreshCounts();
        Assert.False(stage.Shell.IsAlerting);
        bus.Added = 42;
        await stage.Shell.RefreshCounts();
        await stage.Settle();
        Assert.Single(alerts);
        Assert.True(stage.Shell.IsAlerting);
        stage.Shoot($"alert-{name}");
        await stage.Click(stage.Find<Button>("OpenAlert"));
        Assert.False(stage.Shell.IsAlerting);
        Assert.Equal((GrowingBus.Name, Shelf.DeadLetters), (stage.Shell.Messages.Entity!.Key, stage.Shell.Messages.Shelf));
        await stage.Shell.RefreshCounts();
        Assert.Single(alerts);
        bus.Added = 84;
        await stage.Shell.RefreshCounts();
        await stage.Settle();
        await stage.Click(stage.Find<Button>("DismissAlert"));
        Assert.False(stage.Shell.IsAlerting);
    }

    [AvaloniaFact]
    public async Task AlertsCanBeTurnedOff()
    {
        var bus = new GrowingBus();
        using var stage = await Shop(bus);
        stage.Shell.ShowSettings();
        await stage.Settle();
        stage.Shell.Settings!.AlertLevel = stage.Shell.Settings.AlertLevels[0];
        stage.Shell.Settings.Close();
        bus.Added = 42;
        await stage.Shell.RefreshCounts();
        Assert.False(stage.Shell.IsAlerting);
        Assert.False(stage.Shell.IsWatching);
    }

    [AvaloniaFact]
    public async Task TheSupportLinkShowsOnlyWithAnAddress()
    {
        using var stage = await Stage.Welcome();
        var about = new AboutView();
        var window = new Window { Content = about, Width = 340, Height = 460 };
        window.Show();
        await stage.Settle();
        var link = about.FindControl<Button>("SponsorButton")!;
        Assert.True(link.IsVisible);
        Assert.Equal("https://github.com/sponsors/sevdalone", link.Tag);
        about.ShowSponsor("");
        Assert.False(link.IsVisible);
        about.ShowSponsor("https://shop.example/support");
        await stage.Settle();
        Assert.True(link.IsVisible);
        window.Close();
    }

    public void Dispose() => Directory.Delete(_project, true);
}

internal sealed class GrowingBus : IBus
{
    public const string Name = "refunds";
    private readonly SampleBus _inner = new(TimeProvider.System);
    public int Added { get; set; }

    public async Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel) =>
        [.. (await _inner.ListEntities(progress, cancel)).Select(e => e.Key == Name ? e with { DeadLetters = e.DeadLetters + Added } : e)];
    public bool IsSlowed(bool countsToo) => false;
    public Task Check(CancellationToken cancel) => _inner.Check(cancel);
    public Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel) => _inner.Recount(entity, cancel);
    public Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long beforeSequence, int count, CancellationToken cancel) => ((IBus)_inner).PeekBack(entity, shelf, beforeSequence, count, cancel);
    public Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel) => _inner.Peek(entity, shelf, fromSequence, count, cancel);
    public Task<BatchOutcome> ResendDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel) => _inner.ResendDeadLetters(entity, sequences, options, progress, cancel);
    public Task<BatchOutcome> DeleteDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel) => _inner.DeleteDeadLetters(entity, sequences, progress, cancel);
    public Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel) => _inner.Send(target, message, times, progress, cancel);
    public Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel) => _inner.CancelScheduled(target, sequences, cancel);
    public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel) => _inner.Purge(entity, shelf, progress, cancel);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

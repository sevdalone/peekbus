using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Text.Json;
using Peekbus.Features.Ai;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Docker;
using Peekbus.Features.Shell;
using Peekbus.Features.Updates;
using Peekbus.Platform;

[assembly: AvaloniaTestApplication(typeof(Peekbus.UiTests.Stage))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Peekbus.UiTests;

internal sealed class FakeSecrets : ISecretStore
{
    private readonly Dictionary<string, string> _saved = [];
    public bool Remembers { get; set; }
    public void Save(string id, string secret) => _saved[id] = secret;
    public string Read(string id) => Remembers ? _saved[id] : throw new SecretStoreException("The keychain is locked.");
    public void Delete(string id) { }
}

internal sealed class FakeAzure : INamespaceFinder, IAzureAccounts
{
    public Func<CancellationToken, Task<IReadOnlyList<FoundNamespace>>> Answer { get; set; } = _ => Task.FromResult<IReadOnlyList<FoundNamespace>>([]);
    public IReadOnlyList<Unread> Unread { get; set; } = [];
    public static readonly AzureAccount Sam = new("", "", "sam@shop.example") { Home = "sam" };
    public List<AzureAccount> Browser { get; } = [];
    public List<AzureAccount> CommandLine { get; } = [];
    public IReadOnlyList<AzureAccount> Asked { get; private set; } = [];
    public Func<AzureAccount?, AzureAccount> Page { get; set; } = again => again ?? Sam;
    public Task<IReadOnlyList<AzureAccount>> InBrowser(CancellationToken cancel) => Task.FromResult<IReadOnlyList<AzureAccount>>([.. Browser]);
    public Task<IReadOnlyList<AzureAccount>> InCommandLine(CancellationToken cancel) => Task.FromResult<IReadOnlyList<AzureAccount>>([.. CommandLine]);
    public Task<AzureAccount> SignIn(AzureAccount? again, CancellationToken cancel) => Task.FromResult(Page(again));
    public Task SignOut(AzureAccount account) { Browser.RemoveAll(a => a.Home == account.Home); return Task.CompletedTask; }
    public IReadOnlyList<AzureAccount> KnownTenants(AzureAccount account) => [];
    public void KeepTenants(AzureAccount account, IReadOnlyList<AzureAccount> tenants) { }
    public Azure.Core.TokenCredential For(AzureAccount account, bool mayAsk) => throw new NotSupportedException();
    public async Task<Discovery> Find(IReadOnlyList<AzureAccount> signedIn, CancellationToken cancel)
    {
        Asked = signedIn;
        return new([.. (await Answer(cancel)).Select(n => n with { Account = signedIn[0] })], Unread);
    }
}

internal sealed class FakeAi : IAiModels, IChatModel
{
    public static readonly AiModel Local = new(AiProvider.Ollama, "qwen3:4b", "qwen3:4b");
    public static readonly AiModel Claude = new(AiProvider.Claude, "claude-opus-5-6", "Claude Opus 5.6", "Anthropic");
    public List<AiModel> Models { get; } = [];
    public Dictionary<AiProvider, AiService> Services { get; } = [];
    public string Refusal { get; set; } = "";
    public TaskCompletionSource? Hold { get; set; }
    public TaskCompletionSource? HoldFind { get; set; }
    public Exception? Breaks { get; set; }
    public List<IReadOnlyList<Turn>> Sent { get; } = [];
    public async Task<IReadOnlyList<AiModel>> Find(CancellationToken cancel)
    {
        if (HoldFind is { } hold) await hold.Task;
        return [.. Models, .. Services.Values.Select(Offer)];
    }
    public IChatModel Connect(AiModel model) => this;
    public AiService? Saved(AiProvider provider) => Services.GetValueOrDefault(provider);
    public void Forget(AiProvider provider) => Services.Remove(provider);

    public Task Save(AiService service, string key, CancellationToken cancel)
    {
        if (Refusal.Length > 0) throw new AiException(Refusal);
        Services[service.Provider] = service;
        return Task.CompletedTask;
    }

    private static AiModel Offer(AiService service) => service.Provider switch
    {
        AiProvider.Claude => Claude,
        AiProvider.OpenAi => new AiModel(AiProvider.OpenAi, "gpt-6.3-astra", "gpt-6.3-astra", "OpenAI"),
        AiProvider.Gemini => new AiModel(AiProvider.Gemini, "gemini-helium", "gemini-helium", "Google"),
        _ => new AiModel(service.Provider, service.Models[0], service.Models[0], new Uri(service.Address).Authority),
    };

    public async Task<Turn.Replied> Reply(string instructions, IReadOnlyList<Turn> turns, IReadOnlyList<BusTool> tools, Action<string> onText, CancellationToken cancel)
    {
        lock (Sent) Sent.Add(turns);
        if (Breaks is { } broken) throw broken;
        if (Hold is { } hold) await hold.Task.WaitAsync(cancel);
        if (turns[^1] is Turn.LookedUp)
            return new Turn.Replied("""
                **Most of `orders/billing` is failing on payment timeouts.** The payment gateway isn’t answering in time, so each message is tried 10 times and then given up.

                - `PaymentGatewayTimeout` is the most common error, and it is still happening
                - A smaller group fails on a currency the billing service doesn’t accept. Resending those won’t help until the message is corrected

                Check that the gateway is healthy, then resend the timeouts first.
                """, []);
        static JsonElement Arguments(string json) => JsonDocument.Parse(json).RootElement.Clone();
        return new Turn.Replied("", [
            new ToolCall("1", "list_entities", Arguments("""{"only_with_dead_letters":true}""")),
            new ToolCall("2", "summarize_dead_letters", Arguments("""{"entity":"orders/billing"}""")),
        ]);
    }
}

internal sealed class FakeReleases : IReleases
{
    public Version? Out { get; set; }
    public int Asked { get; private set; }
    public Task<Version> Newest(CancellationToken cancel)
    {
        Asked++;
        return Out is { } version ? Task.FromResult(version) : throw new HttpRequestException("offline");
    }
}

internal sealed class FakeContainers : IContainers
{
    public DockerAnswer Answer { get; set; } = new(DockerState.Running, [], "");
    public int Looks { get; private set; }
    public Task<DockerAnswer> Find(CancellationToken cancel)
    {
        Looks++;
        return Task.FromResult(Answer);
    }
}

internal sealed class SlowBus : IBus
{
    private readonly SampleBus _inner = new(TimeProvider.System);
    public TaskCompletionSource Checked { get; } = new();
    public TaskCompletionSource Listed { get; } = new();
    public IProgress<Listing>? Progress { get; private set; }
    public IReadOnlyList<BusEntity>? Entities { get; init; }
    public TaskCompletionSource? Rest { get; init; }
    public int Dead { get; init; }
    public Func<Task<IReadOnlyList<Described>>>? Settings { get; init; }
    public bool IsClosed { get; private set; }
    public Task<IReadOnlyList<Described>> Describe(CancellationToken cancel) => Settings!();
    public Func<Task<OneDescribed>>? One { get; init; }
    public Task<OneDescribed> DescribeOne(BusEntity entity, CancellationToken cancel) => One is null ? _inner.DescribeOne(entity, cancel) : One();
    public Func<bool, bool> Slowed { get; set; } = _ => false;
    public bool IsSlowed(bool countsToo) => Slowed(countsToo);

    public bool IsBlocked { get; init; }
    public Task<bool> ReachesMessages(CancellationToken cancel) => Task.FromResult(!IsBlocked);
    public Task Check(CancellationToken cancel) => Checked.Task.WaitAsync(cancel);
    public async Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel)
    {
        Progress = progress;
        await Listed.Task.WaitAsync(cancel);
        return Entities ?? await _inner.ListEntities(null, cancel);
    }
    public Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel) => _inner.Recount(entity, cancel);
    public Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long beforeSequence, int count, CancellationToken cancel) => new BackwardReader(async (from, most, token) =>
    {
        if (count > IBus.QuickRead && Rest is not null) await Rest.Task.WaitAsync(token);
        return [.. Enumerable.Range(0, most).Select(i => Math.Max(from, 1) + i).Where(s => s <= Dead).Select(Dummy)];
    }).Read(beforeSequence, count, cancel);
    private static BusMessage Dummy(long sequence) => new()
    {
        Sequence = sequence, Enqueued = DateTimeOffset.Now.AddSeconds(sequence - 9_000), Body = "{}"u8.ToArray(), Subject = "OrderPlaced", MessageId = $"order-{sequence}", DeliveryCount = 10,
        DeadLetterReason = sequence % 7 == 0 ? "InvalidCurrency" : "GatewayTimeout",
    };
    public Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel) => Entities is null ? _inner.Peek(entity, shelf, fromSequence, count, cancel) : Task.FromResult<IReadOnlyList<BusMessage>>([]);
    public Task<BatchOutcome> Resend(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel) => _inner.Resend(entity, shelf, sequences, options, progress, cancel);
    public Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel) => _inner.Delete(entity, shelf, sequences, progress, cancel);
    public Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel) => _inner.Send(target, message, times, progress, cancel);
    public Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel) => _inner.CancelScheduled(target, sequences, cancel);
    public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel) => _inner.Purge(entity, shelf, progress, cancel);
    public ValueTask DisposeAsync()
    {
        IsClosed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class Stage : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("peekbus-ui").FullName;

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseFonts();

    public Func<Candidate, IBus> Connector { get; set; } = _ => new SampleBus(TimeProvider.System);
    public FakeAzure Azure { get; } = new();
    public FakeSecrets Secrets { get; } = new();
    public FakeAi Ai { get; } = new();
    public FakeContainers Docker { get; } = new();
    public FakeReleases Releases { get; } = new();
    public ConnectionStore Store { get; }
    public ShellViewModel Shell { get; }
    public MainWindow Window { get; }
    public static KeyModifiers Command => Shortcuts.Command;

    private Stage(ThemeVariant theme, int width, int height)
    {
        Application.Current!.RequestedThemeVariant = theme;
        var folder = new AppFolder(_home);
        Store = new ConnectionStore(folder, Secrets, candidate => Connector(candidate));
        Shell = new ShellViewModel(Store, folder, Azure, Azure, Ai, Docker, Releases, new Version(0, 8, 0), TimeProvider.System);
        Window = new MainWindow { DataContext = Shell, Width = width, Height = height };
        Window.Show();
        if (Environment.GetEnvironmentVariable("PEEKBUS_SHOTS_SCALE") is { Length: > 0 } scale) Window.SetRenderScaling(double.Parse(scale, System.Globalization.CultureInfo.InvariantCulture));
    }

    public static async Task<Stage> Welcome(ThemeVariant? theme = null, int width = 1440, int height = 900)
    {
        var stage = new Stage(theme ?? ThemeVariant.Light, width, height);
        await stage.Shell.Start();
        await stage.Settle();
        return stage;
    }

    public static async Task<Stage> Sample(ThemeVariant? theme = null, int width = 1440, int height = 900)
    {
        var stage = await Welcome(theme, width, height);
        stage.Shell.Connect!.OpenSampleCommand.Execute(null);
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        return stage;
    }

    public async Task Until(Func<bool> ready)
    {
        for (var i = 0; i < 300 && !ready(); i++) await Settle();
        Assert.True(ready(), "The screen never got there.");
        await Settle();
    }

    public async Task Settle()
    {
        await Task.Delay(5);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    public async Task Press(Key key, KeyModifiers modifiers = KeyModifiers.None)
    {
        Window.KeyPress(key, (RawInputModifiers)modifiers, PhysicalKey.None, null);
        Window.KeyRelease(key, (RawInputModifiers)modifiers, PhysicalKey.None, null);
        await Settle();
    }

    public async Task Click(Control target)
    {
        var place = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), Window)!.Value;
        Window.MouseMove(place);
        Window.MouseDown(place, MouseButton.Left);
        Window.MouseUp(place, MouseButton.Left);
        await Settle();
    }

    public async Task Type(string text)
    {
        Window.KeyTextInput(text);
        await Settle();
    }

    public Peekbus.Features.Entities.EntityTreeViewModel NewTree() => new(new AppFolder(_home));

    public T Find<T>(string name) where T : Control => Window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    public void Shoot(string name)
    {
        Dispatcher.UIThread.RunJobs();
        var folder = Environment.GetEnvironmentVariable("PEEKBUS_SHOTS");
        using var frame = Window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (folder is not { Length: > 0 }) return;
        Directory.CreateDirectory(folder);
        frame.Save(Path.Combine(folder, $"{name}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    public bool HasLeftOpening => File.Exists(Path.Combine(_home, "opening.txt"));
    public void LeaveOpening() => File.WriteAllText(Path.Combine(_home, "opening.txt"), "2147483646");

    public void BreakSaving()
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_home, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        else foreach (var name in new[] { "connections.json", "settings.json" }) _blocked.Add(new FileStream(Path.Combine(_home, name), FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read));
    }

    private readonly List<FileStream> _blocked = [];

    private void AllowSaving()
    {
        foreach (var file in _blocked) file.Dispose();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        AllowSaving();
        Window.Close();
        for (var tries = 0; Directory.Exists(_home); tries++)
        {
            try
            {
                Directory.Delete(_home, true);
            }
            catch (IOException) when (tries < 20)
            {
                Thread.Sleep(10);
            }
        }
    }
}

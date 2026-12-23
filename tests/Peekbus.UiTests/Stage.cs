using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Peekbus.Features.Connections;
using Peekbus.Features.Shell;
using Peekbus.Platform;

[assembly: AvaloniaTestApplication(typeof(Peekbus.UiTests.Stage))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Peekbus.UiTests;

internal sealed class NoSecrets : ISecretStore
{
    public void Save(string id, string secret) { }
    public string Read(string id) => throw new SecretStoreException("The keychain is locked.");
    public void Delete(string id) { }
}

internal sealed class FakeAzure : INamespaceFinder
{
    public Func<CancellationToken, Task<IReadOnlyList<FoundNamespace>>> Answer { get; set; } = _ => Task.FromResult<IReadOnlyList<FoundNamespace>>([]);
    public Task<IReadOnlyList<FoundNamespace>> Find(CancellationToken cancel) => Answer(cancel);
}

internal sealed class Stage : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("peekbus-ui").FullName;

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseFonts();

    public FakeAzure Azure { get; } = new();
    public ShellViewModel Shell { get; }
    public MainWindow Window { get; }
    public static KeyModifiers Command => Shortcuts.Command;

    private Stage(ThemeVariant theme, int width, int height)
    {
        Application.Current!.RequestedThemeVariant = theme;
        Shell = new ShellViewModel(new ConnectionStore(new AppFolder(_home), new NoSecrets(), new MicrosoftSignIn()), Azure, TimeProvider.System);
        Window = new MainWindow { DataContext = Shell, Width = width, Height = height };
        Window.Show();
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

    public async Task Type(string text)
    {
        Window.KeyTextInput(text);
        await Settle();
    }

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

    public void Dispose()
    {
        Window.Close();
        Directory.Delete(_home, true);
    }
}

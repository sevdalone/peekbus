using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Peekbus.Features.Bus;
using Peekbus.Features.Export;

namespace Peekbus.UiTests;

public sealed class ExportScreenTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("peekbus-saved").FullName;

    private static ExportView? Panel(Stage stage) => stage.Window.GetVisualDescendants().OfType<ExportView>().FirstOrDefault(v => v.IsEffectivelyVisible);

    [AvaloniaTheory, InlineData("light", 1440, 900), InlineData("dark", 1440, 900), InlineData("narrow", 980, 560)]
    public async Task MessagesAreExported(string name, int width, int height)
    {
        using var stage = await Stage.Sample(name == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, width, height);
        var shell = stage.Shell;
        await stage.Until(() => shell.Messages.Whole.IsCompleted);
        stage.Shoot($"export-{name}-button");
        await stage.Press(Key.E, Stage.Command);
        await stage.Settle();
        Assert.NotNull(Panel(stage));
        Assert.Equal($"Export {shell.Messages.Rows.Count:N0} messages", shell.Export.Title);
        Assert.True(stage.Find<Button>("JsonButton").IsFocused);
        stage.Shoot($"export-{name}-all");
        await stage.Press(Key.Down);
        Assert.True(stage.Find<Button>("CsvButton").IsFocused);
        await stage.Press(Key.Escape);
        await stage.Settle();
        Assert.Null(Panel(stage));
        shell.Messages.Rows[0].IsChecked = shell.Messages.Rows[2].IsChecked = true;
        await stage.Settle();
        Assert.False(stage.Find<Button>("ExportButton").IsVisible);
        await stage.Click(stage.Find<Button>("ExportChecked"));
        await stage.Settle();
        Assert.Equal("Export 2 selected messages", shell.Export.Title);
        stage.Shoot($"export-{name}-selected");
        await stage.Press(Key.Escape);
        var path = Path.Combine(_folder, "orders-billing-dead-letters.json");
        await shell.Export.Save(path, ExportFormat.Json, shell.Export.Chosen());
        await stage.Settle();
        Assert.Equal(2, JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetArrayLength());
        Assert.Equal("Exported 2 messages to orders-billing-dead-letters.json", shell.Export.Result!.Text);
        stage.Shoot($"export-{name}-done");
        await stage.Click(stage.Find<Button>("DismissExport"));
        Assert.False(shell.Export.HasResult);
    }

    [AvaloniaTheory, InlineData("light", 1440), InlineData("narrow", 980)]
    public async Task ActiveMessagesCanBeSelectedButNotChanged(string name, int width)
    {
        using var stage = await Stage.Sample(null, width, 700);
        var shell = stage.Shell;
        shell.ShowActiveCommand.Execute(null);
        await stage.Until(() => shell.Messages is { IsActiveShelf: true, Rows.Count: > 0, IsLoading: false });
        stage.Find<ListBox>("Table").Focus();
        await stage.Press(Key.Space);
        Assert.Equal(1, shell.Messages.CheckedCount);
        await stage.Press(Key.R);
        await stage.Press(Key.Delete);
        Assert.Null(shell.Plan);
        Assert.DoesNotContain(stage.Window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Command == shell.PlanResendCommand);
        stage.Shoot($"export-active-{name}");
    }

    [AvaloniaFact]
    public async Task AFailedExportSaysWhy()
    {
        using var stage = await Stage.Sample();
        await stage.Shell.Export.Save(Path.Combine(_folder, "missing", "messages.csv"), ExportFormat.Csv, stage.Shell.Export.Chosen());
        await stage.Settle();
        Assert.True(stage.Shell.Export.Result!.IsProblem);
        Assert.Contains("messages.csv", stage.Shell.Export.Result.Text);
        Assert.False(stage.Find<Button>("OpenExport").IsVisible);
        stage.Shoot("export-failed");
    }

    [AvaloniaFact]
    public async Task TheCommandBarOpensTheExport()
    {
        using var stage = await Stage.Sample();
        await stage.Press(Key.K, Stage.Command);
        await stage.Type("export");
        await stage.Press(Key.Enter);
        await stage.Until(() => Panel(stage) is not null);
        Assert.Matches("^[A-Za-z0-9._-]+-dead-letters-[0-9-]+$", stage.Shell.Export.SuggestName());
    }

    [AvaloniaTheory, InlineData("light", 1440, 900), InlineData("dark", 1440, 900), InlineData("narrow", 980, 560)]
    public async Task ACrashIsMentionedOnce(string name, int width, int height)
    {
        using var stage = await Stage.Sample(name == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, width, height);
        stage.Shell.CrashPath = Path.Combine(_folder, "last-crash.txt");
        await stage.Settle();
        Assert.True(stage.Find<Border>("CrashNote").IsVisible);
        stage.Shoot($"crash-{name}");
        await stage.Click(stage.Find<Button>("DismissCrash"));
        Assert.False(stage.Find<Border>("CrashNote").IsVisible);
    }

    public void Dispose() => Directory.Delete(_folder, true);
}

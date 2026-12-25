using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Peekbus.Features.Bus;
using Peekbus.Features.Export;
using Peekbus.Features.Plans;

namespace Peekbus.UiTests;

public sealed class ImportScreenTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("peekbus-import").FullName;

    [AvaloniaTheory, InlineData("light", 1440, 900), InlineData("dark", 1440, 900), InlineData("narrow", 980, 560)]
    public async Task AnExportedFileGoesToTheChosenQueue(string name, int width, int height)
    {
        using var stage = await Stage.Sample(name == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, width, height);
        var shell = stage.Shell;
        await stage.Until(() => shell.Messages.Whole.IsCompleted);
        Assert.True(stage.Find<Button>("ImportButton").IsVisible);
        stage.Shoot($"import-{name}-button");
        var path = Path.Combine(_folder, "orders-billing-dead-letters.json");
        var count = shell.Messages.Rows.Count;
        await shell.Export.Save(path, ExportFormat.Json, [.. shell.Export.Chosen(), new BusMessage { Sequence = 1, Enqueued = default, Body = "{"u8.ToArray(), FullSize = 90_000 }]);
        await shell.Import(path);
        await stage.Settle();
        Assert.Equal((PlanAction.Import, "orders", (long)count), (shell.Plan!.Plan.Action, shell.Plan.Target!.Name, shell.Plan.Plan.Count));
        Assert.False(shell.Export.HasResult);
        stage.Shoot($"import-{name}-topic");
        shell.Plan.Target = shell.Plan.Targets.Single(t => t.Name == "refunds");
        await stage.Settle();
        Assert.Equal("refunds", shell.Plan.Target!.Name);
        stage.Shoot($"import-{name}-queue");
        if (shell.IsReadOnly) shell.ToggleLockCommand.Execute(null);
        await shell.Plan.RunCommand.ExecuteAsync(null);
        await stage.Settle();
        Assert.Equal(($"{count:N0} messages imported", $"They went to refunds."), (shell.Plan.ResultTitle, shell.Plan.ResultText));
        Assert.False(stage.Find<Button>("RestButton").IsVisible);
        stage.Shoot($"import-{name}-done");
        await stage.Click(stage.Find<Button>("DoneButton"));
        Assert.Null(shell.Plan);
        Assert.Equal(count, shell.Messages.Rows.Count);
    }

    [AvaloniaFact]
    public async Task AnotherFileIsRefusedWithAReason()
    {
        using var stage = await Stage.Sample();
        var path = Path.Combine(_folder, "notes.json");
        await File.WriteAllTextAsync(path, """[{"orderId":1}]""", TestContext.Current.CancellationToken);
        await stage.Shell.Import(path);
        await stage.Settle();
        Assert.Null(stage.Shell.Plan);
        Assert.StartsWith("Peekbus found no messages in notes.json.", stage.Shell.Export.Result!.Text);
        stage.Shoot("import-refused");
    }

    [AvaloniaFact]
    public async Task TheCommandBarOffersTheImport()
    {
        using var stage = await Stage.Sample();
        var asked = false;
        stage.Shell.ImportAsked += () => asked = true;
        await stage.Press(Key.K, Stage.Command);
        await stage.Type("import");
        await stage.Press(Key.Enter);
        await stage.Until(() => asked);
    }

    public void Dispose() => Directory.Delete(_folder, true);
}

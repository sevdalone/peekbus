using Peekbus.Features.Ai;
using Peekbus.Features.Bus;
using Peekbus.Features.Commands;
using Peekbus.Features.Connections;
using Peekbus.Features.Plans;
using Peekbus.Features.Settings;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("peekbus-settings").FullName;
    private AppFolder Folder => new(_home);

    private sealed class NoSecrets : ISecretStore
    {
        public void Save(string id, string secret) { }
        public string Read(string id) => "";
        public void Delete(string id) { }
    }

    private ConnectionStore Store() => new(Folder, new NoSecrets(), _ => new SampleBus(TimeProvider.System));

    [Theory]
    [InlineData("", Look.System, 10)]
    [InlineData("""{"Look":"Dark","UnlockMinutes":30}""", Look.Dark, 30)]
    [InlineData("""{"Look":"Dark","UnlockMinutes":600}""", Look.Dark, 10)]
    [InlineData("""{"Look":7,"UnlockMinutes":5}""", Look.System, 5)]
    [InlineData("""{"Look":"Pink"}""", Look.System, 10)]
    [InlineData("""{"Look":"Light"}""", Look.Light, 10)]
    public void OddSettingsFallBackToTheUsualOnes(string file, Look look, int minutes)
    {
        if (file.Length > 0) File.WriteAllText(Path.Combine(_home, "settings.json"), file);
        Assert.Equal(new Preferences(look, minutes), new PreferenceStore(Folder).Read());
    }

    [Fact]
    public void ConnectionsFromEarlierVersionsMayStillBeChanged()
    {
        File.WriteAllText(Path.Combine(_home, "connections.json"), """[{"Id":"1","Name":"shop","Kind":"ConnectionString","Host":"shop.example"}]""");
        Assert.False(Store().Load()[0].IsKeptReadOnly);
    }

    [Fact]
    public void ConnectingAgainKeepsAConnectionReadOnly()
    {
        var store = Store();
        store.Keep(store.FromMicrosoftSignIn("shop-prod"));
        store.Change(store.Load()[0].Id, c => c with { IsKeptReadOnly = true });
        store.Keep(store.FromMicrosoftSignIn("shop-prod"));
        Assert.True(Assert.Single(store.Load()).IsKeptReadOnly);
    }

    [Fact]
    public async Task ALockThatIsBarredInAnotherWindowRefusesTheNextChange()
    {
        var isBarred = false;
        var gate = new WriteLock(TimeProvider.System, () => isBarred);
        await using var bus = new GuardedBus(new SampleBus(TimeProvider.System), gate);
        var orders = new BusEntity(EntityKind.Queue, "refunds");
        gate.Open();
        Assert.True(gate.IsOpen);
        isBarred = true;
        var refused = await Assert.ThrowsAsync<NamespaceIsReadOnlyException>(() => bus.Purge(orders, Shelf.Active, new Progress<int>(), default));
        Assert.Contains("Settings", refused.Message);
        Assert.False(gate.IsOpen);
        gate.Open();
        Assert.False(gate.IsOpen);
        isBarred = false;
        gate.Check();
        Assert.False(gate.IsOpen);
    }

    [Fact]
    public void AShorterUnlockAppliesAtOnceAndALongerOneNextTime()
    {
        var gate = new WriteLock(TimeProvider.System);
        gate.Last(TimeSpan.FromMinutes(30));
        gate.Open();
        gate.Last(TimeSpan.FromMinutes(5));
        Assert.InRange(gate.Remaining, TimeSpan.FromMinutes(4.9), TimeSpan.FromMinutes(5));
        gate.Last(TimeSpan.FromMinutes(15));
        Assert.InRange(gate.Remaining, TimeSpan.FromMinutes(4.9), TimeSpan.FromMinutes(5));
        Assert.Equal("Unlock for 15 minutes", gate.UnlockLabel);
    }

    [Theory]
    [InlineData("6000", true)]
    [InlineData("6,000", true)]
    [InlineData("6.000", true)]
    [InlineData(" 6 000 ", true)]
    [InlineData("", false)]
    [InlineData("600", false)]
    [InlineData("60000", false)]
    [InlineData("-6000", false)]
    [InlineData("6000x", false)]
    public void APurgeRunsOnlyWithItsCountTyped(string typed, bool runs)
    {
        var gate = new WriteLock(TimeProvider.System);
        var queue = new BusEntity(EntityKind.Queue, "refunds") { Active = 6000 };
        var plan = new PlanViewModel("shop", ActionPlan.Purge(queue, Shelf.Active), [], [], new SampleBus(TimeProvider.System), gate) { TypedCount = typed };
        Assert.True(plan.RunCommand.CanExecute(null));
        gate.Open();
        plan.LockChanged();
        Assert.Equal(runs, plan.RunCommand.CanExecute(null));
    }

    [Fact]
    public void PermissionsAreListedForEveryServiceThatWasEverAllowed()
    {
        var settings = new AiSettings(Folder);
        settings.LetSend("1", "Ollama’s cloud service", true);
        settings.LetSend("2", "Anthropic", true);
        settings.LetSend("gone", "OpenAI", true);
        Assert.Equal(["Ollama’s cloud service", "Anthropic"], settings.Recipients(["1", "2"]));
    }

    [Fact]
    public void TheCommandBarOpensSettingsAndHidesUnlockWhereChangesAreOff()
    {
        Assert.Equal(new Intent.Settings(), IntentParser.Suggest("settings", new CommandContext([], "", false))[0].Intent);
        Assert.DoesNotContain(IntentParser.Suggest("", new CommandContext([], "", false)), s => s.Intent is Intent.Unlock);
        Assert.Contains(IntentParser.Suggest("unlock", new CommandContext([], "", false) { UnlockLabel = "Unlock for 5 minutes" }), s => s is { Title: "Unlock for 5 minutes", Intent: Intent.Unlock });
    }

    public void Dispose() => Directory.Delete(_home, true);
}

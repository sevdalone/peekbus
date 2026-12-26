using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Platform;

namespace Peekbus.UiTests;

public sealed class AuditScreenTests
{
    private static void Hold(Stage stage, KeyModifiers modifiers = KeyModifiers.None) => stage.Window.KeyPress(Key.Enter, (RawInputModifiers)modifiers, PhysicalKey.None, null);

    [AvaloniaTheory]
    [InlineData(500)]
    [InlineData(1_200)]
    public async Task AHeldEnterOpensAReviewButNeverRunsIt(int firstRepeat)
    {
        using var stage = await Stage.Sample();
        stage.Shell.ToggleLockCommand.Execute(null);
        await stage.Press(Key.K, Stage.Command);
        await stage.Type("resend billing where error is InvalidCurrency");
        Hold(stage);
        await stage.Until(() => stage.Shell.Plan is not null);
        await Task.Delay(firstRepeat, TestContext.Current.CancellationToken);
        for (var i = 0; i < 10; i++)
        {
            Hold(stage);
            await stage.Settle();
        }
        Assert.True(stage.Shell.Plan!.IsReviewing);
    }

    [AvaloniaFact]
    public async Task AHeldEnterInThePurgeCountNeverPurges()
    {
        using var stage = await Stage.Sample();
        stage.Shell.PlanPurgeCommand.Execute(null);
        await stage.Settle();
        stage.Shell.Plan!.TypedCount = $"{stage.Shell.Plan.Plan.Count}";
        await Task.Delay(900, TestContext.Current.CancellationToken);
        stage.Find<TextBox>("CountBox").Focus();
        Hold(stage);
        Assert.True(stage.Shell.IsUnlocked);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        for (var i = 0; i < 5; i++)
        {
            Hold(stage);
            await stage.Settle();
        }
        Assert.True(stage.Shell.Plan.IsReviewing);
    }

    [AvaloniaFact]
    public async Task AHeldSendShortcutUnlocksButNeverSends()
    {
        using var stage = await Stage.Sample();
        stage.Shell.NewMessage();
        await stage.Settle();
        Hold(stage, Stage.Command);
        Assert.True(stage.Shell.IsUnlocked);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        for (var i = 0; i < 5; i++)
        {
            Hold(stage, Stage.Command);
            await stage.Settle();
        }
        Assert.Equal((false, false, ""), (stage.Shell.Compose!.IsRunning, stage.Shell.Compose.IsDone, stage.Shell.Compose.ResultTitle));
    }

    [AvaloniaFact]
    public async Task ALateReviewNeverOpensOverAMessageBeingWritten()
    {
        var rest = new TaskCompletionSource();
        var bus = new SlowBus { Dead = 5_000, Rest = rest, Entities = [new BusEntity(EntityKind.Queue, "billing") { DeadLetters = 5_000 }] };
        bus.Listed.SetResult();
        bus.Checked.SetResult();
        using var stage = await Stage.Welcome();
        stage.Connector = _ => bus;
        stage.Shell.Connect!.OpenSampleCommand.Execute(null);
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        await stage.Press(Key.K, Stage.Command);
        await stage.Type("resend billing");
        await stage.Press(Key.Enter);
        await stage.Press(Key.N, Stage.Command);
        rest.SetResult();
        await stage.Until(() => stage.Shell.Messages.Rows.Count == 5_000);
        for (var i = 0; i < 20; i++) await stage.Settle();
        Assert.Null(stage.Shell.Plan);
        Assert.NotNull(stage.Shell.Compose);
    }

    [AvaloniaFact]
    public async Task AnOldQuestionCanNotEndARunningChange()
    {
        var bus = new HangingBus();
        using var stage = await Stage.Welcome();
        stage.Connector = _ => bus;
        stage.Shell.Connect!.OpenSampleCommand.Execute(null);
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        stage.Shell.Messages.Edit(stage.Shell.Messages.Rows[0].Message.Key, "changed");
        await stage.Shell.UseCommand.ExecuteAsync(new Connection("other", "other", ConnectionKind.Sample, "x"));
        Assert.Equal("Switch to other", stage.Shell.Question!.Yes);
        stage.Shell.PlanResend();
        stage.Shell.ToggleLockCommand.Execute(null);
        stage.Shell.Plan!.RunCommand.Execute(null);
        Assert.True(stage.Shell.Plan.IsRunning);
        stage.Shell.AcceptQuestionCommand.Execute(null);
        Assert.False(bus.IsClosed);
        Assert.Contains("still running", stage.Shell.Question!.Text);
        stage.Shell.ToggleLockCommand.Execute(null);
        Assert.True(bus.IsStopped);
        bus.Finished.SetResult();
        await stage.Until(() => stage.Shell.Plan is { IsDone: true });
    }

    [AvaloniaTheory]
    [InlineData("light")]
    [InlineData("dark")]
    public async Task AfterAnUnfinishedOpeningNothingOpensByItself(string theme)
    {
        using var stage = await Stage.Welcome(theme == "dark" ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light);
        stage.Shell.Connect!.OpenSampleCommand.Execute(null);
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        stage.LeaveOpening();
        await stage.Shell.Start();
        await stage.Shell.UseCommand.ExecuteAsync(Connection.Sample);
        await stage.Settle();
        Assert.Null(stage.Shell.Messages.Entity);
        Assert.StartsWith("Peekbus closed unexpectedly", stage.Shell.Question!.Text);
        stage.Shoot($"audit-unfinished-opening-{theme}");
        Assert.True(stage.HasLeftOpening);
        await stage.Press(Key.K, Stage.Command);
        await stage.Type("payment-capture");
        await stage.Press(Key.Enter);
        await stage.Until(() => stage.Shell.Messages.Rows.Count > 0);
        Assert.False(stage.HasLeftOpening);
    }

    private sealed class HangingBus : IBus
    {
        private readonly SampleBus _inner = new(TimeProvider.System);
        public TaskCompletionSource Finished { get; } = new();
        public bool IsClosed { get; private set; }
        public bool IsStopped { get; private set; }
        public Task Check(CancellationToken cancel) => _inner.Check(cancel);
        public Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel) => _inner.ListEntities(progress, cancel);
        public Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel) => _inner.Recount(entity, cancel);
        public Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long from, int count, CancellationToken cancel) => _inner.Peek(entity, shelf, from, count, cancel);
        public Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long before, int count, CancellationToken cancel) => _inner.PeekBack(entity, shelf, before, count, cancel);
        public async Task<BatchOutcome> Resend(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel)
        {
            await using var stopping = cancel.Register(() => IsStopped = true);
            await Finished.Task;
            return new BatchOutcome(1, 0, 0, "Stopped before finishing.");
        }
        public Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException();
        public Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException();
        public Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel) => throw new NotSupportedException();
        public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel) => throw new NotSupportedException();
        public ValueTask DisposeAsync()
        {
            IsClosed = true;
            return ValueTask.CompletedTask;
        }
    }
}

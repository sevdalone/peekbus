using System.Reflection;
using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Peekbus.Features.Ai;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Export;
using Peekbus.Features.Plans;
using Peekbus.Features.Projects;
using Peekbus.Features.Rabbit;
using Peekbus.Features.Removed;
using Peekbus.Platform;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Peekbus.UnitTests;

public sealed class AuditTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("peekbus-audit").FullName;
    private static readonly BusEntity Billing = new(EntityKind.Queue, "billing") { DeadLetters = 500 };

    public void Dispose() => Directory.Delete(_home, true);

    private sealed class Keys : ISecretStore
    {
        public Dictionary<string, string> Saved { get; } = [];
        public void Save(string id, string secret) => Saved[id] = secret;
        public string Read(string id) => Saved.TryGetValue(id, out var secret) ? secret : throw new SecretStoreException("none");
        public void Delete(string id) => Saved.Remove(id);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Quiet(Action? then = null) : IProgress<int>
    {
        public void Report(int value) => then?.Invoke();
    }

    [Theory]
    [InlineData("microsoft-sign-in")]
    [InlineData("removed-messages")]
    [InlineData("..")]
    [InlineData("../../victim")]
    [InlineData("")]
    public void AConnectionCanNotNameAnotherSecretOrFolder(string id)
    {
        File.WriteAllText(Path.Combine(_home, "connections.json"), $$"""[{"Id":"{{id}}","Name":"x","Kind":"RabbitMq","Host":"https://rabbit.example/"}]""");
        Assert.Empty(new ConnectionStore(new AppFolder(_home), new Keys(), _ => throw new InvalidOperationException()).Load());
    }

    [Theory]
    [InlineData("shop.example.com")]
    [InlineData("shop.servicebus.windows.net.example.com")]
    [InlineData("example.com/.servicebus.windows.net")]
    public void ASignInTokenGoesOnlyToServiceBus(string host) =>
        Assert.Throws<FormatException>(() => new ConnectionStore(new AppFolder(_home), new Keys(), _ => throw new InvalidOperationException()).FromMicrosoftSignIn(host));

    [Theory]
    [InlineData("UseDevelopmentEmulator=true")]
    [InlineData("UseDevelopmentEmulator= true")]
    [InlineData(" usedevelopmentemulator = TRUE ")]
    public void EncryptionCanNotBeTurnedOffWithSpaces(string flag) =>
        Assert.Throws<FormatException>(() => AzureBus.RefuseInClear($"Endpoint=sb://shop.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=c2VjcmV0;{flag};"));

    [Theory]
    [InlineData("http://localhost:15672", "rabbit.example:5672", true)]
    [InlineData("localhost", "rabbit.example", true)]
    [InlineData("http://localhost:15672", "localhost:5673", false)]
    [InlineData("https://rabbit.example", "rabbit.example:5671", false)]
    [InlineData("https://rabbit.example", "amqp://rabbit.example", true)]
    [InlineData("https://rabbit.example", "", false)]
    public void APasswordSentWithoutEncryptionIsAlwaysWarnedAbout(string address, string messages, bool warns) =>
        Assert.Equal(warns, RabbitAddress.SendsPasswordInClear(address, messages));

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task ADotNameNeverReachesAnotherQueue(string name)
    {
        var server = new FakeRabbit();
        var before = server.Requests;
        await Assert.ThrowsAsync<RabbitException>(() => server.Bus().Purge(new BusEntity(EntityKind.Queue, name) { Broker = Broker.RabbitMq, ReadCost = ReadCost.MarksRedelivered }, Shelf.Active, new Quiet(), default));
        Assert.Equal(before, server.Requests);
    }

    [Theory]
    [InlineData("a;=1+1", "a;'=1+1")]
    [InlineData("a;\"=1+1\"", "\"a;\"\"'=1+1\"\"\"")]
    [InlineData("\n=1+1", "\"\n'=1+1\"")]
    [InlineData("＝1+1", "'＝1+1")]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("-5.2", "-5.2")]
    [InlineData("2 - 1 = 1", "2 - 1 = 1")]
    public void ASpreadsheetNeverRunsACell(string subject, string cell)
    {
        using var file = new MemoryStream();
        MessageExport.Write(file, ExportFormat.Csv, [new BusMessage { Sequence = 1, Enqueued = default, Body = default, Subject = subject }]);
        Assert.Contains($",{cell},", Encoding.UTF8.GetString(file.ToArray()));
    }

    [Fact]
    public void OneBadFileDoesNotHideTheOthers()
    {
        File.WriteAllText(Path.Combine(_home, "a.json"), """{"rabbit":{"Host":"\ud800"}}""");
        File.WriteAllText(Path.Combine(_home, "b.json"), """{"rabbit":{"Host":"rabbit.example","UserName":"shop"}}""");
        Assert.Contains(ProjectScan.Read(_home, TestContext.Current.CancellationToken).Findings, f => f.Host == "rabbit.example");
    }

    [Fact]
    public void AToolIsNeverTakenFromTheCurrentFolder()
    {
        var name = OperatingSystem.IsWindows() ? "tool.exe" : "tool";
        var folder = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, $"tools-{Guid.NewGuid():N}"));
        try
        {
            var tool = Path.Combine(folder.FullName, name);
            File.WriteAllText(tool, "");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.True(File.Exists(Path.Combine(folder.Name, name)));
            Assert.Null(CommandLineTool.Find("tool", $".{Path.PathSeparator}{folder.Name}"));
            Assert.Equal(tool, CommandLineTool.Find("tool", $".{Path.PathSeparator}{folder.FullName}"));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public async Task AnEndlessAnswerIsStopped()
    {
        using var reader = new StreamReader(new LimitedStream(new MemoryStream(new byte[5_000]), 4_096));
        await Assert.ThrowsAsync<AiException>(() => reader.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void HiddenCharactersShowInAReview() => Assert.Equal("billing[U+202E]dessap", new PlanStep("billing\u202Edessap", "", "").Title);

    [Fact]
    public void AReviewNamesWhereForwardedMessagesEndUp()
    {
        var intake = new BusEntity(EntityKind.Queue, "intake") { ForwardsTo = "ledger", DeadLetters = 5 };
        var plan = ActionPlan.Resend(intake, 5, [intake]);
        Assert.Contains(plan.Steps, s => s is { Title: "ledger", Detail: "receives the messages" });
        Assert.Equal("ledger", plan.Destination);
        var first = new BusEntity(EntityKind.Subscription, "first", "orders") { DeadLetters = 1 };
        var second = new BusEntity(EntityKind.Subscription, "second", "orders") { ForwardsTo = "archive" };
        Assert.Contains(ActionPlan.Resend(first, 1, [first, second]).Steps, s => s.Title == "second (forwards to archive)");
    }

    [Fact]
    public void AReviewListsEveryQueueMessagesGoBackTo()
    {
        BusEntity[] queues = [.. Enumerable.Range(1, 9).Select(i => new BusEntity(EntityKind.Queue, $"queue-{i}"))];
        var plan = ActionPlan.SendBack(Billing, [.. queues.Select((q, i) => new BusMessage { Sequence = i, Enqueued = default, Body = default, Origin = q.Name })], queues);
        Assert.All(queues, q => Assert.Contains(plan.Steps, s => s.Title == q.Name));
    }

    [Fact]
    public void AnEditPreviewShowsBothSidesAndSaysWhatIsMissing()
    {
        string Lines(string word) => string.Join("\n", Enumerable.Range(0, 10).Select(i => $"{word}{i}"));
        var plan = new PlanViewModel("shop", ActionPlan.Resend(Billing, 1, [Billing]), [1], [new Edit(1, Lines("old"), Lines("new"))], new SampleBus(TimeProvider.System), new WriteLock(TimeProvider.System));
        Assert.Equal((4, 4), (plan.EditedLines.Count(l => l.IsAdded), plan.EditedLines.Count(l => l.IsRemoved)));
        Assert.Contains("8 of 20 changed lines", plan.EditedText);
    }

    [Fact]
    public void TwoPortsOnOneComputerHaveTwoNames() =>
        Assert.Equal(("localhost", "localhost:15673"), (RabbitAddress.Parse("http://localhost:15672", "u", "/").Name, RabbitAddress.Parse("http://localhost:15673", "u", "/").Name));

    [Fact]
    public void AnUnfinishedOpeningIsNoticedOnlyAfterItsProcessEnded()
    {
        var mark = new OpeningMark(new AppFolder(_home));
        Assert.False(mark.WasLeft());
        mark.Make();
        Assert.False(mark.WasLeft());
        File.WriteAllText(Path.Combine(_home, "opening.txt"), "2147483646");
        Assert.True(mark.WasLeft());
        mark.Clear();
        Assert.False(mark.WasLeft());
    }

    [Fact]
    public void SettingsArePrivateFromTheStart()
    {
        if (OperatingSystem.IsWindows()) return;
        var folder = new AppFolder(Path.Combine(_home, "new"));
        folder.Write("connections.json", [], StoreJson.Default.ListConnection);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder.Root));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(folder.Root, "connections.json")));
    }

    [Fact]
    public async Task ATwinWithAnotherNestedHeaderIsLeftAlone()
    {
        static FakeLine.Stored Twin(string tenant) => FakeLine.Dead(1, "billing", null, new() { ["ctx"] = new Dictionary<string, object?> { ["tenant"] = Encoding.UTF8.GetBytes(tenant) } });
        var server = new FakeRabbit().WithFailures(0);
        server.Line.Queues["billing.failed"].AddRange([Twin("a"), Twin("b")]);
        var bus = server.Bus();
        var failed = await Failed(bus);
        var shown = await bus.Peek(failed, Shelf.DeadLetters, 0, 10, default);
        server.Line.Queues["billing.failed"].RemoveAt(0);
        Assert.Equal(new BatchOutcome(0, 1, 0, ""), await bus.Delete(failed, Shelf.DeadLetters, [shown[0].Key], new Quiet(), default));
        Assert.Single(server.Line.Queues["billing.failed"]);
    }

    [Fact]
    public async Task ALostRabbitConnectionSaysWhichMessagesAreUnsure()
    {
        var server = new FakeRabbit().WithFailures(5);
        var failed = await Failed(server.Bus());
        var shown = await server.Bus().Peek(failed, Shelf.DeadLetters, 0, 10, default);
        var broken = new RabbitBus(RabbitAddress.Parse("http://localhost:15672", "shop", "/"), "right", server, new BreakingLine(server.Line));
        var plan = Plan(broken, new ActionPlan(PlanAction.Resend, failed, Shelf.DeadLetters, 5, [], ""), shown.Select(m => m.Key));
        await plan.RunCommand.ExecuteAsync(null);
        Assert.Equal("Some may have been resent", plan.ResultTitle);
        Assert.Contains("may not have finished the last 5 messages", plan.ResultText);
    }

    private static async Task<BusEntity> Failed(RabbitBus bus) => (await bus.ListEntities(null, default)).Single(e => e is { Name: "billing.failed", Kind: EntityKind.Queue });

    private sealed class BreakingLine(FakeLine inner) : IRabbitLine
    {
        public async Task<IRabbitHold> Hold(BusEntity queue, int most, IReadOnlyCollection<long>? wanted, CancellationToken cancel) => new BreakingHold(await inner.Hold(queue, most, wanted, cancel));
        public Task<IReadOnlyList<Delivery>> Publish(IReadOnlyList<Parcel> parcels) => inner.Publish(parcels);
        public Task<long> Count(BusEntity queue, CancellationToken cancel) => inner.Count(queue, cancel);
    }

    private sealed class BreakingHold(IRabbitHold inner) : IRabbitHold
    {
        public IReadOnlyList<HeldMessage> Messages => inner.Messages;
        public Task Remove(IReadOnlyList<HeldMessage> messages) => throw new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "End of stream"));
        public Task Settle() => inner.Settle();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task SendAgainKeepsItsCountWhenTheUnlockEnds()
    {
        var clock = new Clock();
        var copies = new Copies(new AppFolder(_home), new Keys(), clock, "shop");
        var queue = new BusEntity(EntityKind.Queue, "refunds");
        using (var batch = copies.Begin(new CopyHeader(queue, Shelf.DeadLetters, PlanAction.Delete)))
        {
            for (var i = 0; i < 4; i++) await batch.Keep(["""{"Body":"e30=","Subject":"s","CorrelationId":"","SessionId":"","ContentType":"","Properties":{}}"""u8.ToArray()]);
            batch.Finish(4);
        }
        var writeLock = new WriteLock(clock);
        writeLock.Open();
        var outcome = await copies.SendAgain(new GuardedBus(new SampleBus(clock), writeLock), copies.List()[0], queue, new Quiet(() => clock.Now += TimeSpan.FromMinutes(6)), default);
        Assert.Equal((2, 2), (outcome.Done, copies.List()[0].Left));
        Assert.Contains("read-only", outcome.Problem);
    }

    private sealed class Admin : ServiceBusAdministrationClient;

    private sealed class Receiver(Func<int, IReadOnlyList<ServiceBusReceivedMessage>> next) : ServiceBusReceiver
    {
        private int _turn;
        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(int most, TimeSpan? wait = null, CancellationToken cancel = default)
        {
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult(next(_turn++));
        }
        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancel = default) => Task.CompletedTask;
        public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? changes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Sender(Func<CancellationToken, Task> send) : ServiceBusSender
    {
        public override Task SendMessagesAsync(IEnumerable<ServiceBusMessage> messages, CancellationToken cancel = default) => messages.Any() ? send(cancel) : Task.CompletedTask;
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Client(Receiver receiver, Sender sender) : ServiceBusClient
    {
        public override ServiceBusReceiver CreateReceiver(string queue, ServiceBusReceiverOptions options) => receiver;
        public override ServiceBusSender CreateSender(string queue) => sender;
    }

    private static AzureBus Azure(Func<int, IReadOnlyList<ServiceBusReceivedMessage>> next, Func<CancellationToken, Task>? send = null) =>
        (AzureBus)typeof(AzureBus).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)[0].Invoke([new Client(new Receiver(next), new Sender(send ?? (_ => Task.CompletedTask))), new Admin(), true]);

    private static ServiceBusReceivedMessage[] Messages(int from, int count) =>
        [.. Enumerable.Range(from, count).Select(i => ServiceBusModelFactory.ServiceBusReceivedMessage(BinaryData.FromString("{}"), messageId: $"m{i}", sequenceNumber: i, lockTokenGuid: Guid.NewGuid()))];

    private static PlanViewModel Plan(IBus bus, ActionPlan plan, IEnumerable<long> sequences)
    {
        var writeLock = new WriteLock(TimeProvider.System);
        writeLock.Open();
        return new PlanViewModel("shop", plan, [.. sequences], [], new GuardedBus(bus, writeLock), writeLock);
    }

    private static IEnumerable<long> Up(int count) => Enumerable.Range(1, count).Select(i => (long)i);

    [Fact]
    public async Task ALostConnectionKeepsTheCountOfDeletedMessages()
    {
        var plan = Plan(Azure(turn => turn == 0 ? Messages(1, 100) : throw new ServiceBusException("lost", ServiceBusFailureReason.ServiceCommunicationProblem)), ActionPlan.Delete(Billing, 500), Up(500));
        await plan.RunCommand.ExecuteAsync(null);
        Assert.Equal("100 messages deleted", plan.ResultTitle);
    }

    [Fact]
    public async Task StopLetsASendFinishSoNothingGoesOutTwice()
    {
        PlanViewModel plan = null!;
        plan = Plan(Azure(turn => turn == 0 ? Messages(1, 100) : [], async cancel =>
        {
            plan.StopCommand.Execute(null);
            await Task.Delay(50, cancel);
        }), ActionPlan.Resend(Billing, 100, [Billing]), Up(100));
        await plan.RunCommand.ExecuteAsync(null);
        Assert.Equal("100 messages resent", plan.ResultTitle);
    }

    [Fact]
    public async Task ALostAnswerSaysMessagesMayHaveGoneOut()
    {
        var plan = Plan(Azure(turn => turn == 0 ? Messages(1, 100) : [], _ => throw new ServiceBusException("No answer in time.", ServiceBusFailureReason.ServiceTimeout)), ActionPlan.Resend(Billing, 100, [Billing]), Up(100));
        await plan.RunCommand.ExecuteAsync(null);
        Assert.Equal("Some may have been resent", plan.ResultTitle);
        Assert.Contains("Up to 100 messages may have gone out", plan.ResultText);
    }

    [Fact]
    public async Task AMessageOutOfReachIsNotCalledGone()
    {
        var turns = 0;
        var bus = Azure(turn => Messages((turns = turn) < 3 ? 1 + turn * 100 : 1, 100));
        bus.Patience = TimeSpan.FromSeconds(2);
        var plan = Plan(bus, ActionPlan.Delete(Billing, 1), [500]);
        await plan.RunCommand.ExecuteAsync(null);
        Assert.InRange(turns, 4, 6);
        Assert.Contains("couldn’t reach 1 message", plan.ResultText);
        Assert.DoesNotContain("already gone", plan.ResultText);
    }
}

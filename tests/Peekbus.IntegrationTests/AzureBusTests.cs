using System.Transactions;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Networks;
using Peekbus.Features.Bus;
using Peekbus.Features.Export;
using Peekbus.Features.Import;
using Peekbus.Features.Messages;
using Testcontainers.MsSql;
using Testcontainers.ServiceBus;

namespace Peekbus.IntegrationTests;

public sealed class Emulator : IAsyncLifetime
{
    private const int AdministrationPort = 5300;
    private const string DatabaseAlias = "database";
    private const string DatabasePassword = "Peekbus-Test-1!";
    internal static readonly string? Real = Environment.GetEnvironmentVariable("PEEKBUS_TEST_NAMESPACE") is { Length: > 0 } real ? real : null;
    internal static readonly bool UsesWebSockets = Real is not null && Environment.GetEnvironmentVariable("PEEKBUS_TEST_WEBSOCKETS") == "1";
    private readonly INetwork? _network;
    private readonly MsSqlContainer? _database;
    private readonly ServiceBusContainer? _container;

    public Emulator()
    {
        if (Real is not null) return;
        _network = new NetworkBuilder().Build();
        _database = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").WithNetwork(_network).WithNetworkAliases(DatabaseAlias).WithPassword(DatabasePassword).Build();
        _container = new ServiceBusBuilder("mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1")
            .WithAcceptLicenseAgreement(true).WithMsSqlContainer(_network, _database, DatabaseAlias, DatabasePassword).WithPortBinding(AdministrationPort, true).Build();
    }

    public ServiceBusClient Client() => new(Messaging, new ServiceBusClientOptions { TransportType = UsesWebSockets ? ServiceBusTransportType.AmqpWebSockets : ServiceBusTransportType.AmqpTcp });
    public string Messaging => Real ?? _container!.GetConnectionString();
    public string Administration => Real ?? $"Endpoint=sb://{_container!.Hostname}:{_container.GetMappedPublicPort(AdministrationPort)};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

    public async ValueTask InitializeAsync()
    {
        if (_container is not null) await _container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is null) return;
        await _container.DisposeAsync();
        await _database!.DisposeAsync();
        await _network!.DisposeAsync();
    }
}

public sealed class AzureBusTests(Emulator emulator) : IClassFixture<Emulator>
{
    private static readonly Progress<int> Quiet = new();
    private readonly ServiceBusAdministrationClient _admin = new(emulator.Administration);

    private sealed class Steps(List<Listing> seen) : IProgress<Listing>
    {
        public void Report(Listing step) => seen.Add(step);
    }

    private static string Name(string prefix) => $"{prefix}-{Guid.NewGuid().ToString("N")[..8]}";
    private AzureBus Bus() => AzureBus.FromConnectionString(emulator.Messaging, emulator.Administration, Emulator.UsesWebSockets);

    private async Task<BusEntity> DeadQueue(int count)
    {
        var name = Name("capture");
        await _admin.CreateQueueAsync(name);
        await Kill(new BusEntity(EntityKind.Queue, name), name, count);
        return new BusEntity(EntityKind.Queue, name);
    }

    private async Task Kill(BusEntity entity, string sendTo, int count)
    {
        await using var client = emulator.Client();
        await using var sender = client.CreateSender(sendTo);
        await sender.SendMessagesAsync(Enumerable.Range(0, count).Select(i => new ServiceBusMessage($$"""{"order":{{i}}}""")
            { MessageId = $"m{i}", Subject = "OrderPlaced", CorrelationId = $"c{i}", ApplicationProperties = { ["Source"] = "test" } }));
        await using var receiver = entity.Kind == EntityKind.Queue ? client.CreateReceiver(entity.Name) : client.CreateReceiver(entity.Topic, entity.Name);
        for (var left = count; left > 0;)
            foreach (var message in await receiver.ReceiveMessagesAsync(left, TimeSpan.FromSeconds(10)))
            {
                await receiver.DeadLetterMessageAsync(message, "PaymentTimeout", "No answer");
                left--;
            }
    }

    [Fact]
    public async Task Lists_queues_topics_and_subscriptions()
    {
        var (queue, topic) = (Name("q"), Name("t"));
        await _admin.CreateQueueAsync(queue);
        await _admin.CreateTopicAsync(topic);
        await _admin.CreateSubscriptionAsync(topic, "billing");
        await using var bus = Bus();
        var steps = new List<Listing>();
        await bus.Check(default);
        var entities = await bus.ListEntities(new Steps(steps), default);
        Assert.Contains(steps[0].Entities, e => e.Kind == EntityKind.Topic && e.Name == topic);
        Assert.DoesNotContain(steps[0].Entities, e => e.Kind == EntityKind.Subscription);
        Assert.Equal(entities.Select(e => e.Key), (await bus.ListEntities(null, default)).Select(e => e.Key));
        Assert.Contains(entities, e => e.Kind == EntityKind.Queue && e.Name == queue);
        Assert.Contains(entities, e => e.Kind == EntityKind.Topic && e.Name == topic);
        Assert.Contains(entities, e => e.Key == $"{topic}/billing");
    }

    [Fact]
    public async Task Counts_messages_the_emulator_does_not_count()
    {
        var queue = await DeadQueue(7);
        await using var bus = Bus();
        var listed = (await bus.ListEntities(null, default)).Single(e => e.Key == queue.Key);
        Assert.Equal((0, 7), (listed.Active, listed.DeadLetters));
    }

    [Fact]
    public async Task Peeking_reads_details_and_changes_nothing()
    {
        var queue = await DeadQueue(5);
        await using var bus = Bus();
        var first = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        var second = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        Assert.Equal(5, first.Count);
        Assert.Equal(first.Select(m => m.Sequence), second.Select(m => m.Sequence));
        Assert.Equal(first[0].DeliveryCount, second[0].DeliveryCount);
        Assert.Equal(("PaymentTimeout", "No answer", "OrderPlaced", "c0"), (first[0].DeadLetterReason, first[0].DeadLetterDescription, first[0].Subject, first[0].CorrelationId));
        Assert.Equal("Source", Assert.Single(first[0].Properties).Name);
    }

    [Fact]
    public async Task Live_adds_new_messages_and_dead_letters_in_any_order()
    {
        var name = Name("live");
        await _admin.CreateQueueAsync(name);
        await using var client = emulator.Client();
        await using var sender = client.CreateSender(name);
        foreach (var id in new[] { "first", "second" }) await sender.SendMessageAsync(new ServiceBusMessage("{}") { MessageId = id });
        await using var bus = Bus();
        var messages = new MessagesViewModel();
        messages.Attach(bus);
        var entity = await bus.Recount(new BusEntity(EntityKind.Queue, name), default);
        await messages.Open(entity, Shelf.Active, MessageFilter.None);
        messages.ToggleLive();
        await sender.SendMessageAsync(new ServiceBusMessage("{}") { MessageId = "third" });
        await messages.CatchUp();
        Assert.Equal(["third", "second", "first"], messages.Rows.Select(r => r.Message.MessageId));
        await using var receiver = client.CreateReceiver(name);
        var held = new List<ServiceBusReceivedMessage>();
        while (held.Count < 3) held.Add(await receiver.ReceiveMessageAsync());
        await receiver.DeadLetterMessageAsync(held.Single(m => m.MessageId == "second"));
        await messages.Open(await bus.Recount(entity, default), Shelf.DeadLetters, MessageFilter.None);
        Assert.Equal("second", Assert.Single(messages.Rows).Message.MessageId);
        foreach (var id in new[] { "first", "third" }) await receiver.DeadLetterMessageAsync(held.Single(m => m.MessageId == id));
        for (var i = 0; i < 60 && messages.Rows.Count < 3; i++)
        {
            await messages.CatchUp();
            if (i > 5) await Task.Delay(500);
        }
        Assert.True(messages.IsLive, messages.Problem);
        Assert.Equal(["third", "second", "first"], messages.Rows.Select(r => r.Message.MessageId));
        Assert.Equal(["third", "first"], messages.Rows.Where(r => r.IsNew).Select(r => r.Message.MessageId));
    }

    [Fact]
    public async Task Reading_back_starts_at_the_newest_message()
    {
        var queue = await DeadQueue(90);
        await using var bus = Bus();
        var all = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        var newest = await bus.PeekBack(queue, Shelf.DeadLetters, long.MaxValue, 50, default);
        Assert.Equal(all.TakeLast(newest!.Count).Select(m => m.Sequence), newest.Select(m => m.Sequence));
        Assert.True(newest.Count >= 50);
        var older = await bus.PeekBack(queue, Shelf.DeadLetters, newest[0].Sequence, 250, default);
        Assert.Equal(all.Select(m => m.Sequence), older!.Concat(newest).Select(m => m.Sequence));
    }

    [Fact]
    public async Task Resending_moves_only_the_chosen_messages_in_order()
    {
        var queue = await DeadQueue(8);
        await using var bus = Bus();
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        var chosen = new[] { dead[1], dead[4], dead[6] };
        var edits = new Dictionary<long, string> { [dead[4].Sequence] = """{"order":"fixed"}""" };
        var outcome = await bus.Resend(queue, Shelf.DeadLetters, [.. chosen.Select(m => m.Sequence)], new ResendOptions(false, edits), Quiet, default);
        Assert.True(outcome.IsClean, outcome.ToString());
        Assert.Equal(3, outcome.Done);
        var active = await bus.Peek(queue, Shelf.Active, 0, 100, default);
        Assert.Equal(["""{"order":1}""", """{"order":"fixed"}""", """{"order":6}"""], active.Select(m => m.Text));
        Assert.All(active, m => Assert.DoesNotContain(m.MessageId, dead.Select(d => d.MessageId)));
        Assert.All(active, m => Assert.Equal("", m.DeadLetterReason));
        var left = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        Assert.Equal(dead.Except(chosen).Select(m => m.Sequence), left.Select(m => m.Sequence).Order());
    }

    [Fact]
    public async Task Resending_can_go_to_another_queue_or_topic()
    {
        var queue = await DeadQueue(4);
        var (other, topic) = (Name("other"), Name("topic"));
        await _admin.CreateQueueAsync(other);
        await _admin.CreateTopicAsync(topic);
        await _admin.CreateSubscriptionAsync(topic, "audit");
        await using var bus = Bus();
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        var edits = new Dictionary<long, string> { [dead[1].Sequence] = """{"order":"fixed"}""" };
        var target = new BusEntity(EntityKind.Queue, other);
        Assert.Equal(new BatchOutcome(2, 0, 0, ""), await bus.Resend(queue, Shelf.DeadLetters, [dead[0].Sequence, dead[1].Sequence], new ResendOptions(false, edits) { Target = target }, Quiet, default));
        Assert.Equal(new BatchOutcome(1, 0, 0, ""), await bus.Resend(queue, Shelf.DeadLetters, [dead[2].Sequence], ResendOptions.Default with { Target = new BusEntity(EntityKind.Topic, topic) }, Quiet, default));
        Assert.Equal(["""{"order":0}""", """{"order":"fixed"}"""], (await bus.Peek(target, Shelf.Active, 0, 100, default)).Select(m => m.Text));
        Assert.Single(await bus.Peek(new BusEntity(EntityKind.Subscription, "audit", topic), Shelf.Active, 0, 100, default));
        Assert.Empty(await bus.Peek(queue, Shelf.Active, 0, 100, default));
        Assert.Equal([dead[3].Sequence], (await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default)).Select(m => m.Sequence));
    }

    [Fact]
    public async Task Resending_from_a_subscription_goes_through_its_topic()
    {
        var topic = Name("orders");
        await _admin.CreateTopicAsync(topic);
        await _admin.CreateSubscriptionAsync(topic, "billing");
        var billing = new BusEntity(EntityKind.Subscription, "billing", topic);
        await Kill(billing, topic, 1);
        await _admin.CreateSubscriptionAsync(topic, "audit");
        await using var bus = Bus();
        var dead = await bus.Peek(billing, Shelf.DeadLetters, 0, 10, default);
        var outcome = await bus.Resend(billing, Shelf.DeadLetters, [dead[0].Sequence], new ResendOptions(true, new Dictionary<long, string>()), Quiet, default);
        Assert.True(outcome.IsClean, outcome.ToString());
        Assert.Equal("m0", Assert.Single(await bus.Peek(billing, Shelf.Active, 0, 10, default)).MessageId);
        Assert.Single(await bus.Peek(new BusEntity(EntityKind.Subscription, "audit", topic), Shelf.Active, 0, 10, default));
    }

    [Fact]
    public async Task The_first_few_are_seen_coming_back()
    {
        var queue = await DeadQueue(12);
        await using var bus = Bus();
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        var ids = dead.Take(5).ToDictionary(m => m.Sequence, _ => Guid.NewGuid().ToString("N"));
        var few = new Peekbus.Features.Plans.FirstFew(bus, queue, ids.Values);
        await few.Prepare(default);
        Assert.Equal(new BatchOutcome(5, 0, 0, ""), await bus.Resend(queue, Shelf.DeadLetters, ids.Keys, ResendOptions.Default with { NewIds = ids }, Quiet, default));
        await few.Look(default);
        Assert.StartsWith("5 of 5 are still waiting", few.Text);
        await using var client = emulator.Client();
        await using var receiver = client.CreateReceiver(queue.Name);
        for (var i = 0; i < 5; i++)
        {
            var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(10));
            if (i < 2) await receiver.DeadLetterMessageAsync(message);
            else await receiver.CompleteMessageAsync(message);
        }
        await few.Look(default);
        Assert.Equal(("2 of 5 came back as dead letters.", true, true, false), (few.Text, few.HasProblem, few.IsOver, few.IsFine));
    }

    [Fact]
    public async Task Originals_that_lost_their_lock_are_removed_afterwards()
    {
        var name = Name("lost");
        await _admin.CreateQueueAsync(new CreateQueueOptions(name) { LockDuration = TimeSpan.FromSeconds(5) });
        var queue = new BusEntity(EntityKind.Queue, name);
        await Kill(queue, name, 20);
        await using var bus = Bus();
        bus.BeforeRemoving = () => Task.Delay(TimeSpan.FromSeconds(7));
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        Assert.Equal(new BatchOutcome(12, 0, 0, ""), await bus.Resend(queue, Shelf.DeadLetters, [.. dead.Take(12).Select(m => m.Sequence)], ResendOptions.Default, Quiet, default));
        Assert.Equal((8, 12), ((await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default)).Count, (await bus.Peek(queue, Shelf.Active, 0, 100, default)).Count));
    }

    [Fact]
    public async Task Messages_deep_in_a_subscription_go_slowly_and_the_first_few_are_followed()
    {
        var (topic, name) = (Name("topic"), Name("sub"));
        await _admin.CreateTopicAsync(topic);
        await _admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(topic, name) { LockDuration = TimeSpan.FromSeconds(5) });
        await using var client = emulator.Client();
        await using var sender = client.CreateSender(topic);
        await sender.SendMessagesAsync(Enumerable.Range(0, 300).Select(i => new ServiceBusMessage($"{i}")));
        await using var receiver = client.CreateReceiver(topic, name);
        for (var left = 300; left > 0;)
            foreach (var message in await receiver.ReceiveMessagesAsync(Math.Min(left, 30), TimeSpan.FromSeconds(10)))
            {
                await receiver.DeadLetterMessageAsync(message);
                left--;
            }
        await using var bus = Bus();
        var place = (await bus.ListEntities(null, default)).Single(e => e.Kind == EntityKind.Subscription && e.Name == name);
        var dead = new List<BusMessage>();
        while (await bus.Peek(place, Shelf.DeadLetters, dead.Count == 0 ? 0 : dead[^1].Sequence + 1, 250, default) is { Count: > 0 } page) dead.AddRange(page);
        var chosen = dead.Skip(220).Select(m => m.Sequence).ToList();
        var ids = chosen.Take(5).ToDictionary(s => s, _ => Guid.NewGuid().ToString("N"));
        var few = new Peekbus.Features.Plans.FirstFew(bus, place, ids.Values);
        await few.Prepare(default);
        Assert.Equal(new BatchOutcome(5, 0, 0, ""), await bus.Resend(place, Shelf.DeadLetters, ids.Keys, ResendOptions.Default with { NewIds = ids }, Quiet, default));
        await few.Look(default);
        Assert.StartsWith("5 of 5 are still waiting", few.Text);
        Assert.Equal(new BatchOutcome(75, 0, 0, ""), await bus.Resend(place, Shelf.DeadLetters, chosen[5..], ResendOptions.Default with { PerSecond = 5 }, Quiet, default));
        Assert.Equal((220, 80), ((await bus.Peek(place, Shelf.DeadLetters, 0, 250, default)).Count, (await bus.Peek(place, Shelf.Active, 0, 250, default)).Count));
    }

    [Fact]
    public async Task A_slow_resend_outlives_the_message_locks()
    {
        var name = Name("slow");
        await _admin.CreateQueueAsync(new CreateQueueOptions(name) { LockDuration = TimeSpan.FromSeconds(5) });
        var queue = new BusEntity(EntityKind.Queue, name);
        await Kill(queue, name, 60);
        await using var bus = Bus();
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        var chosen = dead.Skip(20).Where((_, i) => i % 2 == 0).Select(m => m.Sequence).ToList();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var outcome = await bus.Resend(queue, Shelf.DeadLetters, chosen, ResendOptions.Default with { PerSecond = 1 }, Quiet, default);
        Assert.Equal(new BatchOutcome(20, 0, 0, ""), outcome);
        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds, 18, 90);
        Assert.Equal(20, (await bus.Peek(queue, Shelf.Active, 0, 100, default)).Count);
        Assert.Equal(dead.Select(m => m.Sequence).Except(chosen), (await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default)).Select(m => m.Sequence).Order());
    }

    [Fact]
    public async Task Edited_properties_keep_their_type()
    {
        var name = Name("properties");
        await _admin.CreateQueueAsync(name);
        await using var client = emulator.Client();
        await client.CreateSender(name).SendMessageAsync(new ServiceBusMessage("body") { ApplicationProperties = { ["tenant"] = "a", ["part"] = 5, ["rate"] = 1.5m, ["vip"] = false, ["kept"] = 7L } });
        await using (var receiver = client.CreateReceiver(name)) await receiver.DeadLetterMessageAsync(await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(10)));
        var queue = new BusEntity(EntityKind.Queue, name);
        await using var bus = Bus();
        var dead = Assert.Single(await bus.Peek(queue, Shelf.DeadLetters, 0, 10, default));
        var values = new Dictionary<string, string> { ["tenant"] = "b", ["part"] = "6", ["rate"] = "2.25", ["vip"] = "true" };
        var outcome = await bus.Resend(queue, Shelf.DeadLetters, [dead.Sequence], ResendOptions.Default with { EditedProperties = new Dictionary<long, IReadOnlyDictionary<string, string>> { [dead.Sequence] = values } }, Quiet, default);
        Assert.True(outcome.IsClean, outcome.ToString());
        var back = Assert.Single(await bus.Peek(queue, Shelf.Active, 0, 10, default));
        Assert.Equal([("kept", 7L), ("part", 6), ("rate", 2.25m), ("tenant", "b"), ("vip", (object)true)], back.Properties.OrderBy(p => p.Name).Select(p => (p.Name, p.Raw!)));
    }

    [Fact]
    public async Task Compressed_messages_show_their_text_and_stay_compressed()
    {
        var name = Name("packed");
        await _admin.CreateQueueAsync(name);
        await using var client = emulator.Client();
        await client.CreateSender(name).SendMessagesAsync(Enumerable.Range(0, 2).Select(i => new ServiceBusMessage(Packed.Pack(System.Text.Encoding.UTF8.GetBytes($$"""{"order":{{i}}}""")))));
        await using (var receiver = client.CreateReceiver(name))
            for (var i = 0; i < 2; i++) await receiver.DeadLetterMessageAsync(await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(10)));
        var queue = new BusEntity(EntityKind.Queue, name);
        await using var bus = Bus();
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 10, default);
        Assert.Equal(["""{"order":0}""", """{"order":1}"""], dead.Select(m => m.Text));
        Assert.Equal(2, (await bus.Resend(queue, Shelf.DeadLetters, [.. dead.Select(m => m.Sequence)], new ResendOptions(false, new Dictionary<long, string> { [dead[0].Sequence] = "fixed" }), Quiet, default)).Done);
        var back = await bus.Peek(queue, Shelf.Active, 0, 10, default);
        Assert.Equal(["fixed", """{"order":1}"""], back.Select(m => m.Text));
        Assert.All(back, m => Assert.True(m.IsPacked));
        Assert.True(Packed.Is((await client.CreateReceiver(name).PeekMessageAsync()).Body));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Deferred_messages_can_be_resent_and_deleted(bool hasSessions)
    {
        var name = Name("deferred");
        await _admin.CreateQueueAsync(new CreateQueueOptions(name) { RequiresSession = hasSessions });
        await using var client = emulator.Client();
        await client.CreateSender(name).SendMessagesAsync(Enumerable.Range(0, 6).Select(i => new ServiceBusMessage($"body {i}") { MessageId = $"m{i}", SessionId = hasSessions ? $"s{i % 2}" : null }));
        for (var i = 0; i < (hasSessions ? 2 : 1); i++)
        {
            await using ServiceBusReceiver receiver = hasSessions ? await client.AcceptSessionAsync(name, $"s{i}") : client.CreateReceiver(name);
            for (var left = hasSessions ? 3 : 6; left > 0;)
                foreach (var message in await receiver.ReceiveMessagesAsync(left, TimeSpan.FromSeconds(10)))
                {
                    left--;
                    if (message.MessageId == "m5") await receiver.AbandonMessageAsync(message);
                    else await receiver.DeferMessageAsync(message);
                }
        }
        var queue = new BusEntity(EntityKind.Queue, name) { RequiresSession = hasSessions };
        await using var bus = Bus();
        var all = await bus.Peek(queue, Shelf.Active, 0, 10, default);
        Assert.Equal(["m0", "m1", "m2", "m3", "m4"], all.Where(m => m.IsDeferred).Select(m => m.MessageId));
        long Of(string id) => all.Single(m => m.MessageId == id).Sequence;
        Assert.Equal((2, 2, ""), await bus.Delete(queue, Shelf.Active, [Of("m0"), Of("m1"), Of("m5"), 999_999], Quiet, default) is var gone ? (gone.Done, gone.NotFound, gone.Problem) : default);
        var outcome = await bus.Resend(queue, Shelf.Active, [Of("m2"), Of("m3")], new ResendOptions(true, new Dictionary<long, string> { [Of("m2")] = "fixed" }), Quiet, default);
        Assert.True(outcome.IsClean, outcome.ToString());
        KeepCopies fails = _ => throw new CopyFailedException("The disk is full.");
        Assert.Equal((0, "The disk is full."), await bus.Delete(queue, Shelf.Active, [Of("m4")], fails, Quiet, default) is var kept ? (kept.Done, kept.Problem) : default);
        var after = await bus.Peek(queue, Shelf.Active, 0, 10, default);
        Assert.Equal([("m2", "fixed", false), ("m3", "body 3", false), ("m4", "body 4", true), ("m5", "body 5", false)], after.Select(m => (m.MessageId, m.Text, m.IsDeferred)).Order());
    }

    [Fact]
    public async Task A_deferred_dead_letter_can_be_deleted()
    {
        var queue = await DeadQueue(3);
        await using (var client = emulator.Client())
        await using (var receiver = client.CreateReceiver(queue.Name, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter }))
            await receiver.DeferMessageAsync(await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(10)));
        await using var bus = Bus();
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 10, default);
        Assert.Equal(1, dead.Count(m => m.IsDeferred));
        Assert.Equal(new BatchOutcome(3, 0, 0, ""), await bus.Delete(queue, Shelf.DeadLetters, [.. dead.Select(m => m.Sequence)], Quiet, default));
        Assert.Empty(await bus.Peek(queue, Shelf.DeadLetters, 0, 10, default));
    }

    [Fact]
    public async Task A_queue_that_forwards_does_not_stop_the_listing()
    {
        string[] names = [Name("from"), Name("to")];
        await _admin.CreateQueueAsync(names[1]);
        await _admin.CreateQueueAsync(new CreateQueueOptions(names[0]) { ForwardTo = names[1] });
        await using var bus = Bus();
        var from = (await bus.ListEntities(null, default)).Single(e => e.Name == names[0]);
        Assert.Equal(names[1], from.ForwardsTo);
        Assert.Empty(await bus.Peek(from, Shelf.Active, 0, 10, default));
        Assert.Empty(await bus.Peek(from, Shelf.NotDelivered, 0, 10, default));
    }

    [Fact]
    public async Task Undelivered_messages_of_a_transaction_can_be_sent_on()
    {
        Assert.SkipWhen(Emulator.Real is null, "Set PEEKBUS_TEST_NAMESPACE to a throwaway namespace. The emulator can't turn a queue off for sending.");
        string[] names = [Name("work"), Name("result")];
        foreach (var name in names) await _admin.CreateQueueAsync(name);
        await using (var client = emulator.Client()) await client.CreateSender(names[0]).SendMessageAsync(new ServiceBusMessage("work"));
        await using var worker = new ServiceBusClient(emulator.Messaging, new ServiceBusClientOptions { EnableCrossEntityTransactions = true, TransportType = Emulator.UsesWebSockets ? ServiceBusTransportType.AmqpWebSockets : ServiceBusTransportType.AmqpTcp });
        var receiver = worker.CreateReceiver(names[0]);
        var work = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(20));
        var sender = worker.CreateSender(names[1]);
        var result = (await _admin.GetQueueAsync(names[1])).Value;
        using (var together = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await receiver.CompleteMessageAsync(work);
            for (var i = 0; i < 3; i++) await sender.SendMessageAsync(new ServiceBusMessage($"body {i}") { ApplicationProperties = { ["tenant"] = "a" } });
            result.Status = EntityStatus.SendDisabled;
            using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled)) result = (await _admin.UpdateQueueAsync(result)).Value;
            together.Complete();
        }
        await using var bus = Bus();
        BusEntity? stuck = null;
        for (var tries = 0; stuck is null && tries < 60; tries++)
        {
            await Task.Delay(1000);
            stuck = (await bus.ListEntities(null, default)).FirstOrDefault(e => e.Name == names[0] && e.NotDelivered == 3);
        }
        Assert.NotNull(stuck);
        var messages = await bus.Peek(stuck, Shelf.NotDelivered, 0, 10, default);
        Assert.All(messages, m => Assert.Equal(names[1], m.GoingTo));
        Assert.DoesNotContain("TrackingId", messages[0].Error);
        Assert.Single(messages.Select(m => m.Error).Distinct());
        result.Status = EntityStatus.Active;
        await _admin.UpdateQueueAsync(result);
        var end = new BusEntity(EntityKind.Queue, names[1]);
        Assert.Equal(new BatchOutcome(1, 0, 0, ""), await bus.Resend(stuck, Shelf.NotDelivered, [messages[0].Sequence], ResendOptions.Default with { Target = end }, Quiet, default));
        Assert.Equal(new BatchOutcome(1, 0, 0, ""), await bus.Delete(stuck, Shelf.NotDelivered, [messages[1].Sequence], Quiet, default));
        Assert.Equal(new BatchOutcome(1, 0, 0, ""), await bus.Purge(stuck, Shelf.NotDelivered, Quiet, default));
        var arrived = Assert.Single(await bus.Peek(end, Shelf.Active, 0, 10, default));
        Assert.Equal((messages[0].Text, "", "tenant"), (arrived.Text, arrived.GoingTo, Assert.Single(arrived.Properties).Name));
        Assert.Empty(await bus.Peek(stuck, Shelf.NotDelivered, 0, 10, default));
    }

    [Fact]
    public async Task A_failed_forward_becomes_a_dead_letter_that_says_where_it_was_going()
    {
        Assert.SkipWhen(Emulator.Real is null, "Set PEEKBUS_TEST_NAMESPACE to a throwaway namespace. The emulator doesn't say where the message was going.");
        string[] names = [Name("from"), Name("to")];
        await _admin.CreateQueueAsync(names[1]);
        await _admin.CreateQueueAsync(new CreateQueueOptions(names[0]) { ForwardTo = names[1] });
        await _admin.DeleteQueueAsync(names[1]);
        await using var client = emulator.Client();
        await client.CreateSender(names[0]).SendMessageAsync(new ServiceBusMessage("body"));
        await using var bus = Bus();
        IReadOnlyList<BusMessage> dead = [];
        for (var tries = 0; dead.Count == 0 && tries < 30; tries++)
        {
            await Task.Delay(1000);
            dead = await bus.Peek(new BusEntity(EntityKind.Queue, names[0]), Shelf.DeadLetters, 0, 10, default);
        }
        Assert.Equal(names[1], Assert.Single(dead).GoingTo);
    }

    [Fact]
    public async Task Deleting_reports_messages_that_are_already_gone()
    {
        var queue = await DeadQueue(4);
        await using var bus = Bus();
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 10, default);
        var outcome = await bus.Delete(queue, Shelf.DeadLetters, [dead[0].Sequence, 999_999], Quiet, default);
        Assert.Equal((1, 1), (outcome.Done, outcome.NotFound));
        Assert.Equal(3, (await bus.Peek(queue, Shelf.DeadLetters, 0, 10, default)).Count);
    }

    [Fact]
    public async Task Purging_empties_only_the_chosen_shelf()
    {
        var queue = await DeadQueue(150);
        await using (var client = emulator.Client())
            await client.CreateSender(queue.Name).SendMessageAsync(new ServiceBusMessage("alive"));
        await using var bus = Bus();
        Assert.Equal(new BatchOutcome(150, 0, 0, ""), await bus.Purge(queue, Shelf.DeadLetters, Quiet, default));
        Assert.Empty(await bus.Peek(queue, Shelf.DeadLetters, 0, 10, default));
        Assert.Single(await bus.Peek(queue, Shelf.Active, 0, 10, default));
    }

    [Fact]
    public async Task Purging_says_when_messages_are_left()
    {
        var queue = await DeadQueue(5);
        await using var client = emulator.Client();
        await using var other = client.CreateReceiver(queue.Name, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        var held = await other.ReceiveMessageAsync(TimeSpan.FromSeconds(10));
        await using var bus = Bus();
        var outcome = await bus.Purge(queue, Shelf.DeadLetters, Quiet, default);
        Assert.Equal((4, false), (outcome.Done, outcome.IsClean));
        await other.AbandonMessageAsync(held);
        outcome = await bus.Purge(queue, Shelf.DeadLetters, Quiet, default);
        Assert.Equal((1, true), (outcome.Done, outcome.IsClean));
    }

    [Fact]
    public async Task Purging_a_queue_with_sessions_empties_every_session()
    {
        var name = Name("q");
        await _admin.CreateQueueAsync(new CreateQueueOptions(name) { RequiresSession = true });
        await using (var client = emulator.Client())
            await client.CreateSender(name).SendMessagesAsync(Enumerable.Range(0, 12).Select(i => new ServiceBusMessage("hi") { SessionId = $"s{i % 3}" }));
        var queue = new BusEntity(EntityKind.Queue, name) { RequiresSession = true };
        await using var bus = Bus();
        Assert.Equal(new BatchOutcome(12, 0, 0, ""), await bus.Purge(queue, Shelf.Active, Quiet, default));
        Assert.Empty(await bus.Peek(queue, Shelf.Active, 0, 10, default));
    }

    [Fact]
    public async Task Deleted_messages_with_a_copy_can_be_sent_again_whole()
    {
        var queue = await DeadQueue(120);
        await using var bus = Bus();
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 200, default);
        var copies = new List<ReadOnlyMemory<byte>>();
        KeepCopies keep = messages => { lock (copies) copies.AddRange(messages); return Task.CompletedTask; };
        Assert.Equal(new BatchOutcome(20, 0, 0, ""), await bus.Delete(queue, Shelf.DeadLetters, [.. dead.Take(20).Select(m => m.Sequence)], keep, Quiet, default));
        Assert.Equal((20, 100), (copies.Count, (await bus.Peek(queue, Shelf.DeadLetters, 0, 200, default)).Count));
        Assert.Equal(new BatchOutcome(100, 0, 0, ""), await bus.Purge(queue, Shelf.DeadLetters, keep, Quiet, default));
        Assert.Equal(120, copies.Count);
        Assert.Empty(await bus.Peek(queue, Shelf.DeadLetters, 0, 10, default));
        var sent = await bus.SendAgain(queue, copies, Quiet, default);
        Assert.Equal((120, ""), (sent.Sent.Count, sent.Problem));
        var back = await bus.Peek(queue, Shelf.Active, 0, 200, default);
        Assert.Equal(dead.Select(m => (m.Text, m.Subject, m.CorrelationId)).Order(), back.Select(m => (m.Text, m.Subject, m.CorrelationId)).Order());
        Assert.All(back, m => Assert.Equal((0, "test", ""), (m.DeliveryCount, Assert.Single(m.Properties).Value, m.DeadLetterReason)));
    }

    [Fact]
    public async Task Nothing_is_removed_when_its_copy_cannot_be_kept()
    {
        var queue = await DeadQueue(8);
        await using var bus = Bus();
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 10, default);
        KeepCopies broken = _ => throw new CopyFailedException("The disk is full.");
        var deleted = await bus.Delete(queue, Shelf.DeadLetters, [.. dead.Select(m => m.Sequence)], broken, Quiet, default);
        Assert.Equal((0, "The disk is full."), (deleted.Done, deleted.Problem));
        var purged = await bus.Purge(queue, Shelf.DeadLetters, broken, Quiet, default);
        Assert.Equal((0, "The disk is full."), (purged.Done, purged.Problem));
        Assert.Equal(8, (await bus.Peek(queue, Shelf.DeadLetters, 0, 10, default)).Count);
        Assert.Equal(8, (await bus.Purge(queue, Shelf.DeadLetters, Quiet, default)).Done);
    }

    [Fact]
    public async Task Purging_sessions_with_a_copy_keeps_every_session()
    {
        var name = Name("q");
        await _admin.CreateQueueAsync(new CreateQueueOptions(name) { RequiresSession = true });
        await using (var client = emulator.Client())
            await client.CreateSender(name).SendMessagesAsync(Enumerable.Range(0, 12).Select(i => new ServiceBusMessage($"{i}") { SessionId = $"s{i % 3}" }));
        var queue = new BusEntity(EntityKind.Queue, name) { RequiresSession = true };
        await using var bus = Bus();
        var copies = new List<ReadOnlyMemory<byte>>();
        Assert.Equal(new BatchOutcome(12, 0, 0, ""), await bus.Purge(queue, Shelf.Active, messages => { copies.AddRange(messages); return Task.CompletedTask; }, Quiet, default));
        Assert.Equal(12, copies.Count);
        Assert.Equal(12, (await bus.SendAgain(queue, copies, Quiet, default)).Sent.Count);
        Assert.Equal(["s0", "s1", "s2"], (await bus.Peek(queue, Shelf.Active, 0, 20, default)).Select(m => m.SessionId).Distinct().Order());
    }

    [Fact]
    public async Task An_exported_file_arrives_whole_in_another_queue()
    {
        var queue = await DeadQueue(120);
        await using var bus = Bus();
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 200, default);
        using var file = new MemoryStream();
        MessageExport.Write(file, ExportFormat.Json, dead);
        var messages = MessageFile.Read("orders.json", file.ToArray()).Messages;
        var target = new BusEntity(EntityKind.Queue, Name("import"));
        await _admin.CreateQueueAsync(target.Name);
        var kept = await bus.SendAll(target, [.. messages, new Outgoing("x"u8.ToArray()) { MessageId = new string('x', 200) }], true, Quiet, default);
        Assert.Equal(120, kept.Sent.Count);
        Assert.Contains("doesn’t accept", kept.Problem);
        var back = await bus.Peek(target, Shelf.Active, 0, 200, default);
        Assert.Equal(dead.Select(m => (m.Text, m.Subject, m.MessageId, m.CorrelationId)), back.Select(m => (m.Text, m.Subject, m.MessageId, m.CorrelationId)));
        Assert.All(back, m => Assert.Equal(("Source", "test"), (Assert.Single(m.Properties).Name, m.Properties[0].Value)));
        Assert.Equal(2, (await bus.SendAll(target, [.. messages.Take(2)], false, Quiet, default)).Sent.Count);
        Assert.Equal(120, (await bus.Peek(target, Shelf.Active, 0, 200, default)).Count(m => m.MessageId.StartsWith('m')));
    }

    [Fact]
    public async Task Importing_large_messages_and_sessions_works()
    {
        var name = Name("import");
        await _admin.CreateQueueAsync(new CreateQueueOptions(name) { RequiresSession = true });
        var target = new BusEntity(EntityKind.Queue, name) { RequiresSession = true };
        await using var bus = Bus();
        var messages = Enumerable.Range(0, 30).Select(i => new Outgoing(new byte[i == 3 ? 200_000 : 20_000]) { SessionId = $"s{i % 3}", MessageId = $"m{i}" }).ToList();
        var sent = await bus.SendAll(target, messages, true, Quiet, default);
        Assert.Equal((30, ""), (sent.Sent.Count, sent.Problem));
        var gone = new BusEntity(EntityKind.Queue, Name("missing"));
        var refused = await bus.SendAll(gone, messages, true, Quiet, default);
        Assert.Equal((0, 0, false), (refused.Sent.Count, refused.Unsure, refused.Problem.Length == 0));
    }

    [Fact]
    public async Task Describes_settings_and_rules_without_reading_messages()
    {
        var (queue, topic) = (Name("q"), Name("t"));
        await _admin.CreateQueueAsync(new CreateQueueOptions(queue) { MaxDeliveryCount = 3, LockDuration = TimeSpan.FromSeconds(30) });
        await _admin.CreateTopicAsync(topic);
        await _admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(topic, "billing"), new CreateRuleOptions("paid", new SqlRuleFilter("Amount > 0")));
        await using var bus = Bus();
        var all = await bus.Describe(default);
        var described = all.Single(d => d.What == "Queue" && d.Name == queue);
        Assert.Contains(new Setting("Tries before dead letter", "3"), described.Settings);
        Assert.Contains(new Setting("Lock lasts", "30 seconds"), described.Settings);
        Assert.Contains(all, d => d.What == "Topic" && d.Name == topic);
        Assert.Contains(new Setting("Rule paid", "Amount > 0"), all.Single(d => d.Name == $"{topic}/billing").Settings);
        var one = await bus.DescribeOne(new BusEntity(EntityKind.Subscription, "billing", topic), default);
        Assert.Equal([new Setting("paid", "Amount > 0")], one.Rules);
        Assert.DoesNotContain(one.Settings, s => s.Name.StartsWith("Rule paid", StringComparison.Ordinal));
        Assert.Equal(described.Settings, (await bus.DescribeOne(new BusEntity(EntityKind.Queue, queue), default)).Settings);
        Assert.NotEmpty((await bus.DescribeOne(new BusEntity(EntityKind.Topic, topic), default)).Settings);
    }

    [Fact]
    public async Task Live_is_not_offered_for_a_partitioned_queue()
    {
        Assert.SkipWhen(Emulator.Real is null, "Set PEEKBUS_TEST_NAMESPACE to a throwaway namespace. The emulator has no partitioned queues.");
        var name = Name("parts");
        await _admin.CreateQueueAsync(new CreateQueueOptions(name) { EnablePartitioning = true });
        await using var client = emulator.Client();
        await using var sender = client.CreateSender(name);
        for (var i = 0; i < 10; i++) await sender.SendMessageAsync(new ServiceBusMessage("{}"));
        await using var bus = Bus();
        var messages = new MessagesViewModel();
        messages.Attach(bus);
        await messages.Open((await bus.ListEntities(null, default)).Single(e => e.Name == name), Shelf.Active, MessageFilter.None);
        await messages.Whole;
        Assert.Equal(10, messages.Rows.Count);
        Assert.False(messages.MayFollow);
    }

    [Fact]
    public async Task Resending_from_a_partitioned_queue_keeps_each_partition_key()
    {
        Assert.SkipWhen(Emulator.Real is null, "Set PEEKBUS_TEST_NAMESPACE to a throwaway namespace. The emulator has no partitioned queues.");
        var name = Name("q");
        await _admin.CreateQueueAsync(new CreateQueueOptions(name) { EnablePartitioning = true });
        await using (var client = emulator.Client())
        {
            await using var sender = client.CreateSender(name);
            for (var i = 0; i < 30; i++) await sender.SendMessageAsync(new ServiceBusMessage($"{i}") { PartitionKey = $"p{i % 10}" });
            await using var receiver = client.CreateReceiver(name);
            for (var left = 30; left > 0;)
                foreach (var message in await receiver.ReceiveMessagesAsync(left, TimeSpan.FromSeconds(10)))
                {
                    await receiver.DeadLetterMessageAsync(message);
                    left--;
                }
        }
        await using var bus = Bus();
        var queue = (await bus.ListEntities(null, default)).Single(e => e.Name == name);
        Assert.True(queue.IsPartitioned);
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        Assert.Equal(30, dead.Count);
        Assert.Equal(new BatchOutcome(30, 0, 0, ""), await bus.Resend(queue, Shelf.DeadLetters, [.. dead.Select(m => m.Sequence)], ResendOptions.Default, Quiet, default));
        Assert.Equal(30, (await bus.Peek(queue, Shelf.Active, 0, 100, default)).Select(m => m.Text).Distinct().Count());
        Assert.Equal(new BatchOutcome(30, 0, 0, ""), await bus.Purge(queue, Shelf.Active, Quiet, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resending_to_a_partitioned_queue_delivers_every_message_once(bool fromPartitioned)
    {
        Assert.SkipWhen(Emulator.Real is null, "Set PEEKBUS_TEST_NAMESPACE to a throwaway namespace. The emulator has no partitioned queues.");
        var (from, to) = (Name("q"), Name("q"));
        await _admin.CreateQueueAsync(new CreateQueueOptions(from) { EnablePartitioning = fromPartitioned });
        await _admin.CreateQueueAsync(new CreateQueueOptions(to) { EnablePartitioning = true });
        await using var client = emulator.Client();
        await using var sender = client.CreateSender(from);
        for (var i = 0; i < 30; i++)
        {
            var message = new ServiceBusMessage($"{i}");
            if (i % 3 > 0) message.PartitionKey = $"p{i % 10}";
            await sender.SendMessageAsync(message);
        }
        await using var receiver = client.CreateReceiver(from);
        for (var left = 30; left > 0;)
            foreach (var message in await receiver.ReceiveMessagesAsync(left, TimeSpan.FromSeconds(10)))
            {
                await receiver.DeadLetterMessageAsync(message);
                left--;
            }
        await using var bus = Bus();
        var all = await bus.ListEntities(null, default);
        var (queue, target) = (all.Single(e => e.Name == from), all.Single(e => e.Name == to));
        var dead = await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default);
        Assert.Equal(30, dead.Count);
        Assert.Equal(new BatchOutcome(30, 0, 0, ""), await bus.Resend(queue, Shelf.DeadLetters, [.. dead.Select(m => m.Sequence)], ResendOptions.Default with { Target = target }, Quiet, default));
        Assert.Empty(await bus.Peek(queue, Shelf.DeadLetters, 0, 100, default));
        Assert.Empty(await bus.Peek(queue, Shelf.Active, 0, 100, default));
        var arrived = new Dictionary<string, string?>();
        await using var reader = client.CreateReceiver(to, new ServiceBusReceiverOptions { ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete });
        while (await reader.ReceiveMessagesAsync(50, TimeSpan.FromSeconds(10)) is { Count: > 0 } batch)
            foreach (var message in batch) arrived.Add(message.Body.ToString(), message.PartitionKey);
        Assert.Equal(30, arrived.Count);
        Assert.All(arrived.Where(m => int.Parse(m.Key) % 3 > 0), m => Assert.Equal($"p{int.Parse(m.Key) % 10}", m.Value));
        await using var direct = client.CreateSender(to);
        await direct.SendMessageAsync(new ServiceBusMessage("direct"));
        var keyByAzure = (await reader.ReceiveMessageAsync(TimeSpan.FromSeconds(10))).PartitionKey;
        Assert.True(int.TryParse(keyByAzure, out _), $"Azure gave the key '{keyByAzure}'.");
        Assert.All(arrived.Where(m => int.Parse(m.Key) % 3 == 0), m => Assert.True(int.TryParse(m.Value, out _), m.Value));
    }

    [Fact]
    public async Task A_new_message_keeps_every_field_and_property_type()
    {
        var name = Name("q");
        await _admin.CreateQueueAsync(name);
        var queue = new BusEntity(EntityKind.Queue, name);
        await using var bus = Bus();
        var message = new Outgoing("""{"order":1}"""u8.ToArray())
        {
            Subject = "OrderPlaced", MessageId = "mine", CorrelationId = "c1", SessionId = "s1", ContentType = "application/json", ReplyTo = "answers", ReplyToSessionId = "r1", To = "billing",
            Properties = new Dictionary<string, object> { ["Attempt"] = 3L, ["Rush"] = true, ["Source"] = "web" },
        };
        var outcome = await bus.Send(queue, message, [null], Quiet, default);
        Assert.Equal((1, 0, ""), (outcome.Sent, outcome.Scheduled.Count, outcome.Problem));
        var read = Assert.Single(await bus.Peek(queue, Shelf.Active, 0, 10, default));
        Assert.Equal(("""{"order":1}""", "OrderPlaced", "mine", "c1", "s1", "application/json"), (read.Text, read.Subject, read.MessageId, read.CorrelationId, read.SessionId, read.ContentType));
        Assert.Equal(("answers", "r1", "billing"), (read.ReplyTo, read.ReplyToSessionId, read.To));
        Assert.Null(read.ScheduledFor);
        Assert.Equal([3L, true, "web"], read.Properties.OrderBy(p => p.Name).Select(p => p.Raw!));
    }

    [Fact]
    public async Task Repeats_wait_in_the_queue_and_can_be_cancelled()
    {
        var name = Name("q");
        await _admin.CreateQueueAsync(name);
        var queue = new BusEntity(EntityKind.Queue, name);
        await using var bus = Bus();
        var start = DateTimeOffset.UtcNow.AddHours(1);
        DateTimeOffset?[] times = [null, .. Enumerable.Range(0, 30).Select(i => (DateTimeOffset?)start.AddMinutes(i))];
        var outcome = await bus.Send(queue, new Outgoing("hello"u8.ToArray()) { MessageId = "tick" }, times, Quiet, default);
        Assert.Equal((1, 30, ""), (outcome.Sent, outcome.Scheduled.Count, outcome.Problem));
        var waiting = (await bus.Peek(queue, Shelf.Active, 0, 100, default)).ToDictionary(m => m.MessageId);
        Assert.Equal(31, waiting.Count);
        Assert.Null(waiting["tick-1"].ScheduledFor);
        Assert.True((waiting["tick-31"].ScheduledFor!.Value - start.AddMinutes(29)).Duration() < TimeSpan.FromSeconds(1));
        var cancelled = await bus.CancelScheduled(queue, [.. outcome.Scheduled.Select(s => s.Sequence)], default);
        Assert.Equal((30, 0, ""), (cancelled.Done, cancelled.NotFound, cancelled.Problem));
        Assert.Equal("tick-1", Assert.Single(await bus.Peek(queue, Shelf.Active, 0, 100, default)).MessageId);
    }

    [Fact]
    public async Task Messages_scheduled_on_a_topic_arrive_on_time_unless_cancelled()
    {
        var topic = Name("t");
        await _admin.CreateTopicAsync(topic);
        await _admin.CreateSubscriptionAsync(topic, "billing");
        var target = new BusEntity(EntityKind.Topic, topic);
        await using var bus = Bus();
        var start = DateTimeOffset.UtcNow.AddSeconds(3);
        var outcome = await bus.Send(target, new Outgoing("hi"u8.ToArray()), [start, start.AddHours(1)], Quiet, default);
        Assert.Equal(2, outcome.Scheduled.Count);
        Assert.Equal(1, (await bus.CancelScheduled(target, [outcome.Scheduled[1].Sequence], default)).Done);
        var billing = new BusEntity(EntityKind.Subscription, "billing", topic);
        IReadOnlyList<BusMessage> arrived = [];
        for (var i = 0; i < 40 && arrived.Count == 0; i++)
        {
            await Task.Delay(500, TestContext.Current.CancellationToken);
            arrived = await bus.Peek(billing, Shelf.Active, 0, 10, default);
        }
        Assert.Equal("hi", Assert.Single(arrived).Text);
    }
}

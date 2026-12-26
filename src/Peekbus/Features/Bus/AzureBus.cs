using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using Azure;
using Azure.Core;
using Azure.Core.Amqp;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Peekbus.Features.Bus;

public sealed class AzureBus : IBus
{
    private const int BatchSize = 100;
    private const int FailuresBeforeStopping = 3;
    private const int PeekSize = 250;
    private const int ReportEvery = 150;
    private const int ManagementCredits = 10;
    private const int CreditBytes = 8 * 1024;
    private const string EmulatorFlag = "UseDevelopmentEmulator";
    private static readonly string[] Places = [".servicebus.windows.net", ".servicebus.usgovcloudapi.net", ".servicebus.chinacloudapi.cn"];
    private const int EmptyReadLimit = 3;
    private static readonly TimeSpan ReceiveWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SafelyLocked = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RemovalWait = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan BlockedPause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PatientWait = TimeSpan.FromSeconds(20);
    private const int MessagePort = 5671;
    private static readonly TimeSpan PortWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SessionWait = TimeSpan.FromSeconds(10);

    private const int MostReaders = 64;
    internal const string EmulatorKey = "SAS_KEY_VALUE";

    private readonly ServiceBusClient _client;
    private readonly ServiceBusAdministrationClient _admin;
    private readonly Readers _peekers = new(MostReaders);
    private readonly ConcurrentDictionary<string, BackwardReader> _backwardReaders = new();
    private readonly ConcurrentDictionary<string, List<SubscriptionProperties>> _settings = new();

    private readonly Pace _pace = Pace.ForStandardTier();
    private readonly bool _isEmulator;
    private bool _knowsTier;

    private AzureBus(ServiceBusClient client, ServiceBusAdministrationClient admin, bool isEmulator)
    {
        (_client, _admin, _isEmulator, _knowsTier) = (client, admin, isEmulator, isEmulator);
        if (isEmulator) _pace.Lift();
    }

    public static AzureBus FromConnectionString(string connectionString, bool usesWebSockets = false) =>
        FromConnectionString(RefuseInClear(connectionString), EmulatorAdministration(connectionString), usesWebSockets);

    public static string RefuseInClear(string connectionString)
    {
        if (!IsEmulator(connectionString)) return connectionString;
        var parsed = ServiceBusConnectionStringProperties.Parse(connectionString);
        if (parsed.Endpoint.IsLoopback || parsed.SharedAccessKey == EmulatorKey) return connectionString;
        throw new FormatException("This connection string turns encryption off, which is only for the emulator on this computer. Remove UseDevelopmentEmulator=true to connect safely.");
    }

    public static AzureBus FromConnectionString(string connectionString, string administrationConnectionString, bool usesWebSockets = false) =>
        new(new ServiceBusClient(connectionString, Messaging(usesWebSockets && !IsEmulator(connectionString))), new ServiceBusAdministrationClient(administrationConnectionString, Administration()), IsEmulator(connectionString));

    private static ServiceBusClientOptions Messaging(bool usesWebSockets) => new() { TransportType = usesWebSockets ? ServiceBusTransportType.AmqpWebSockets : ServiceBusTransportType.AmqpTcp };

    public static bool IsInAzure(string host) => Places.Any(p => host.EndsWith(p, StringComparison.OrdinalIgnoreCase));

    public static void RefuseOtherHost(string host)
    {
        if (!IsInAzure(host) || !host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
            throw new FormatException("This isn’t a Service Bus address. Type the namespace name, or its full address ending in .servicebus.windows.net.");
    }

    public static AzureBus FromCredential(string host, TokenCredential credential, bool usesWebSockets = false)
    {
        RefuseOtherHost(host);
        return new(new ServiceBusClient(host, credential, Messaging(usesWebSockets)), new ServiceBusAdministrationClient(host, credential, Administration()), false);
    }

    private static bool IsEmulator(string connectionString) => connectionString.Split(';').Select(part => part.Split('=', 2))
        .Any(part => part.Length == 2 && part[0].Trim().Equals(EmulatorFlag, StringComparison.OrdinalIgnoreCase) && !part[1].Trim().Equals("false", StringComparison.OrdinalIgnoreCase));

    private static ServiceBusAdministrationClientOptions Administration()
    {
        var options = new ServiceBusAdministrationClientOptions();
        options.Retry.MaxRetries = 2;
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(15);
        return options;
    }

    private static string EmulatorAdministration(string connectionString)
    {
        if (!IsEmulator(connectionString)) return connectionString;
        var parts = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < parts.Length; i++)
            if (parts[i].Split('=', 2) is [var name, var place] && name.Trim().Equals("Endpoint", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(place.Trim(), UriKind.Absolute, out var uri))
                parts[i] = $"Endpoint=sb://{uri.Host}:5300";
        return string.Join(';', parts);
    }

    internal bool UsesWebSockets => _client.TransportType == ServiceBusTransportType.AmqpWebSockets;

    public bool IsSlowed(bool countsToo) => _pace.IsSlowed(countsToo);

    public async Task Check(CancellationToken cancel)
    {
        await foreach (var _ in _admin.GetQueuesAsync(cancel)) break;
    }

    public Task<bool> ReachesMessages(CancellationToken cancel) =>
        _isEmulator || UsesWebSockets ? Task.FromResult(true) : IsOpen(_client.FullyQualifiedNamespace, MessagePort, PortWait, cancel);

    internal static async Task<bool> IsOpen(string host, int port, TimeSpan patience, CancellationToken cancel)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        waiting.CancelAfter(patience);
        try
        {
            using var line = new TcpClient();
            await line.ConnectAsync(host, port, waiting.Token);
            await using var secure = new SslStream(line.GetStream());
            await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, waiting.Token);
            return true;
        }
        catch (Exception blocked) when (blocked is SocketException or IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException && !cancel.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel)
    {
        var tier = FindTier(cancel);
        var queues = ListQueues(cancel);
        var topics = ListTopics(cancel);
        await Task.WhenAll(tier, queues, topics);
        var entities = await ReadSubscriptions(await topics, await queues, progress, cancel);
        if (_isEmulator) await CountByPeeking(entities, cancel);
        return entities;
    }

    private async Task<BusEntity[]> ReadSubscriptions(List<TopicProperties> topics, List<BusEntity> queues, IProgress<Listing>? progress, CancellationToken cancel)
    {
        var subscriptions = new List<BusEntity>?[topics.Count];
        var (read, reported) = (0, Environment.TickCount64);
        var gate = new Lock();
        progress?.Report(new Listing(Assemble(), 0, topics.Count));
        await Parallel.ForAsync(0, topics.Count, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancel }, async (i, token) =>
        {
            var found = await ListSubscriptions(topics[i], token);
            lock (gate)
            {
                subscriptions[i] = found;
                read++;
                if (progress is null || Environment.TickCount64 - reported < ReportEvery) return;
                reported = Environment.TickCount64;
                progress.Report(new Listing(Assemble(), read, topics.Count));
            }
        });
        return Assemble();

        BusEntity[] Assemble() =>
        [
            .. topics.SelectMany((topic, i) => (subscriptions[i] ?? []).Prepend(new BusEntity(EntityKind.Topic, topic.Name) { DetectsDuplicates = topic.RequiresDuplicateDetection })),
            .. queues,
        ];
    }

    public async Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel)
    {
        if (!entity.HoldsMessages) return entity;
        if (_isEmulator) return await CountByPeeking(entity, cancel);
        await _pace.TakeLast(ManagementCredits, cancel);
        if (entity.Kind == EntityKind.Queue)
        {
            var queue = (await _admin.GetQueueRuntimePropertiesAsync(entity.Name, cancel)).Value;
            return entity with { Active = queue.ActiveMessageCount, DeadLetters = queue.DeadLetterMessageCount, NotDelivered = queue.TransferDeadLetterMessageCount, Scheduled = queue.ScheduledMessageCount };
        }
        var subscription = (await _admin.GetSubscriptionRuntimePropertiesAsync(entity.Topic, entity.Name, cancel)).Value;
        return entity with { Active = subscription.ActiveMessageCount, DeadLetters = subscription.DeadLetterMessageCount, NotDelivered = subscription.TransferDeadLetterMessageCount };
    }

    private async Task FindTier(CancellationToken cancel)
    {
        if (_knowsTier) return;
        try
        {
            if ((await _admin.GetNamespacePropertiesAsync(cancel)).Value.MessagingSku == MessagingSku.Premium) _pace.Lift();
            _knowsTier = true;
        }
        catch (Exception unknown) when (unknown is ServiceBusException or RequestFailedException or UnauthorizedAccessException)
        {
        }
    }

    private Task CountByPeeking(BusEntity[] entities, CancellationToken cancel) =>
        Parallel.ForAsync(0, entities.Length, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancel }, async (i, token) =>
        {
            if (entities[i].HoldsMessages) entities[i] = await CountByPeeking(entities[i], token);
        });

    private async Task<BusEntity> CountByPeeking(BusEntity entity, CancellationToken cancel)
    {
        var active = await Peek(entity, Shelf.Active, 0, BusEntity.PeekedCountLimit, cancel);
        var dead = await Peek(entity, Shelf.DeadLetters, 0, BusEntity.PeekedCountLimit, cancel);
        return entity with { Active = active.Count, DeadLetters = dead.Count, CountsByPeeking = true };
    }

    private async Task<List<BusEntity>> ListQueues(CancellationToken cancel)
    {
        await _pace.TakeLast(2 * ManagementCredits, cancel);
        var counts = Collect(_admin.GetQueuesRuntimePropertiesAsync(cancel), cancel);
        var settings = Collect(_admin.GetQueuesAsync(cancel), cancel);
        await Task.WhenAll(counts, settings);
        var byName = (await counts).ToDictionary(q => q.Name, StringComparer.OrdinalIgnoreCase);
        return [.. (await settings).Select(q =>
        {
            byName.TryGetValue(q.Name, out var count);
            return new BusEntity(EntityKind.Queue, q.Name)
            {
                Active = count?.ActiveMessageCount ?? 0,
                DeadLetters = count?.DeadLetterMessageCount ?? 0,
                NotDelivered = count?.TransferDeadLetterMessageCount ?? 0,
                Scheduled = count?.ScheduledMessageCount ?? 0,
                RequiresSession = q.RequiresSession,
                DetectsDuplicates = q.RequiresDuplicateDetection,
                IsPartitioned = q.EnablePartitioning,
                ForwardsTo = EntityName(q.ForwardTo),
            };
        })];
    }

    private async Task<List<TopicProperties>> ListTopics(CancellationToken cancel)
    {
        await _pace.TakeLast(ManagementCredits, cancel);
        return await Collect(_admin.GetTopicsAsync(cancel), cancel);
    }

    private async Task<List<BusEntity>> ListSubscriptions(TopicProperties topic, CancellationToken cancel)
    {
        var isKnown = _settings.TryGetValue(topic.Name, out var settings);
        await _pace.TakeLast((isKnown ? 1 : 2) * ManagementCredits, cancel);
        var reading = isKnown ? null : Collect(_admin.GetSubscriptionsAsync(topic.Name, cancel), cancel);
        var counts = await Collect(_admin.GetSubscriptionsRuntimePropertiesAsync(topic.Name, cancel), cancel);
        if (reading is not null) settings = await reading;
        else if (counts.Any(c => settings!.All(s => s.SubscriptionName != c.SubscriptionName)))
        {
            await _pace.TakeLast(ManagementCredits, cancel);
            settings = await Collect(_admin.GetSubscriptionsAsync(topic.Name, cancel), cancel);
        }
        _settings[topic.Name] = settings!;
        var bySubscription = settings!.ToDictionary(s => s.SubscriptionName, StringComparer.OrdinalIgnoreCase);
        return [.. counts.Select(count =>
        {
            bySubscription.TryGetValue(count.SubscriptionName, out var setting);
            return new BusEntity(EntityKind.Subscription, count.SubscriptionName, topic.Name)
            {
                Active = count.ActiveMessageCount,
                DeadLetters = count.DeadLetterMessageCount,
                NotDelivered = count.TransferDeadLetterMessageCount,
                RequiresSession = setting?.RequiresSession ?? false,
                DetectsDuplicates = topic.RequiresDuplicateDetection,
                IsPartitioned = topic.EnablePartitioning,
                ForwardsTo = EntityName(setting?.ForwardTo),
            };
        })];
    }

    public async Task<OneDescribed> DescribeOne(BusEntity entity, CancellationToken cancel)
    {
        await _pace.TakeLast((entity.Kind == EntityKind.Subscription ? 2 : 1) * ManagementCredits, cancel);
        if (entity.Kind == EntityKind.Queue) return new OneDescribed(AzureSettings.Of((await _admin.GetQueueAsync(entity.Name, cancel)).Value).Settings);
        if (entity.Kind == EntityKind.Topic) return new OneDescribed(AzureSettings.Of((await _admin.GetTopicAsync(entity.Name, cancel)).Value).Settings);
        var rules = Collect(_admin.GetRulesAsync(entity.Topic, entity.Name, cancel), cancel);
        var subscription = (await _admin.GetSubscriptionAsync(entity.Topic, entity.Name, cancel)).Value;
        return new OneDescribed(AzureSettings.Of(subscription, []).Settings, "Rules", "No rules, so this subscription gets no messages.") { Rules = AzureSettings.Rules(await rules) };
    }

    public async Task<IReadOnlyList<Described>> Describe(CancellationToken cancel)
    {
        await _pace.TakeLast(2 * ManagementCredits, cancel);
        var queues = Collect(_admin.GetQueuesAsync(cancel), cancel);
        var topics = await Collect(_admin.GetTopicsAsync(cancel), cancel);
        var subscriptions = new List<Described>[topics.Count];
        await Parallel.ForAsync(0, topics.Count, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancel }, async (i, token) =>
        {
            await _pace.TakeLast(ManagementCredits, token);
            var found = new List<Described>();
            foreach (var subscription in await Collect(_admin.GetSubscriptionsAsync(topics[i].Name, token), token))
            {
                await _pace.TakeLast(ManagementCredits, token);
                found.Add(AzureSettings.Of(subscription, await Collect(_admin.GetRulesAsync(topics[i].Name, subscription.SubscriptionName, token), token)));
            }
            subscriptions[i] = found;
        });
        return [.. (await queues).Select(AzureSettings.Of), .. topics.Select(AzureSettings.Of), .. subscriptions.SelectMany(s => s)];
    }

    internal static string EntityName(string? target) =>
        target is null ? "" : Uri.TryCreate(target, UriKind.Absolute, out var address) && address.Host.Length > 0 ? Uri.UnescapeDataString(address.AbsolutePath).Trim('/') : target;

    private static async Task<List<T>> Collect<T>(IAsyncEnumerable<T> source, CancellationToken cancel)
    {
        var items = new List<T>();
        await foreach (var item in source.WithCancellation(cancel)) items.Add(item);
        return items;
    }

    public Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel) => entity.HidesMessages(shelf) ? Task.FromResult<IReadOnlyList<BusMessage>>([])
        : _peekers.Use($"{shelf}:{entity.Key}", () => Receiver(entity, shelf, ServiceBusReceiveMode.PeekLock), receiver => Peek(receiver, fromSequence, count, cancel));

    private async Task<IReadOnlyList<BusMessage>> Peek(ServiceBusReceiver receiver, long fromSequence, int count, CancellationToken cancel)
    {
        var messages = new List<BusMessage>(count);
        var unpacker = new Unpacker();
        while (messages.Count < count)
        {
            var size = Math.Min(count - messages.Count, PeekSize);
            if (count <= IBus.QuickRead) _pace.Spend(size);
            else await _pace.Take(size, cancel);
            var page = await receiver.PeekMessagesAsync(size, fromSequence, cancel);
            _pace.Settle(size, page.Sum(Credits));
            if (page.Count == 0) break;
            foreach (var message in page) messages.Add(Read(message, unpacker));
            fromSequence = page[^1].SequenceNumber + 1;
        }
        return messages;
    }

    public Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long beforeSequence, int count, CancellationToken cancel) =>
        BackwardReaderFor(entity, shelf).Read(beforeSequence, count, cancel);

    private BackwardReader BackwardReaderFor(BusEntity entity, Shelf shelf) =>
        _backwardReaders.GetOrAdd($"{shelf}:{entity.Key}", _ => new BackwardReader((from, most, token) => Peek(entity, shelf, from, most, token)));

    public async Task Warm(BusEntity entity, Shelf shelf)
    {
        if (!entity.HoldsMessages || _peekers.Has($"{shelf}:{entity.Key}")) return;
        try
        {
            await Peek(entity, shelf, 0, 1, CancellationToken.None);
        }
        catch (Exception failure) when (failure is ServiceBusException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or TimeoutException or AuthenticationFailedException)
        {
        }
    }

    internal TimeSpan Patience { get; set; } = TimeSpan.FromSeconds(60);
    internal Func<Task> BeforeRemoving { get; set; } = () => Task.CompletedTask;

    public async Task<BatchOutcome> Resend(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel)
    {
        await using var sender = _client.CreateSender((options.Target ?? entity).SendTarget);
        var sent = new ConcurrentBag<long>();
        var outcome = await Sweep(entity, shelf, sequences, entity.IsPartitioned || options.Target is { IsPartitioned: true }, progress, async (receiver, matched) =>
        {
            await _pace.Take(matched.Sum(Credits) + matched.Count, cancel);
            try
            {
                await sender.SendMessagesAsync(matched.Select(m => Copy(m, options)), CancellationToken.None);
            }
            catch (Exception lost) when (lost is TimeoutException or ServiceBusException { Reason: ServiceBusFailureReason.ServiceTimeout or ServiceBusFailureReason.ServiceCommunicationProblem or ServiceBusFailureReason.GeneralError })
            {
                throw new UnsureSendException(FirstLine(lost), matched.Count);
            }
            await BeforeRemoving();
            return await CompleteAll(receiver, matched, sent);
        }, cancel, Drip.For(options.PerSecond));
        if (sent.IsEmpty) return outcome;
        var removed = await RemoveSent(entity, shelf, [.. sent]);
        return outcome with { Done = outcome.Done + removed, SentButNotRemoved = outcome.SentButNotRemoved - removed };
    }

    private async Task<int> RemoveSent(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sent)
    {
        using var limit = new CancellationTokenSource(RemovalWait);
        return (await Sweep(entity, shelf, sent, false, new Progress<int>(), CompleteAll, limit.Token)).Done;

        async Task<int> CompleteAll(ServiceBusReceiver receiver, IReadOnlyList<ServiceBusReceivedMessage> messages)
        {
            await _pace.Take(messages.Count, limit.Token);
            return await AzureBus.CompleteAll(receiver, messages);
        }
    }

    public Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel) =>
        Sweep(entity, shelf, sequences, false, progress, async (receiver, matched) =>
        {
            await _pace.Take(matched.Count, cancel);
            var left = await CompleteAll(receiver, matched);
            return left == 0 ? 0 : throw new InvalidOperationException($"Service Bus kept {left} of these messages. Refresh and try again.");
        }, cancel);

    public Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, KeepCopies keep, IProgress<int> progress, CancellationToken cancel) =>
        Sweep(entity, shelf, sequences, false, progress, async (receiver, matched) =>
        {
            await _pace.Take(matched.Count, cancel);
            await keep([.. matched.Select(Pack)]);
            var left = await CompleteAll(receiver, matched);
            return left == 0 ? 0 : throw new InvalidOperationException($"Service Bus kept {left} of these messages. Refresh and try again.");
        }, cancel);

    private static ReadOnlyMemory<byte> Pack(ServiceBusReceivedMessage message)
    {
        try
        {
            return message.GetRawAmqpMessage().ToBytes().ToMemory();
        }
        catch (Exception unknown) when (unknown is NotSupportedException or System.Runtime.Serialization.SerializationException or ArgumentException)
        {
            throw new CopyFailedException($"Peekbus can’t copy message {message.SequenceNumber}, so it stopped.");
        }
    }

    private static ServiceBusReceivedMessage Unpack(ReadOnlyMemory<byte> copy) =>
        ServiceBusReceivedMessage.FromAmqpMessage(AmqpAnnotatedMessage.FromBytes(BinaryData.FromBytes(copy)), BinaryData.FromBytes(Guid.Empty.ToByteArray()));

    public async Task<SentAgain> SendAgain(BusEntity entity, IReadOnlyList<ReadOnlyMemory<byte>> copies, IProgress<int> progress, CancellationToken cancel)
    {
        var sent = new List<int>();
        try
        {
            var messages = copies.Select(Unpack).ToList();
            var places = new Dictionary<ServiceBusReceivedMessage, int>();
            for (var i = 0; i < messages.Count; i++) places[messages[i]] = i;
            await using var sender = _client.CreateSender(entity.SendTarget);
            foreach (var chunk in entity.IsPartitioned ? messages.GroupBy(PartitionOf).SelectMany(ChunkBySize) : ChunkBySize(messages))
            {
                await _pace.Take(chunk.Sum(Credits), cancel);
                await sender.SendMessagesAsync(chunk.Select(m => Copy(m, ResendOptions.Default)), CancellationToken.None);
                sent.AddRange(chunk.Select(m => places[m]));
                progress.Report(sent.Count);
            }
        }
        catch (OperationCanceledException)
        {
            return new SentAgain(sent, "Stopped before finishing.");
        }
        catch (Exception failure) when (failure is ServiceBusException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
        {
            return new SentAgain(sent, FirstLine(failure));
        }
        return new SentAgain(sent, "");
    }

    public async Task<SentAgain> SendAll(BusEntity target, IReadOnlyList<Outgoing> messages, bool keepsIds, IProgress<int> progress, CancellationToken cancel)
    {
        var sent = new List<int>();
        var (refused, large, sending, problem, unsure) = (0, 0, 0, "", 0);
        try
        {
            var written = new List<(int Place, ServiceBusMessage Message)>(messages.Count);
            for (var i = 0; i < messages.Count; i++)
                try
                {
                    written.Add((i, Write(keepsIds ? messages[i] : messages[i] with { MessageId = "" }, 0, 1)));
                }
                catch (ArgumentException)
                {
                    refused++;
                }
            await using var sender = _client.CreateSender(target.SendTarget);
            foreach (var chunk in target.IsPartitioned ? written.GroupBy(w => w.Message.SessionId ?? "").SelectMany(g => ChunkBySize(g, w => SizeOf(w.Message))) : ChunkBySize(written, w => SizeOf(w.Message)))
            {
                await _pace.Take(chunk.Sum(w => (SizeOf(w.Message) + CreditBytes - 1) / CreditBytes), cancel);
                sending = chunk.Count;
                try
                {
                    await sender.SendMessagesAsync(chunk.Select(w => w.Message), CancellationToken.None);
                    sent.AddRange(chunk.Select(w => w.Place));
                }
                catch (ServiceBusException failure) when (failure.Reason == ServiceBusFailureReason.MessageSizeExceeded && chunk.Count == 1)
                {
                    large++;
                }
                sending = 0;
                progress.Report(sent.Count);
            }
        }
        catch (OperationCanceledException)
        {
            problem = "Stopped before finishing.";
        }
        catch (Exception failure) when (failure is ServiceBusException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
        {
            problem = FirstLine(failure);
            if (failure is TimeoutException or ServiceBusException { Reason: ServiceBusFailureReason.ServiceTimeout or ServiceBusFailureReason.ServiceCommunicationProblem or ServiceBusFailureReason.GeneralError }) unsure = sending;
        }
        return new SentAgain(sent, string.Join(" ", new[]
        {
            large > 0 ? $"{Plans.ActionPlan.Messages(large)} {(large == 1 ? "is" : "are")} too large for this namespace." : "",
            refused > 0 ? $"Service Bus doesn’t accept the ID or another detail of {Plans.ActionPlan.Messages(refused)}." : "",
            problem,
            unsure > 0 ? $"The last {Plans.ActionPlan.Messages(unsure)} may have arrived, so check before you try again." : "",
        }.Where(t => t.Length > 0))) { Unsure = unsure };
    }

    private async Task<BatchOutcome> Sweep(
        BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, bool byPartition, IProgress<int> progress,
        Func<ServiceBusReceiver, IReadOnlyList<ServiceBusReceivedMessage>, Task<int>> act, CancellationToken cancel, Drip? drip = null)
    {
        var mostHeld = Math.Min(BatchSize, drip?.MostHeld ?? BatchSize);
        var wanted = sequences.ToHashSet();
        var seen = new HashSet<long>();
        var held = new List<ServiceBusReceivedMessage>();
        var (done, notRemoved, failures, unsure, problem) = (0, 0, 0, 0, "");
        var gate = new Lock();
        try
        {
            if (shelf == Shelf.Active && entity.RequiresSession) await TakeFromSessions();
            else
            {
                await using var receiver = Receiver(entity, shelf, ServiceBusReceiveMode.PeekLock);
                try
                {
                    if (shelf != Shelf.Active) await TakeInOrder(receiver);
                    if (MayGoOn()) await TakeDeferred(receiver, [.. (await FindDeferred(entity, shelf, wanted, cancel)).Select(d => d.Sequence)]);
                }
                finally
                {
                    await ReleaseAll(receiver, held);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (problem.Length == 0) problem = "Stopped before finishing.";
        }
        catch (Exception failure) when (failure is ServiceBusException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
        {
            if (problem.Length == 0) problem = FirstLine(failure);
        }
        if (unsure > 0) problem = $"{problem} Up to {Plans.ActionPlan.Messages(unsure)} may have gone out, so check for duplicates before you try again.";
        return new BatchOutcome(done, problem.Length == 0 ? wanted.Count : 0, notRemoved, problem) { Unsure = unsure };

        bool MayGoOn() => wanted.Count > 0 && problem.Length == 0;

        async Task TakeInOrder(ServiceBusReceiver receiver)
        {
            var (size, lastMatch) = (BatchSize, Stopwatch.GetTimestamp());
            while (wanted.Count > 0 && failures < FailuresBeforeStopping)
            {
                await _pace.Take(size, cancel);
                var batch = await receiver.ReceiveMessagesAsync(size, ReceiveWait, cancel);
                var received = Stopwatch.GetTimestamp();
                _pace.Settle(size, batch.Sum(Credits));
                var fresh = batch.Where(m => seen.Add(m.SequenceNumber)).ToList();
                if (fresh.Count == 0)
                {
                    Hold(batch);
                    var isBlocked = batch.Count > 0 || await AreStillThere();
                    if (isBlocked && Stopwatch.GetElapsedTime(lastMatch) < Patience)
                    {
                        await Task.Delay(BlockedPause, cancel);
                        size = BatchSize;
                        continue;
                    }
                    if (isBlocked) problem = $"Peekbus couldn’t reach {Plans.ActionPlan.Messages(wanted.Count)}. {(batch.Count > 0 ? "There may be too many others in front." : "Another app may be using them.")}";
                    break;
                }
                var matched = fresh.Where(m => wanted.Contains(m.SequenceNumber)).OrderBy(m => m.SequenceNumber).ToList();
                Hold(batch.Except(matched));
                if (matched.Count > 0) lastMatch = Stopwatch.GetTimestamp();
                if (drip is not null)
                {
                    size = matched.Count > 0 ? mostHeld : BatchSize;
                    if (matched.Count > mostHeld)
                    {
                        await GiveBack(matched[mostHeld..]);
                        matched = matched[..mostHeld];
                    }
                }
                await GiveBack(await Act(receiver, matched, received));
            }

            void Hold(IEnumerable<ServiceBusReceivedMessage> messages)
            {
                var latest = messages.ToDictionary(m => m.SequenceNumber);
                held.RemoveAll(m => latest.ContainsKey(m.SequenceNumber));
                held.AddRange(latest.Values);
            }

            async Task<bool> AreStillThere()
            {
                await _pace.Take(PeekSize, cancel);
                var page = await receiver.PeekMessagesAsync(PeekSize, wanted.Min(), cancel);
                _pace.Settle(PeekSize, page.Sum(Credits));
                return page.Any(m => m.State != ServiceBusMessageState.Deferred && wanted.Contains(m.SequenceNumber));
            }

            async Task GiveBack(List<ServiceBusReceivedMessage> messages)
            {
                await ReleaseAll(receiver, messages);
                foreach (var message in messages) seen.Remove(message.SequenceNumber);
            }
        }

        async Task TakeDeferred(ServiceBusReceiver receiver, IReadOnlyList<long> deferred)
        {
            var parts = new Queue<long[]>(deferred.Chunk(mostHeld));
            while (parts.TryDequeue(out var part))
            {
                if (failures >= FailuresBeforeStopping) return;
                if (drip is not null && receiver is ServiceBusSessionReceiver session) await session.RenewSessionLockAsync(cancel);
                await _pace.Take(part.Length, cancel);
                var messages = await ReceiveDeferred(receiver, part, cancel);
                var late = await Act(receiver, messages, Stopwatch.GetTimestamp());
                if (late.Count == 0) continue;
                await ReleaseAll(receiver, late);
                parts.Enqueue([.. late.Select(m => m.SequenceNumber)]);
            }
        }

        async Task TakeFromSessions()
        {
            foreach (var session in (await FindDeferred(entity, shelf, wanted, cancel)).GroupBy(d => d.Session))
            {
                if (failures >= FailuresBeforeStopping) return;
                await using var receiver = await Session(entity, session.Key, cancel);
                if (receiver is null)
                {
                    problem = $"Another app is using the session {session.Key}. Try again when it’s done.";
                    return;
                }
                try
                {
                    await TakeDeferred(receiver, [.. session.Select(d => d.Sequence)]);
                }
                finally
                {
                    await ReleaseAll(receiver, held);
                    held.Clear();
                }
            }
        }

        async Task<List<ServiceBusReceivedMessage>> Act(ServiceBusReceiver receiver, IReadOnlyList<ServiceBusReceivedMessage> matched, long received)
        {
            var late = new List<ServiceBusReceivedMessage>();
            var chunks = (byPartition ? matched.GroupBy(PartitionOf).SelectMany(ChunkBySize) : ChunkBySize(matched)).SelectMany(c => drip is null ? [c] : c.Chunk(drip.Step).Select(part => part.ToList()));
            await Parallel.ForEachAsync(chunks, new ParallelOptions { MaxDegreeOfParallelism = byPartition ? 16 : 1 }, async (chunk, _) =>
            {
                lock (gate)
                {
                    if (failures >= FailuresBeforeStopping || cancel.IsCancellationRequested)
                    {
                        held.AddRange(chunk);
                        return;
                    }
                }
                try
                {
                    if (drip is not null)
                    {
                        if (!IsLate()) await drip.Take(chunk.Count, cancel);
                        if (IsLate())
                        {
                            lock (gate) late.AddRange(chunk);
                            return;
                        }
                    }
                    var kept = await act(receiver, chunk);
                    lock (gate)
                    {
                        notRemoved += kept;
                        done += chunk.Count - kept;
                        foreach (var message in chunk) wanted.Remove(message.SequenceNumber);
                        progress.Report(done + notRemoved);
                    }
                }
                catch (OperationCanceledException)
                {
                    lock (gate) held.AddRange(chunk);
                }
                catch (Exception failure) when (failure is ServiceBusException or InvalidOperationException or UnauthorizedAccessException)
                {
                    lock (gate)
                    {
                        failures = failure is CopyFailedException or UnsureSendException ? FailuresBeforeStopping : failures + 1;
                        unsure += (failure as UnsureSendException)?.Count ?? 0;
                        problem = FirstLine(failure);
                        held.AddRange(chunk);
                        foreach (var message in chunk) wanted.Remove(message.SequenceNumber);
                    }
                }
            });
            if (cancel.IsCancellationRequested) held.AddRange(late);
            cancel.ThrowIfCancellationRequested();
            return late;

            bool IsLate() => Stopwatch.GetElapsedTime(received) > SafelyLocked;
        }
    }

    private async Task<IReadOnlyList<(long Sequence, string Session)>> FindDeferred(BusEntity entity, Shelf shelf, IReadOnlySet<long> wanted, CancellationToken cancel)
    {
        var found = new List<(long, string)>();
        await using var receiver = Receiver(entity, shelf, ServiceBusReceiveMode.PeekLock);
        var next = -1L;
        foreach (var sequence in wanted.Order().ToList())
        {
            if (sequence < next) continue;
            await _pace.Take(PeekSize, cancel);
            var page = await receiver.PeekMessagesAsync(PeekSize, sequence, cancel);
            _pace.Settle(PeekSize, page.Sum(Credits));
            if (page.Count == 0) break;
            found.AddRange(page.Where(m => m.State == ServiceBusMessageState.Deferred && wanted.Contains(m.SequenceNumber)).Select(m => (m.SequenceNumber, m.SessionId ?? "")));
            next = page[^1].SequenceNumber + 1;
        }
        return found;
    }

    private static async Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveDeferred(ServiceBusReceiver receiver, long[] sequences, CancellationToken cancel)
    {
        try
        {
            return await receiver.ReceiveDeferredMessagesAsync(sequences, cancel);
        }
        catch (ServiceBusException missing) when (missing.Reason == ServiceBusFailureReason.MessageNotFound)
        {
            if (sequences.Length == 1) return [];
            var half = sequences.Length / 2;
            return [.. await ReceiveDeferred(receiver, sequences[..half], cancel), .. await ReceiveDeferred(receiver, sequences[half..], cancel)];
        }
    }

    private async Task<ServiceBusSessionReceiver?> Session(BusEntity entity, string id, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(SessionWait);
        try
        {
            return entity.Kind == EntityKind.Subscription
                ? await _client.AcceptSessionAsync(entity.Topic, entity.Name, id, cancellationToken: limit.Token)
                : await _client.AcceptSessionAsync(entity.Name, id, cancellationToken: limit.Token);
        }
        catch (Exception busy) when (!cancel.IsCancellationRequested && busy is OperationCanceledException or ServiceBusException { Reason: ServiceBusFailureReason.SessionCannotBeLocked or ServiceBusFailureReason.ServiceTimeout })
        {
            return null;
        }
    }

    public async Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel)
    {
        var scheduled = new List<ScheduledMessage>(times.Count);
        var (sent, failures, problem) = (0, 0, "");
        var gate = new Lock();
        var size = message.Body.Length + message.Properties.Sum(p => (p.Key.Length + (p.Value.ToString()?.Length ?? 0)) * 2);
        var credits = size / CreditBytes + 1;
        await using var sender = _client.CreateSender(target.SendTarget);
        try
        {
            await Parallel.ForAsync(0, times.Count, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancel }, async (i, token) =>
            {
                if (Volatile.Read(ref failures) >= FailuresBeforeStopping) return;
                await _pace.Take(credits, token);
                try
                {
                    var next = Write(message, i, times.Count);
                    if (times[i] is { } time)
                    {
                        var sequence = await sender.ScheduleMessageAsync(next, time, CancellationToken.None);
                        lock (gate) scheduled.Add(new ScheduledMessage(sequence, time));
                    }
                    else
                    {
                        await sender.SendMessageAsync(next, CancellationToken.None);
                        Interlocked.Increment(ref sent);
                    }
                    lock (gate) progress.Report(sent + scheduled.Count);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    Interlocked.Increment(ref failures);
                    lock (gate) problem = FirstLine(failure);
                }
            });
        }
        catch (OperationCanceledException)
        {
            problem = "Stopped before finishing.";
        }
        return new SendOutcome(sent, [.. scheduled.OrderBy(s => s.Time)], problem);
    }

    private static ServiceBusMessage Write(Outgoing message, int index, int total)
    {
        var written = new ServiceBusMessage(message.Body) { MessageId = message.IdFor(index, total) };
        if (message.Subject.Length > 0) written.Subject = message.Subject;
        if (message.CorrelationId.Length > 0) written.CorrelationId = message.CorrelationId;
        if (message.SessionId.Length > 0) written.SessionId = message.SessionId;
        if (message.ContentType.Length > 0) written.ContentType = message.ContentType;
        if (message.ReplyTo.Length > 0) written.ReplyTo = message.ReplyTo;
        if (message.ReplyToSessionId.Length > 0) written.ReplyToSessionId = message.ReplyToSessionId;
        if (message.To.Length > 0) written.To = message.To;
        foreach (var (name, value) in message.Properties) written.ApplicationProperties[name] = value is System.Text.Json.JsonElement part ? part.GetRawText() : value;
        return written;
    }

    public async Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel)
    {
        var (done, gone, problem) = (0, 0, "");
        await using var sender = _client.CreateSender(target.SendTarget);
        await Parallel.ForEachAsync(sequences, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancel }, async (sequence, token) =>
        {
            await _pace.Take(1, token);
            try
            {
                await sender.CancelScheduledMessageAsync(sequence, token);
                Interlocked.Increment(ref done);
            }
            catch (ServiceBusException missing) when (missing.Reason == ServiceBusFailureReason.MessageNotFound)
            {
                Interlocked.Increment(ref gone);
            }
            catch (Exception failure) when (failure is ServiceBusException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
            {
                Volatile.Write(ref problem, FirstLine(failure));
            }
        });
        return new BatchOutcome(done, gone, 0, problem);
    }

    private static string PartitionOf(ServiceBusReceivedMessage message) => message.PartitionKey ?? message.SessionId ?? "";

    private static IEnumerable<List<ServiceBusReceivedMessage>> ChunkBySize(IEnumerable<ServiceBusReceivedMessage> messages) => ChunkBySize(messages, SizeOf);

    private static IEnumerable<List<T>> ChunkBySize<T>(IEnumerable<T> messages, Func<T, int> sizeOf)
    {
        const int maximumBytes = 160 * 1024;
        var chunk = new List<T>();
        var bytes = 0;
        foreach (var message in messages)
        {
            var size = sizeOf(message);
            if (chunk.Count > 0 && bytes + size > maximumBytes)
            {
                yield return chunk;
                (chunk, bytes) = ([], 0);
            }
            chunk.Add(message);
            bytes += size;
        }
        if (chunk.Count > 0) yield return chunk;
    }

    private static int Credits(ServiceBusReceivedMessage message) => (SizeOf(message) + CreditBytes - 1) / CreditBytes;

    private static int SizeOf(ServiceBusMessage message) => 1024 + message.Body.ToMemory().Length + message.ApplicationProperties.Sum(p => (p.Key.Length + (p.Value?.ToString()?.Length ?? 0)) * 2);

    private static int SizeOf(ServiceBusReceivedMessage message)
    {
        var size = 1024 + message.ApplicationProperties.Sum(p => (p.Key.Length + (p.Value?.ToString()?.Length ?? 0)) * 2);
        return message.GetRawAmqpMessage().Body.TryGetData(out var data) ? size + data!.Sum(d => d.Length) : size + 64 * 1024;
    }

    private static async Task<int> CompleteAll(ServiceBusReceiver receiver, IReadOnlyList<ServiceBusReceivedMessage> messages, ConcurrentBag<long>? notRemoved = null)
    {
        var left = 0;
        await Parallel.ForEachAsync(messages, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (message, _) =>
        {
            try
            {
                await receiver.CompleteMessageAsync(message, CancellationToken.None);
            }
            catch (ServiceBusException)
            {
                Interlocked.Increment(ref left);
                notRemoved?.Add(message.SequenceNumber);
            }
        });
        return left;
    }

    private static Task ReleaseAll(ServiceBusReceiver receiver, List<ServiceBusReceivedMessage> held) =>
        Parallel.ForEachAsync(held, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (message, _) =>
        {
            try
            {
                await receiver.AbandonMessageAsync(message, cancellationToken: CancellationToken.None);
            }
            catch (ServiceBusException)
            {
            }
        });

    public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel) => Clear(entity, shelf, null, progress, cancel);

    public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, KeepCopies keep, IProgress<int> progress, CancellationToken cancel) => Clear(entity, shelf, keep, progress, cancel);

    private async Task<BatchOutcome> Clear(BusEntity entity, Shelf shelf, KeepCopies? keep, IProgress<int> progress, CancellationToken cancel)
    {
        var done = 0;
        var stuck = 0;
        var saved = new HashSet<long>();
        var mode = keep is null ? ServiceBusReceiveMode.ReceiveAndDelete : ServiceBusReceiveMode.PeekLock;
        try
        {
            if (entity.RequiresSession && shelf == Shelf.Active)
            {
                while (await HoldsMore(entity, shelf, cancel))
                {
                    await using var session = await NextSession(entity, mode, cancel);
                    if (session is null) return new BatchOutcome(done, 0, 0, "Another app is using the sessions that are left. Try again when it’s done.");
                    await Empty(session);
                }
            }
            else
            {
                await using var receiver = Receiver(entity, shelf, mode);
                await Empty(receiver);
                if (await HoldsActive(entity, shelf, cancel)) return new BatchOutcome(done, 0, 0, "Some messages are still there. Another app may be working on them, or new ones arrived. Try again to delete the rest.");
            }
            return new BatchOutcome(done, 0, 0, "");
        }
        catch (OperationCanceledException)
        {
            return new BatchOutcome(done, 0, 0, "Stopped before finishing.");
        }
        catch (Exception failure) when (failure is ServiceBusException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new BatchOutcome(done, 0, 0, FirstLine(failure));
        }

        async Task KeepThenRemove(ServiceBusReceiver receiver, IReadOnlyList<ServiceBusReceivedMessage> batch, KeepCopies save)
        {
            try
            {
                await _pace.Take(batch.Count, cancel);
                var fresh = batch.Where(m => !saved.Contains(m.SequenceNumber)).ToList();
                if (fresh.Count > 0) await save([.. fresh.Select(Pack)]);
                saved.UnionWith(fresh.Select(m => m.SequenceNumber));
            }
            catch (Exception stopped) when (stopped is CopyFailedException or OperationCanceledException)
            {
                await ReleaseAll(receiver, [.. batch]);
                throw;
            }
            var left = await CompleteAll(receiver, batch);
            stuck = left == batch.Count ? stuck + 1 : 0;
            done += batch.Count - left;
            if (stuck == FailuresBeforeStopping) throw new InvalidOperationException($"Service Bus kept {Plans.ActionPlan.Messages(left)}. Refresh and try again.");
        }

        async Task Empty(ServiceBusReceiver receiver)
        {
            var emptyReads = 0;
            var patient = receiver is not ServiceBusSessionReceiver && !entity.IsPartitioned;
            while (true)
            {
                if (patient && !await HoldsNext(entity, shelf, cancel)) return;
                await _pace.Take(BatchSize, cancel);
                var batch = await receiver.ReceiveMessagesAsync(BatchSize, patient ? PatientWait : ReceiveWait, cancel);
                _pace.Settle(BatchSize, batch.Sum(Credits));
                if (batch.Count == 0)
                {
                    if (patient || receiver is ServiceBusSessionReceiver || ++emptyReads == EmptyReadLimit || !await HoldsActive(entity, shelf, cancel)) return;
                    continue;
                }
                emptyReads = 0;
                if (keep is null) done += batch.Count;
                else await KeepThenRemove(receiver, batch, keep);
                progress.Report(done);
                if (batch.Count < BatchSize && !entity.IsPartitioned && !await HoldsMore(entity, shelf, cancel)) return;
            }
        }
    }

    private async Task<bool> HoldsMore(BusEntity entity, Shelf shelf, CancellationToken cancel) =>
        await FirstMessages(entity, shelf, cancel) is var page && (page.Count == BatchSize || page.Any(IsActive));

    private async Task<bool> HoldsActive(BusEntity entity, Shelf shelf, CancellationToken cancel) =>
        (await FirstMessages(entity, shelf, cancel)).Any(IsActive);

    private static bool IsActive(ServiceBusReceivedMessage message) => message.State == ServiceBusMessageState.Active;

    private async Task<bool> HoldsNext(BusEntity entity, Shelf shelf, CancellationToken cancel) =>
        await FirstMessages(entity, shelf, cancel, 1) is [var next] && (IsActive(next) || await HoldsMore(entity, shelf, cancel));

    private async Task<IReadOnlyList<ServiceBusReceivedMessage>> FirstMessages(BusEntity entity, Shelf shelf, CancellationToken cancel, int count = BatchSize)
    {
        await using var receiver = Receiver(entity, shelf, ServiceBusReceiveMode.PeekLock);
        await _pace.Take(count, cancel);
        var page = await receiver.PeekMessagesAsync(count, 0, cancel);
        _pace.Settle(count, page.Sum(Credits));
        return page;
    }

    private async Task<ServiceBusReceiver?> NextSession(BusEntity entity, ServiceBusReceiveMode mode, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(SessionWait);
        var options = new ServiceBusSessionReceiverOptions { ReceiveMode = mode };
        try
        {
            return entity.Kind == EntityKind.Subscription
                ? await _client.AcceptNextSessionAsync(entity.Topic, entity.Name, options, limit.Token)
                : await _client.AcceptNextSessionAsync(entity.Name, options, limit.Token);
        }
        catch (Exception none) when (!cancel.IsCancellationRequested && none is OperationCanceledException or ServiceBusException { Reason: ServiceBusFailureReason.ServiceTimeout })
        {
            return null;
        }
    }

    private ServiceBusReceiver Receiver(BusEntity entity, Shelf shelf, ServiceBusReceiveMode mode)
    {
        var options = new ServiceBusReceiverOptions
        {
            ReceiveMode = mode,
            SubQueue = shelf switch { Shelf.DeadLetters => SubQueue.DeadLetter, Shelf.NotDelivered => SubQueue.TransferDeadLetter, _ => SubQueue.None },
        };
        return entity.Kind == EntityKind.Subscription
            ? _client.CreateReceiver(entity.Topic, entity.Name, options)
            : _client.CreateReceiver(entity.Name, options);
    }

    private static ServiceBusMessage Copy(ServiceBusReceivedMessage original, ResendOptions options)
    {
        var copy = new ServiceBusMessage(original);
        if (!options.KeepMessageIds) copy.MessageId = options.IdFor(original.SequenceNumber, "");
        if (options.EditedBodies.TryGetValue(original.SequenceNumber, out var body)) copy.Body = BinaryData.FromBytes(Packed.Like(original.Body.ToMemory(), body));
        if (options.EditedProperties.TryGetValue(original.SequenceNumber, out var properties))
            foreach (var (name, value) in properties) copy.ApplicationProperties[name] = PropertyValue.Widen(original.ApplicationProperties.GetValueOrDefault(name), value);
        return copy;
    }

    private static BusMessage Read(ServiceBusReceivedMessage message, Unpacker unpacker)
    {
        var raw = message.GetRawAmqpMessage().Body;
        var isData = raw.TryGetData(out _);
        object? value = null;
        var isShown = isData || raw.TryGetValue(out value);
        ReadOnlyMemory<byte> body = isData
            ? message.Body.ToMemory()
            : System.Text.Encoding.UTF8.GetBytes(isShown ? value?.ToString() ?? "" : "This message holds an AMQP sequence, which Peekbus can't show yet.");
        var text = isData ? unpacker.Read(body) : null;
        return new BusMessage
        {
            Sequence = message.SequenceNumber,
            Enqueued = message.EnqueuedTime,
            Body = text ?? body,
            PackedSize = text is null ? 0 : body.Length,
            IsEditable = isData,
            IsPlaceholder = !isShown,
            Subject = message.Subject ?? "",
            MessageId = message.MessageId ?? "",
            CorrelationId = message.CorrelationId ?? "",
            SessionId = message.SessionId ?? "",
            ContentType = message.ContentType ?? "",
            ReplyTo = message.ReplyTo ?? "",
            ReplyToSessionId = message.ReplyToSessionId ?? "",
            To = message.To ?? "",
            GoingTo = Destination(message.GetRawAmqpMessage()),
            ScheduledFor = message.State == ServiceBusMessageState.Scheduled ? message.ScheduledEnqueueTime : null,
            IsDeferred = message.State == ServiceBusMessageState.Deferred,
            DeliveryCount = message.DeliveryCount,
            DeadLetterReason = message.DeadLetterReason ?? "",
            DeadLetterDescription = message.DeadLetterErrorDescription ?? "",
            Properties = [.. message.ApplicationProperties
                .Where(p => p.Key is not ("DeadLetterReason" or "DeadLetterErrorDescription"))
                .Select(p => new MessageProperty(p.Key, PropertyText(p.Value), p.Value))],
        };
    }

    private static string Destination(AmqpAnnotatedMessage raw) =>
        raw.DeliveryAnnotations.TryGetValue("x-opt-transfer-destination", out var place) && Uri.TryCreate(place?.ToString(), UriKind.Absolute, out var address) ? Uri.UnescapeDataString(address.AbsolutePath.Trim('/')) : "";

    private static string PropertyText(object? value) => value switch
    {
        DateTime time => time.ToString("O"),
        DateTimeOffset time => time.ToString("O"),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    private static string FirstLine(Exception failure) => failure.Message.Split('\n', 2)[0].Trim();

    public async ValueTask DisposeAsync()
    {
        await _peekers.DisposeAsync();
        await _client.DisposeAsync();
    }
}

internal sealed class UnsureSendException(string message, int count) : InvalidOperationException(message)
{
    public int Count => count;
}

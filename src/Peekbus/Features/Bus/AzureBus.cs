using System.Collections.Concurrent;
using Azure;
using Azure.Core;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Peekbus.Features.Bus;

public sealed class AzureBus : IBus
{
    private const int BatchSize = 100;
    private const int FailuresBeforeStopping = 3;
    private const int PeekSize = 250;
    private const int ManagementCredits = 10;
    private const int CreditBytes = 8 * 1024;
    private const string EmulatorFlag = "UseDevelopmentEmulator=true";
    private static readonly TimeSpan ReceiveWait = TimeSpan.FromSeconds(3);

    private readonly ServiceBusClient _client;
    private readonly ServiceBusAdministrationClient _admin;
    private readonly ConcurrentDictionary<string, ServiceBusReceiver> _peekers = new();

    private readonly Pace _pace = Pace.ForStandardTier();
    private readonly bool _isEmulator;
    private bool _knowsTier;

    private AzureBus(ServiceBusClient client, ServiceBusAdministrationClient admin, bool isEmulator)
    {
        (_client, _admin, _isEmulator, _knowsTier) = (client, admin, isEmulator, isEmulator);
        if (isEmulator) _pace.Lift();
    }

    public static AzureBus FromConnectionString(string connectionString) =>
        FromConnectionString(connectionString, EmulatorAdministration(connectionString));

    public static AzureBus FromConnectionString(string connectionString, string administrationConnectionString) =>
        new(new ServiceBusClient(connectionString), new ServiceBusAdministrationClient(administrationConnectionString, Administration()), IsEmulator(connectionString));

    public static AzureBus FromCredential(string host, TokenCredential credential) =>
        new(new ServiceBusClient(host, credential), new ServiceBusAdministrationClient(host, credential, Administration()), false);

    private static bool IsEmulator(string connectionString) => connectionString.Contains(EmulatorFlag, StringComparison.OrdinalIgnoreCase);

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
        var parts = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
            if (parts[i].StartsWith("Endpoint=", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(parts[i]["Endpoint=".Length..], UriKind.Absolute, out var uri))
                parts[i] = $"Endpoint=sb://{uri.Host}:5300";
        return string.Join(';', parts);
    }

    public async Task<IReadOnlyList<BusEntity>> ListEntities(CancellationToken cancel)
    {
        await FindTier(cancel);
        var queues = ListQueues(cancel);
        var topics = ListTopics(cancel);
        await Task.WhenAll(queues, topics);
        BusEntity[] entities = [.. (await topics), .. (await queues)];
        if (_isEmulator) await CountByPeeking(entities, cancel);
        return entities;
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
            if (!entities[i].HoldsMessages) return;
            var active = await Peek(entities[i], Shelf.Active, 0, BusEntity.PeekedCountLimit, token);
            var dead = await Peek(entities[i], Shelf.DeadLetters, 0, BusEntity.PeekedCountLimit, token);
            entities[i] = entities[i] with { Active = active.Count, DeadLetters = dead.Count, CountsByPeeking = true };
        });

    private async Task<List<BusEntity>> ListQueues(CancellationToken cancel)
    {
        await _pace.Take(2 * ManagementCredits, cancel);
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
                Scheduled = count?.ScheduledMessageCount ?? 0,
                RequiresSession = q.RequiresSession,
                DetectsDuplicates = q.RequiresDuplicateDetection,
                ForwardsTo = q.ForwardTo ?? "",
            };
        })];
    }

    private async Task<List<BusEntity>> ListTopics(CancellationToken cancel)
    {
        await _pace.Take(ManagementCredits, cancel);
        var topics = await Collect(_admin.GetTopicsAsync(cancel), cancel);
        var subscriptions = new List<BusEntity>[topics.Count];
        await Parallel.ForAsync(0, topics.Count, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancel },
            async (i, token) => subscriptions[i] = await ListSubscriptions(topics[i], token));
        var all = new List<BusEntity>();
        for (var i = 0; i < topics.Count; i++)
        {
            all.Add(new BusEntity(EntityKind.Topic, topics[i].Name) { DetectsDuplicates = topics[i].RequiresDuplicateDetection });
            all.AddRange(subscriptions[i]);
        }
        return all;
    }

    private async Task<List<BusEntity>> ListSubscriptions(TopicProperties topic, CancellationToken cancel)
    {
        await _pace.Take(2 * ManagementCredits, cancel);
        var counts = Collect(_admin.GetSubscriptionsRuntimePropertiesAsync(topic.Name, cancel), cancel);
        var settings = Collect(_admin.GetSubscriptionsAsync(topic.Name, cancel), cancel);
        await Task.WhenAll(counts, settings);
        var byName = (await counts).ToDictionary(s => s.SubscriptionName, StringComparer.OrdinalIgnoreCase);
        return [.. (await settings).Select(s =>
        {
            byName.TryGetValue(s.SubscriptionName, out var count);
            return new BusEntity(EntityKind.Subscription, s.SubscriptionName, topic.Name)
            {
                Active = count?.ActiveMessageCount ?? 0,
                DeadLetters = count?.DeadLetterMessageCount ?? 0,
                RequiresSession = s.RequiresSession,
                DetectsDuplicates = topic.RequiresDuplicateDetection,
                ForwardsTo = s.ForwardTo ?? "",
            };
        })];
    }

    private static async Task<List<T>> Collect<T>(IAsyncEnumerable<T> source, CancellationToken cancel)
    {
        var items = new List<T>();
        await foreach (var item in source.WithCancellation(cancel)) items.Add(item);
        return items;
    }

    public async Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel)
    {
        var receiver = _peekers.GetOrAdd($"{shelf}:{entity.Key}", _ => Receiver(entity, shelf, ServiceBusReceiveMode.PeekLock));
        var messages = new List<BusMessage>(count);
        while (messages.Count < count)
        {
            var size = Math.Min(count - messages.Count, PeekSize);
            await _pace.Take(size, cancel);
            var page = await receiver.PeekMessagesAsync(size, fromSequence, cancel);
            _pace.Settle(size, page.Sum(Credits));
            if (page.Count == 0) break;
            foreach (var message in page) messages.Add(Read(message));
            fromSequence = page[^1].SequenceNumber + 1;
        }
        return messages;
    }

    public Task<BatchOutcome> ResendDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel) =>
        Sweep(entity, sequences, progress, async (receiver, matched) =>
        {
            await _pace.Take(matched.Sum(Credits) + matched.Count, cancel);
            await using var sender = _client.CreateSender(entity.SendTarget);
            await sender.SendMessagesAsync(matched.Select(m => Copy(m, options)), cancel);
            return await CompleteAll(receiver, matched);
        }, cancel);

    public Task<BatchOutcome> DeleteDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel) =>
        Sweep(entity, sequences, progress, async (receiver, matched) =>
        {
            await _pace.Take(matched.Count, cancel);
            var left = await CompleteAll(receiver, matched);
            return left == 0 ? 0 : throw new InvalidOperationException($"Service Bus kept {left} of these messages. Refresh and try again.");
        }, cancel);

    private async Task<BatchOutcome> Sweep(
        BusEntity entity, IReadOnlyCollection<long> sequences, IProgress<int> progress,
        Func<ServiceBusReceiver, IReadOnlyList<ServiceBusReceivedMessage>, Task<int>> act, CancellationToken cancel)
    {
        var wanted = sequences.ToHashSet();
        var seen = new HashSet<long>();
        var held = new List<ServiceBusReceivedMessage>();
        var (done, notRemoved, failures, problem) = (0, 0, 0, "");
        await using var receiver = Receiver(entity, Shelf.DeadLetters, ServiceBusReceiveMode.PeekLock);
        try
        {
            while (wanted.Count > 0 && failures < FailuresBeforeStopping)
            {
                await _pace.Take(BatchSize, cancel);
                var batch = await receiver.ReceiveMessagesAsync(BatchSize, ReceiveWait, cancel);
                _pace.Settle(BatchSize, batch.Sum(Credits));
                var fresh = batch.Where(m => seen.Add(m.SequenceNumber)).ToList();
                if (fresh.Count == 0)
                {
                    held.AddRange(batch);
                    break;
                }
                var matched = fresh.Where(m => wanted.Contains(m.SequenceNumber)).OrderBy(m => m.SequenceNumber).ToList();
                held.AddRange(batch.Except(matched));
                foreach (var chunk in ChunkBySize(matched))
                {
                    if (failures >= FailuresBeforeStopping || cancel.IsCancellationRequested)
                    {
                        held.AddRange(chunk);
                        continue;
                    }
                    try
                    {
                        notRemoved += await act(receiver, chunk);
                        done += chunk.Count;
                        foreach (var message in chunk) wanted.Remove(message.SequenceNumber);
                        progress.Report(done);
                    }
                    catch (Exception failure) when (failure is ServiceBusException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        failures++;
                        problem = FirstLine(failure);
                        held.AddRange(chunk);
                        foreach (var message in chunk) wanted.Remove(message.SequenceNumber);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            problem = "Stopped before finishing.";
        }
        finally
        {
            await ReleaseAll(receiver, held);
        }
        return new BatchOutcome(done, problem.Length == 0 ? wanted.Count : 0, notRemoved, problem);
    }

    private static IEnumerable<List<ServiceBusReceivedMessage>> ChunkBySize(List<ServiceBusReceivedMessage> messages)
    {
        const int maximumBytes = 160 * 1024;
        var chunk = new List<ServiceBusReceivedMessage>();
        var bytes = 0;
        foreach (var message in messages)
        {
            var size = SizeOf(message);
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

    private static int SizeOf(ServiceBusReceivedMessage message)
    {
        var size = 1024 + message.ApplicationProperties.Sum(p => (p.Key.Length + (p.Value?.ToString()?.Length ?? 0)) * 2);
        return message.GetRawAmqpMessage().Body.TryGetData(out var data) ? size + data!.Sum(d => d.Length) : size + 64 * 1024;
    }

    private static async Task<int> CompleteAll(ServiceBusReceiver receiver, IReadOnlyList<ServiceBusReceivedMessage> messages)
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

    public async Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel)
    {
        var done = 0;
        await using var receiver = Receiver(entity, shelf, ServiceBusReceiveMode.ReceiveAndDelete);
        try
        {
            while (true)
            {
                await _pace.Take(BatchSize, cancel);
                var batch = await receiver.ReceiveMessagesAsync(BatchSize, ReceiveWait, cancel);
                _pace.Settle(BatchSize, batch.Sum(Credits));
                if (batch.Count == 0) return new BatchOutcome(done, 0, 0, "");
                done += batch.Count;
                progress.Report(done);
            }
        }
        catch (OperationCanceledException)
        {
            return new BatchOutcome(done, 0, 0, "Stopped before finishing.");
        }
        catch (Exception failure) when (failure is ServiceBusException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new BatchOutcome(done, 0, 0, FirstLine(failure));
        }
    }

    private ServiceBusReceiver Receiver(BusEntity entity, Shelf shelf, ServiceBusReceiveMode mode)
    {
        var options = new ServiceBusReceiverOptions
        {
            ReceiveMode = mode,
            SubQueue = shelf == Shelf.DeadLetters ? SubQueue.DeadLetter : SubQueue.None,
        };
        return entity.Kind == EntityKind.Subscription
            ? _client.CreateReceiver(entity.Topic, entity.Name, options)
            : _client.CreateReceiver(entity.Name, options);
    }

    private static ServiceBusMessage Copy(ServiceBusReceivedMessage original, ResendOptions options)
    {
        var copy = new ServiceBusMessage(original);
        if (!options.KeepMessageIds) copy.MessageId = Guid.NewGuid().ToString("N");
        if (options.EditedBodies.TryGetValue(original.SequenceNumber, out var body)) copy.Body = BinaryData.FromString(body);
        return copy;
    }

    private static BusMessage Read(ServiceBusReceivedMessage message)
    {
        var raw = message.GetRawAmqpMessage().Body;
        var isData = raw.TryGetData(out _);
        ReadOnlyMemory<byte> body = isData
            ? message.Body.ToMemory()
            : System.Text.Encoding.UTF8.GetBytes(raw.TryGetValue(out var value) ? value?.ToString() ?? "" : "This message holds an AMQP sequence, which Peekbus can't show yet.");
        return new BusMessage
        {
            Sequence = message.SequenceNumber,
            Enqueued = message.EnqueuedTime,
            Body = body,
            IsEditable = isData,
            Subject = message.Subject ?? "",
            MessageId = message.MessageId ?? "",
            CorrelationId = message.CorrelationId ?? "",
            SessionId = message.SessionId ?? "",
            ContentType = message.ContentType ?? "",
            DeliveryCount = message.DeliveryCount,
            DeadLetterReason = message.DeadLetterReason ?? "",
            DeadLetterDescription = message.DeadLetterErrorDescription ?? "",
            Properties = [.. message.ApplicationProperties
                .Where(p => p.Key is not ("DeadLetterReason" or "DeadLetterErrorDescription"))
                .Select(p => new MessageProperty(p.Key, p.Value?.ToString() ?? ""))],
        };
    }

    private static string FirstLine(Exception failure) => failure.Message.Split('\n', 2)[0].Trim();

    public async ValueTask DisposeAsync()
    {
        foreach (var peeker in _peekers.Values) await peeker.DisposeAsync();
        await _client.DisposeAsync();
    }
}

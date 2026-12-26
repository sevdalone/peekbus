using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Peekbus.Features.Bus;
using RabbitMQ.Client;

namespace Peekbus.Features.Rabbit;

public class RabbitException(string message, HttpStatusCode? status = null) : InvalidOperationException(message)
{
    public HttpStatusCode? Status => status;
}

public sealed class RabbitBus : IBus
{
    public const int MostAtOnce = 1_000;
    public const int MostFromQuorum = 32;
    public const int BodyLimit = 32 * 1024;
    private const int PageSize = 500;
    private const int MostPages = 200;
    private const int MostKept = 16;
    private const long LargestAnswer = 128L * 1024 * 1024;
    private const string TooLarge = "RabbitMQ’s answer was larger than Peekbus accepts, so it stopped reading.";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private const int Window = 50;
    private const long WindowBytes = 16L * 1024 * 1024;
    private static readonly TimeSpan LineRest = TimeSpan.FromMinutes(1);

    private readonly HttpClient _client;
    private readonly RabbitAddress _address;
    private readonly IRabbitLine _line;
    private long _lineRestsUntil;
    private List<RabbitListener>? _listeners;
    private readonly string _virtualHost;
    private readonly ConcurrentDictionary<string, (long Turn, IReadOnlyList<BusMessage> Messages)> _read = new();
    private long _turn;
    private Version? _version;

    public RabbitBus(RabbitAddress address, string password) : this(address, password, null, null)
    {
    }

    internal RabbitBus(RabbitAddress address, string password, HttpMessageHandler? handler, IRabbitLine? line)
    {
        _address = address;
        _line = line ?? new RabbitLine(FindLine, address, password);
        _virtualHost = PathPart(address.VirtualHost);
        _client = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All, UseProxy = !address.Management.IsLoopback, MaxConnectionsPerServer = 8 })
        {
            BaseAddress = address.Management, Timeout = Patience, MaxResponseContentBufferSize = LargestAnswer,
        };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{address.User}:{password}")));
    }

    public async Task Check(CancellationToken cancel)
    {
        _version = await ReadVersion(cancel);
        try
        {
            await Get($"api/queues/{_virtualHost}?page=1&page_size=1&disable_stats=true&enable_queue_totals=true", RabbitJson.Default.RabbitPageRabbitQueue, cancel);
        }
        catch (RabbitException missing) when (missing.Status is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new RabbitException($"The user name and password work, but there is no virtual host {Uri.UnescapeDataString(_virtualHost)} this user may see.", missing.Status);
        }
        if (_address.Messages.Length > 0 && _line is RabbitLine line) await line.Open(cancel);
    }

    public Task<IReadOnlyList<BusEntity>> ListEntities(IProgress<Listing>? progress, CancellationToken cancel) => Task.Run(() => List(cancel), cancel);

    private async Task<IReadOnlyList<BusEntity>> List(CancellationToken cancel)
    {
        var version = ReadVersion(cancel);
        var queues = Pages($"api/queues/{_virtualHost}?disable_stats=true&enable_queue_totals=true", RabbitJson.Default.RabbitPageRabbitQueue, cancel);
        var exchanges = Pages($"api/exchanges/{_virtualHost}?disable_stats=true", RabbitJson.Default.RabbitPageRabbitExchange, cancel);
        var bindings = Get($"api/bindings/{_virtualHost}", RabbitJson.Default.ListRabbitBinding, cancel);
        var policies = Policies(cancel);
        await Task.WhenAll(version, queues, exchanges, bindings, policies);
        _version = await version;
        return RabbitTopology.Build(await queues, await exchanges, await bindings, await policies, _version);
    }

    public async Task<OneDescribed> DescribeOne(BusEntity entity, CancellationToken cancel)
    {
        var isExchange = entity.Kind == EntityKind.Topic;
        var path = $"api/{(isExchange ? "exchanges" : "queues")}/{_virtualHost}/{PathPart(entity.Name)}";
        var bindings = Get($"{path}/bindings{(isExchange ? "/source" : "")}", RabbitJson.Default.ListRabbitBinding, cancel);
        var settings = isExchange ? RabbitSettings.Of(await Get(path, RabbitJson.Default.RabbitExchange, cancel))
            : RabbitSettings.Of(await Get($"{path}?disable_stats=true&enable_queue_totals=true", RabbitJson.Default.RabbitQueue, cancel));
        return new OneDescribed(settings, "Bindings", isExchange ? "No bindings, so messages sent here are lost." : "No bindings. Apps can still send to this queue by name.") { Rules = RabbitSettings.Bindings(await bindings, isExchange) };
    }

    public async Task<IReadOnlyList<Described>> Describe(CancellationToken cancel)
    {
        var queues = Pages($"api/queues/{_virtualHost}?disable_stats=true&enable_queue_totals=true", RabbitJson.Default.RabbitPageRabbitQueue, cancel);
        var exchanges = Pages($"api/exchanges/{_virtualHost}?disable_stats=true", RabbitJson.Default.RabbitPageRabbitExchange, cancel);
        var bindings = Get($"api/bindings/{_virtualHost}", RabbitJson.Default.ListRabbitBinding, cancel);
        await Task.WhenAll(queues, exchanges, bindings);
        return RabbitSettings.Of(await queues, await exchanges, await bindings);
    }

    public async Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel)
    {
        if (!entity.HoldsMessages) return entity;
        if (entity.QueueType == "quorum" && await TryLine(async () => RabbitTopology.Counted(entity, await _line.Count(entity, cancel))) is { } counted) return counted;
        var queue = await Get($"api/queues/{_virtualHost}/{PathPart(entity.Name)}?disable_stats=true&enable_queue_totals=true", RabbitJson.Default.RabbitQueue, cancel);
        return RabbitTopology.Counted(entity, queue.MessagesReady ?? 0);
    }

    public async Task<IReadOnlyList<BusMessage>> Peek(BusEntity entity, Shelf shelf, long fromSequence, int count, CancellationToken cancel)
    {
        if (entity.OnlyShelf != shelf) return [];
        if (entity.ReadCost == ReadCost.Unreadable) throw new RabbitException("RabbitMQ doesn’t let Peekbus read streams.");
        if (fromSequence <= 1) Keep(entity.Name, await Read(entity, cancel));
        if (!_read.TryGetValue(entity.Name, out var kept)) return [];
        var read = kept.Messages;
        List<BusMessage> page = [.. read.Where(m => m.Sequence >= fromSequence).Take(count)];
        if (page.Count == 0 || page[^1].Sequence == read.Count) _read.TryRemove(entity.Name, out _);
        return page;
    }

    private void Keep(string queue, IReadOnlyList<BusMessage> messages)
    {
        _read[queue] = (Interlocked.Increment(ref _turn), messages);
        while (_read.Count > MostKept) _read.TryRemove(_read.MinBy(r => r.Value.Turn).Key, out _);
    }

    public Task<IReadOnlyList<BusMessage>?> PeekBack(BusEntity entity, Shelf shelf, long beforeSequence, int count, CancellationToken cancel) => Task.FromResult<IReadOnlyList<BusMessage>?>(null);

    private async Task<IReadOnlyList<BusMessage>> Read(BusEntity queue, CancellationToken cancel)
    {
        var isQuorum = queue is { QueueType: "quorum", ReadCost: ReadCost.MarksRedelivered };
        if (isQuorum && await TryLine(() => _line.Hold(queue, MostAtOnce, [], cancel)) is { } hold)
            await using (hold) return [.. hold.Messages.Select(m => m.Message)];
        using var request = Ask(HttpMethod.Post, $"api/queues/{_virtualHost}/{PathPart(queue.Name)}/get");
        request.Content = JsonContent.Create(new RabbitGet(isQuorum ? MostFromQuorum : MostAtOnce, "ack_requeue_true", "base64", BodyLimit), RabbitJson.Default.RabbitGet);
        var messages = await Send(request, async response =>
        {
            try
            {
                return await response.Content.ReadFromJsonAsync(RabbitJson.Default.ListRabbitMessage, cancel) ?? throw NotRabbit();
            }
            catch (JsonException)
            {
                throw new RabbitException("Peekbus can’t read a message in this queue. Its headers may be nested too deeply.");
            }
        }, cancel);
        if (messages.Any(m => m is not { Exchange: not null, RoutingKey: not null, Payload: not null })) throw NotRabbit();
        return RabbitMessages.ToBusMessages(messages, queue.Name);
    }

    private async Task<T?> TryLine<T>(Func<Task<T>> use) where T : class
    {
        if (Environment.TickCount64 < Volatile.Read(ref _lineRestsUntil)) return null;
        try
        {
            return await use();
        }
        catch (RabbitUnreachable)
        {
            Volatile.Write(ref _lineRestsUntil, Environment.TickCount64 + (long)LineRest.TotalMilliseconds);
            return null;
        }
    }

    private static string PathPart(string name) => name is not ("." or "..") ? Uri.EscapeDataString(name)
        : throw new RabbitException($"Peekbus can’t safely use the name “{name}” in a web address, so it did nothing.");

    private static HttpRequestMessage Ask(HttpMethod method, string path) => new(method, path);

    private async Task<AmqpPlace> FindLine(CancellationToken cancel)
    {
        var isEncrypted = _address.Management.Scheme == Uri.UriSchemeHttps;
        if (AmqpPlace.Parse(_address.Messages, isEncrypted) is { } typed) return typed;
        if (_listeners is null) await ReadVersion(cancel);
        var port = _listeners?.Find(l => l.Protocol == (isEncrypted ? "amqp/ssl" : "amqp"))?.Port;
        return new AmqpPlace(_address.Management.Host.Trim('[', ']'), port ?? (isEncrypted ? AmqpPlace.EncryptedPort : AmqpPlace.UsualPort), isEncrypted);
    }

    private async Task<Version> ReadVersion(CancellationToken cancel)
    {
        if (_version is { } known) return known;
        var overview = await Get("api/overview", RabbitJson.Default.RabbitOverview, cancel);
        _listeners = overview.Listeners ?? [];
        var text = overview.RabbitmqVersion ?? "";
        return Version.TryParse(new string([.. text.TakeWhile(c => char.IsAsciiDigit(c) || c == '.')]).TrimEnd('.'), out var version) ? version : new Version(0, 0);
    }

    private async Task<List<RabbitPolicy>> Policies(CancellationToken cancel)
    {
        try
        {
            return await Get($"api/policies/{_virtualHost}", RabbitJson.Default.ListRabbitPolicy, cancel);
        }
        catch (RabbitException refused) when (refused.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return [];
        }
    }

    private async Task<List<T>> Pages<T>(string path, JsonTypeInfo<RabbitPage<T>> type, CancellationToken cancel) where T : class
    {
        var total = 0L;
        var first = await Page(1);
        if (first.PageCount > MostPages) throw new RabbitException($"This virtual host has more than {MostPages * PageSize:N0} queues or exchanges, which is more than Peekbus can list.");
        var rest = await Task.WhenAll(Enumerable.Range(2, Math.Max(0, first.PageCount - 1)).Select(Page));
        return [.. rest.Prepend(first).SelectMany(p => p.Items ?? throw NotRabbit()).Select(item => item ?? throw NotRabbit())];

        async Task<RabbitPage<T>> Page(int number)
        {
            using var request = Ask(HttpMethod.Get, $"{path}&page={number}&page_size={PageSize}");
            return await Send(request, async response =>
            {
                if (Interlocked.Add(ref total, response.Content.Headers.ContentLength ?? 0) > LargestAnswer) throw new RabbitException(TooLarge);
                return await response.Content.ReadFromJsonAsync(type, cancel) ?? throw NotRabbit();
            }, cancel);
        }
    }

    private async Task<T> Get<T>(string path, JsonTypeInfo<T> type, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await Send(request, type, cancel);
    }

    private Task<T> Send<T>(HttpRequestMessage request, JsonTypeInfo<T> type, CancellationToken cancel) =>
        Send(request, async response => await response.Content.ReadFromJsonAsync(type, cancel) ?? throw NotRabbit(), cancel);

    private async Task<T> Send<T>(HttpRequestMessage request, Func<HttpResponseMessage, Task<T>> read, CancellationToken cancel)
    {
        try
        {
            using var response = await _client.SendAsync(request, cancel);
            if (!response.IsSuccessStatusCode) throw await Refused(response, cancel);
            return await read(response);
        }
        catch (HttpRequestException failure)
        {
            throw new RabbitException(failure.HttpRequestError switch
            {
                HttpRequestError.SecureConnectionError => "The server’s certificate isn’t trusted on this computer, so Peekbus didn’t connect.",
                HttpRequestError.ConfigurationLimitExceeded => TooLarge,
                _ => "Can’t reach this RabbitMQ server. Check the address, your network and VPN, and that its management plugin is on.",
            });
        }
        catch (JsonException)
        {
            throw NotRabbit();
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new RabbitException($"RabbitMQ didn’t answer within {Patience.TotalSeconds:F0} seconds.");
        }
    }

    private static RabbitException NotRabbit() => new("Something answered at this address, but it isn’t RabbitMQ’s management plugin. It usually uses port 15672, or 15671 with https.");

    private static async Task<RabbitException> Refused(HttpResponseMessage response, CancellationToken cancel)
    {
        var reason = "";
        try
        {
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
                if (answer.RootElement.TryGetProperty("reason", out var text)) reason = text.ToString();
            }
        }
        catch (JsonException)
        {
        }
        return new RabbitException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when reason.Contains("read access", StringComparison.Ordinal) => "This user may see the queue but not read its messages. It needs read permission on it.",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when reason.Contains("write access", StringComparison.Ordinal) => "This user may not send here. It needs write permission on the exchange.",
            HttpStatusCode.RequestEntityTooLarge => "The message is too large to send through RabbitMQ’s management plugin.",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "RabbitMQ refused this user. Check the user name and password, and that the user has the management tag.",
            HttpStatusCode.NotFound => "RabbitMQ doesn’t have this any more. Refresh to update the list.",
            >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => "This address sends Peekbus to another one. Type the final address, so your password goes only there.",
            _ when reason.Length > 0 => $"RabbitMQ answered: {reason}",
            _ => $"RabbitMQ answered with error {(int)response.StatusCode}.",
        }, response.StatusCode);
    }

    public Task<BatchOutcome> Resend(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel) =>
        Change(entity, sequences, (hold, chosen, tally) => Resend(hold, chosen, options, tally, progress, cancel), cancel);

    public Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel) =>
        Change(entity, sequences, async (hold, chosen, tally) =>
        {
            foreach (var group in chosen.Chunk(Window))
            {
                if (cancel.IsCancellationRequested) break;
                tally.Unsure = group.Length;
                await hold.Remove(group);
                tally.Unsure = 0;
                progress.Report(tally.Done += group.Length);
            }
        }, cancel);

    public Task<BatchOutcome> Delete(BusEntity entity, Shelf shelf, IReadOnlyCollection<long> sequences, KeepCopies keep, IProgress<int> progress, CancellationToken cancel) =>
        Change(entity, sequences, (hold, chosen, tally) =>
        {
            tally.TooLarge = chosen.RemoveAll(m => !m.IsWhole);
            tally.Verb = "Delete";
            return KeepThenRemove(hold, chosen, keep, tally, progress, cancel);
        }, cancel);

    private static async Task KeepThenRemove(IRabbitHold hold, IReadOnlyList<HeldMessage> chosen, KeepCopies keep, Tally tally, IProgress<int> progress, CancellationToken cancel)
    {
        try
        {
            foreach (var group in chosen.Chunk(Window))
            {
                if (cancel.IsCancellationRequested) return;
                await keep([.. group.Select(m => RabbitCopy.Pack(m.Properties, m.Body))]);
                tally.Unsure = group.Length;
                await hold.Remove(group);
                tally.Unsure = 0;
                progress.Report(tally.Done += group.Length);
            }
        }
        catch (CopyFailedException failure)
        {
            tally.CopyProblem = failure.Message;
        }
    }

    public async Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, KeepCopies keep, IProgress<int> progress, CancellationToken cancel)
    {
        if (!entity.MayPurge || entity.ReadCost == ReadCost.UsesDelivery) throw new NotSupportedException("Peekbus can’t keep a copy of this queue.");
        var tally = new Tally { Verb = "Purge" };
        try
        {
            while (!cancel.IsCancellationRequested && tally.Problem.Length == 0)
            {
                await using var hold = await _line.Hold(entity, MostAtOnce, null, cancel);
                if (hold.Messages.Count == 0) return new BatchOutcome(tally.Done, 0, 0, "");
                var whole = hold.Messages.Where(m => m.IsWhole).ToList();
                if (whole.Count == 0) tally.TooLarge = hold.Messages.Count;
                await KeepThenRemove(hold, whole, keep, tally, progress, cancel);
                await hold.Settle();
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
        catch (Exception failure) when (tally.Done + tally.Unsure > 0 && RabbitLine.Explain(failure) is not null)
        {
            var broken = RabbitLine.Explain(failure)!;
            return new BatchOutcome(tally.Done, 0, 0, tally.Unsure == 0 ? broken.Message : $"{broken.Message} RabbitMQ may not have finished the last {Plans.ActionPlan.Messages(tally.Unsure)}, so check them before you try again.") { Unsure = Math.Min(Window, tally.Done + tally.Unsure) };
        }
        return new BatchOutcome(tally.Done, 0, 0, tally.Problem.Length > 0 ? tally.Problem : "Stopped before finishing.");
    }

    public Task<SentAgain> SendAgain(BusEntity entity, IReadOnlyList<ReadOnlyMemory<byte>> copies, IProgress<int> progress, CancellationToken cancel) => PublishAll(copies.Count, i =>
    {
        var (properties, body) = RabbitCopy.Unpack(copies[i]);
        return new Parcel(entity.Name, Fresh(properties, entity.IsDeadLetterQueue), body);
    }, progress, cancel);

    public async Task<SentAgain> SendAll(BusEntity target, IReadOnlyList<Outgoing> messages, bool keepsIds, IProgress<int> progress, CancellationToken cancel)
    {
        if (target.Kind != EntityKind.Queue) throw new NotSupportedException("Peekbus imports into queues only on RabbitMQ.");
        var fitting = Enumerable.Range(0, messages.Count).Where(i => RabbitOutgoing.Fits(messages[i])).ToList();
        var answer = await PublishAll(fitting.Count, i => new Parcel(target.Name, RabbitOutgoing.Properties(messages[fitting[i]]), messages[fitting[i]].Body), progress, cancel);
        var refused = messages.Count - fitting.Count;
        return answer with
        {
            Sent = [.. answer.Sent.Select(i => fitting[i])],
            Problem = refused == 0 ? answer.Problem : $"RabbitMQ doesn’t accept the ID or another detail of {Plans.ActionPlan.Messages(refused)}. {answer.Problem}".Trim(),
        };
    }

    private async Task<SentAgain> PublishAll(int count, Func<int, Parcel> parcelAt, IProgress<int> progress, CancellationToken cancel)
    {
        var sent = new List<int>();
        var tally = new Tally();
        var sending = 0;
        try
        {
            for (var at = 0; at < count;)
            {
                if (cancel.IsCancellationRequested) return new SentAgain(sent, "Stopped before finishing.");
                var first = at;
                var parcels = new List<Parcel>();
                for (var bytes = 0L; at < count && parcels.Count < Window && bytes < WindowBytes; at++)
                {
                    parcels.Add(parcelAt(at));
                    bytes += parcels[^1].Body.Length;
                }
                sending = parcels.Count;
                var answers = await _line.Publish(parcels);
                tally.NoQueue += answers.Count(a => a == Delivery.NoQueue);
                tally.Refused += answers.Count(a => a == Delivery.Refused);
                sent.AddRange(Enumerable.Range(first, parcels.Count).Where(i => answers[i - first] == Delivery.Taken));
                progress.Report(sent.Count);
                if (tally.Problem.Length > 0) break;
            }
        }
        catch (RabbitUnreachable away)
        {
            return new SentAgain(sent, away.Message);
        }
        catch (RabbitException broken)
        {
            return new SentAgain(sent, $"{broken.Message} The last {Plans.ActionPlan.Messages(sending)} may have arrived, so check before you try again.") { Unsure = sending };
        }
        return new SentAgain(sent, tally.Problem);
    }

    private sealed class Tally
    {
        public string Verb { get; set; } = "Resend";
        public string CopyProblem { get; set; } = "";
        public int Done { get; set; }
        public int Unsure { get; set; }
        public int NoQueue { get; set; }
        public int Refused { get; set; }
        public int TooLarge { get; set; }
        public int Alike { get; set; }

        public string Problem => string.Join(" ", new[]
        {
            Alike > 0 ? $"{Plans.ActionPlan.Messages(Alike)} over 32 KB can’t be told apart from others here." : "",
            TooLarge > 0 ? $"{Plans.ActionPlan.Messages(TooLarge)} didn’t fit in one go. {Verb} fewer at a time." : "",
            NoQueue > 0 ? $"RabbitMQ found no queue for {Plans.ActionPlan.Messages(NoQueue)}." : "",
            Refused > 0 ? $"The queue refused {Plans.ActionPlan.Messages(Refused)}, perhaps because it is full." : "",
            CopyProblem,
        }.Where(t => t.Length > 0));
    }

    private async Task<BatchOutcome> Change(BusEntity entity, IReadOnlyCollection<long> keys, Func<IRabbitHold, List<HeldMessage>, Tally, Task> change, CancellationToken cancel)
    {
        if (!entity.MayFix) throw new NotSupportedException("Peekbus can’t change single messages in this queue.");
        var tally = new Tally();
        var missing = keys.Count;
        try
        {
            await using var hold = await _line.Hold(entity, MostAtOnce, keys, cancel);
            var wanted = keys.ToHashSet();
            var chosen = hold.Messages.Where(m => wanted.Contains(m.Message.Key)).ToList();
            missing = keys.Count - chosen.Count;
            var alike = hold.Messages.Where(m => m.Whole.Length > 0).GroupBy(m => m.Look).Where(g => g.Select(m => m.Whole).Distinct().Skip(1).Any()).Select(g => g.Key).ToHashSet();
            tally.Alike = chosen.RemoveAll(m => alike.Contains(m.Look));
            await change(hold, chosen, tally);
            await hold.Settle();
        }
        catch (Exception failure) when (tally.Done + tally.Unsure > 0 && RabbitLine.Explain(failure) is not null)
        {
            var broken = RabbitLine.Explain(failure)!;
            return new BatchOutcome(tally.Done, missing, 0, string.Join(" ", new[] { tally.Problem, broken.Message, $"RabbitMQ may not have finished the last {Plans.ActionPlan.Messages(Math.Min(Window, tally.Done + tally.Unsure))}, so check them before you try again." }.Where(t => t.Length > 0))) { Unsure = Math.Min(Window, tally.Done + tally.Unsure) };
        }
        return new BatchOutcome(tally.Done, missing, 0, tally.Problem.Length == 0 && cancel.IsCancellationRequested && tally.Done < keys.Count - missing ? "Stopped." : tally.Problem);
    }

    private async Task Resend(IRabbitHold hold, List<HeldMessage> chosen, ResendOptions options, Tally tally, IProgress<int> progress, CancellationToken cancel)
    {
        var drip = Drip.For(options.PerSecond);
        var most = Math.Min(Window, drip?.Step ?? Window);
        for (var at = 0; at < chosen.Count && !cancel.IsCancellationRequested;)
        {
            var group = new List<HeldMessage>();
            for (var bytes = 0L; at < chosen.Count && group.Count < most && bytes < WindowBytes; at++)
            {
                var message = chosen[at];
                if (options.Target is null && message.Message.Origin.Length == 0) tally.NoQueue++;
                else if (message.Body.IsEmpty && message.Message.FullSize > 0) tally.TooLarge++;
                else
                {
                    group.Add(message);
                    bytes += message.Body.Length;
                }
            }
            if (group.Count == 0) continue;
            try
            {
                if (drip is not null) await drip.Take(group.Count, cancel);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            tally.Unsure = group.Count;
            var answers = await _line.Publish([.. group.Select(m => new Parcel(options.Target?.Name ?? m.Message.Origin, Edited(m, options), options.EditedBodies.TryGetValue(m.Message.Key, out var edited) ? Packed.Like(m.Body, edited) : m.Body))]);
            tally.NoQueue += answers.Count(a => a == Delivery.NoQueue);
            tally.Refused += answers.Count(a => a == Delivery.Refused);
            var taken = group.Where((_, i) => answers[i] == Delivery.Taken).ToList();
            await hold.Remove(taken);
            tally.Unsure = 0;
            progress.Report(tally.Done += taken.Count);
        }
    }

    private static BasicProperties Edited(HeldMessage message, ResendOptions options)
    {
        var fresh = Fresh(message.Properties);
        if (!options.EditedProperties.TryGetValue(message.Message.Key, out var values)) return fresh;
        fresh.Headers ??= new Dictionary<string, object?>();
        foreach (var (name, value) in values) fresh.Headers[name] = PropertyValue.Widen(fresh.Headers.TryGetValue(name, out var original) && original is not byte[] ? original : null, value);
        return fresh;
    }

    private static BasicProperties Fresh(IReadOnlyBasicProperties original, bool keepsHistory = false)
    {
        var fresh = new BasicProperties(original) { Persistent = true };
        fresh.ClearUserId();
        if (original.Headers is { } headers) fresh.Headers = headers.Where(h => !RabbitMessages.IsAdded(h.Key) || keepsHistory && RabbitMessages.IsHistory(h.Key)).ToDictionary(h => h.Key, h => h.Value);
        return fresh;
    }

    public async Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel)
    {
        if (times.Any(t => t is not null)) throw new NotSupportedException("RabbitMQ can’t schedule messages.");
        var isExchange = target.Kind == EntityKind.Topic;
        for (var i = 0; i < times.Count; i++)
        {
            if (cancel.IsCancellationRequested) return new SendOutcome(i, [], "Stopped before finishing.");
            using var request = Ask(HttpMethod.Post, $"api/exchanges/{_virtualHost}/{(isExchange ? PathPart(target.Name) : "amq.default")}/publish");
            request.Content = new ByteArrayContent(RabbitOutgoing.Write(message, isExchange ? message.RoutingKey : target.Name, message.MessageId.Length == 0 && times.Count == 1 ? Guid.NewGuid().ToString("N") : message.IdFor(i, times.Count))) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
            try
            {
                if (!(await Send(request, RabbitJson.Default.RabbitRouted, CancellationToken.None)).Routed)
                    return new SendOutcome(i, [], isExchange ? "No queue takes messages with this routing key and headers, so RabbitMQ dropped it." : "This queue no longer exists.");
            }
            catch (RabbitException failure)
            {
                return new SendOutcome(i, [], failure.Status is null ? $"{failure.Message} The message may still have arrived, so check before you send it again." : failure.Message);
            }
            progress.Report(i + 1);
        }
        return new SendOutcome(times.Count, [], "");
    }

    public Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel) => throw new NotSupportedException("RabbitMQ can’t schedule messages.");

    public async Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel)
    {
        if (!entity.MayPurge) throw new NotSupportedException("RabbitMQ can’t purge a stream.");
        var now = (await Recount(entity, cancel)).Count(shelf);
        var before = (int)Math.Min(int.MaxValue, now > 0 ? now : entity.Count(shelf));
        using var request = Ask(HttpMethod.Delete, $"api/queues/{_virtualHost}/{PathPart(entity.Name)}/contents");
        await Send(request, _ => Task.FromResult(true), CancellationToken.None);
        progress.Report(before);
        return new BatchOutcome(before, 0, 0, "");
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_line is IAsyncDisposable line) await line.DisposeAsync();
    }
}

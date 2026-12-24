using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Rabbit;

public sealed class RabbitException(string message, HttpStatusCode? status = null) : InvalidOperationException(message)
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
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly HttpClient _client;
    private readonly string _virtualHost;
    private readonly ConcurrentDictionary<string, (long Turn, IReadOnlyList<BusMessage> Messages)> _read = new();
    private long _turn;
    private Version? _version;

    public RabbitBus(RabbitAddress address, string password, HttpMessageHandler? handler = null)
    {
        _virtualHost = Uri.EscapeDataString(address.VirtualHost);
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

    public async Task<BusEntity> Recount(BusEntity entity, CancellationToken cancel)
    {
        if (!entity.HoldsMessages) return entity;
        var queue = await Get($"api/queues/{_virtualHost}/{Uri.EscapeDataString(entity.Name)}?disable_stats=true&enable_queue_totals=true", RabbitJson.Default.RabbitQueue, cancel);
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
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/queues/{_virtualHost}/{Uri.EscapeDataString(queue.Name)}/get")
        {
            Content = JsonContent.Create(new RabbitGet(queue is { QueueType: "quorum", ReadCost: ReadCost.MarksRedelivered } ? MostFromQuorum : MostAtOnce, "ack_requeue_true", "base64", BodyLimit), RabbitJson.Default.RabbitGet),
        };
        var messages = await Send(request, RabbitJson.Default.ListRabbitMessage, cancel);
        return [.. messages.Select((m, i) => RabbitMessages.ToBusMessage(m, i + 1))];
    }

    private async Task<Version> ReadVersion(CancellationToken cancel)
    {
        if (_version is { } known) return known;
        var text = (await Get("api/overview", RabbitJson.Default.RabbitOverview, cancel)).RabbitmqVersion ?? "";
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

    private async Task<List<T>> Pages<T>(string path, JsonTypeInfo<RabbitPage<T>> type, CancellationToken cancel)
    {
        var first = await Get($"{path}&page=1&page_size={PageSize}", type, cancel);
        if (first.PageCount > MostPages) throw new RabbitException($"This virtual host has more than {MostPages * PageSize:N0} queues or exchanges, which is more than Peekbus can list.");
        var rest = await Task.WhenAll(Enumerable.Range(2, Math.Max(0, first.PageCount - 1)).Select(page => Get($"{path}&page={page}&page_size={PageSize}", type, cancel)));
        return [.. rest.Prepend(first).SelectMany(p => p.Items ?? throw NotRabbit())];
    }

    private async Task<T> Get<T>(string path, JsonTypeInfo<T> type, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await Send(request, type, cancel);
    }

    private async Task<T> Send<T>(HttpRequestMessage request, JsonTypeInfo<T> type, CancellationToken cancel)
    {
        try
        {
            using var response = await _client.SendAsync(request, cancel);
            if (!response.IsSuccessStatusCode) throw await Refused(response, cancel);
            return await response.Content.ReadFromJsonAsync(type, cancel) ?? throw NotRabbit();
        }
        catch (HttpRequestException failure)
        {
            throw new RabbitException(failure.HttpRequestError switch
            {
                HttpRequestError.SecureConnectionError => "The server’s certificate isn’t trusted on this computer, so Peekbus didn’t connect.",
                HttpRequestError.ConfigurationLimitExceeded => "RabbitMQ’s answer was larger than Peekbus accepts, so it stopped reading.",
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
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "RabbitMQ refused this user. Check the user name and password, and that the user has the management tag.",
            HttpStatusCode.NotFound => "RabbitMQ doesn’t have this any more. Refresh to update the list.",
            >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => "This address sends Peekbus to another one. Type the final address, so your password goes only there.",
            _ when reason.Length > 0 => $"RabbitMQ answered: {reason}",
            _ => $"RabbitMQ answered with error {(int)response.StatusCode}.",
        }, response.StatusCode);
    }

    private static NotSupportedException NotYet() => new("Peekbus only reads RabbitMQ for now.");
    public Task<BatchOutcome> ResendDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, ResendOptions options, IProgress<int> progress, CancellationToken cancel) => throw NotYet();
    public Task<BatchOutcome> DeleteDeadLetters(BusEntity entity, IReadOnlyCollection<long> sequences, IProgress<int> progress, CancellationToken cancel) => throw NotYet();
    public Task<SendOutcome> Send(BusEntity target, Outgoing message, IReadOnlyList<DateTimeOffset?> times, IProgress<int> progress, CancellationToken cancel) => throw NotYet();
    public Task<BatchOutcome> CancelScheduled(BusEntity target, IReadOnlyCollection<long> sequences, CancellationToken cancel) => throw NotYet();
    public Task<BatchOutcome> Purge(BusEntity entity, Shelf shelf, IProgress<int> progress, CancellationToken cancel) => throw NotYet();

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}

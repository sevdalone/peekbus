using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading.Channels;
using Peekbus.Features.Bus;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Peekbus.Features.Rabbit;

internal enum Delivery { Taken, NoQueue, Refused }

internal sealed record Parcel(string Queue, IReadOnlyBasicProperties Properties, ReadOnlyMemory<byte> Body);

internal sealed record HeldMessage(ulong Tag, BusMessage Message, IReadOnlyBasicProperties Properties, ReadOnlyMemory<byte> Body, string Look, string Whole)
{
    public bool IsWhole => !Body.IsEmpty || Message.FullSize == 0;
}

internal interface IRabbitHold : IAsyncDisposable
{
    IReadOnlyList<HeldMessage> Messages { get; }
    Task Remove(IReadOnlyList<HeldMessage> messages);
    Task Settle();
}

internal interface IRabbitLine
{
    Task<IRabbitHold> Hold(BusEntity queue, int most, IReadOnlyCollection<long>? wanted, CancellationToken cancel);
    Task<IReadOnlyList<Delivery>> Publish(IReadOnlyList<Parcel> parcels);
    Task<long> Count(BusEntity queue, CancellationToken cancel);
}

internal sealed class RabbitUnreachable(string message) : RabbitException(message);

internal sealed class RabbitLine(Func<CancellationToken, Task<AmqpPlace>> find, RabbitAddress address, string password) : IRabbitLine, IAsyncDisposable
{
    private const uint LargestMessage = 128 * 1024 * 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ConfirmPatience = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _opening = new(1, 1);
    private IConnection? _connection;
    private bool _isDisposed;

    public async Task<IRabbitHold> Hold(BusEntity queue, int most, IReadOnlyCollection<long>? wanted, CancellationToken cancel)
    {
        var connection = await Open(cancel);
        try
        {
            return await RabbitHold.Take(connection, queue, most, wanted?.ToHashSet(), cancel);
        }
        catch (Exception failure) when (Explain(failure) is { } explained)
        {
            throw explained;
        }
    }

    public async Task<IReadOnlyList<Delivery>> Publish(IReadOnlyList<Parcel> parcels)
    {
        var connection = await Open(CancellationToken.None);
        try
        {
            await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, false));
            return await new RabbitPublisher(channel, parcels).Run(ConfirmPatience);
        }
        catch (Exception failure) when (Explain(failure) is { } explained)
        {
            throw explained;
        }
    }

    public async Task<long> Count(BusEntity queue, CancellationToken cancel)
    {
        var connection = await Open(cancel);
        try
        {
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancel);
            return (await channel.QueueDeclarePassiveAsync(queue.Name, cancel)).MessageCount;
        }
        catch (Exception failure) when (Explain(failure) is { } explained)
        {
            throw explained;
        }
    }

    internal async Task<IConnection> Open(CancellationToken cancel)
    {
        await _opening.WaitAsync(cancel);
        try
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (_connection is { IsOpen: true } open) return open;
            if (_connection is { } closed) await closed.DisposeAsync();
            _connection = null;
            var place = await find(cancel);
            var factory = new ConnectionFactory
            {
                HostName = place.Host, Port = place.Port, UserName = address.User, Password = password, VirtualHost = address.VirtualHost, ClientProvidedName = "Peekbus",
                AutomaticRecoveryEnabled = false, TopologyRecoveryEnabled = false, RequestedConnectionTimeout = Patience, MaxInboundMessageBodySize = LargestMessage,
                Ssl = new SslOption { Enabled = place.IsEncrypted, ServerName = place.Host, Version = SslProtocols.None, AcceptablePolicyErrors = SslPolicyErrors.None },
            };
            try
            {
                return _connection = await factory.CreateConnectionAsync(cancel);
            }
            catch (Exception failure) when (failure is not OperationCanceledException || !cancel.IsCancellationRequested)
            {
                throw new RabbitUnreachable(Unreachable(failure, place));
            }
        }
        finally
        {
            _opening.Release();
        }
    }

    private string Unreachable(Exception failure, AmqpPlace place)
    {
        for (var inner = failure; inner is not null; inner = inner.InnerException)
        {
            if (inner is AuthenticationFailureException) return "RabbitMQ refused this user on the connection apps use for messages.";
            if (inner is AuthenticationException) return $"The certificate at {place} isn’t trusted on this computer, so Peekbus didn’t connect.";
            if (inner is OperationInterruptedException refused && refused.ShutdownReason is { ReplyText.Length: > 0 } reason) return $"RabbitMQ answered: {reason.ReplyText}";
        }
        return $"Can’t reach {place}, the address apps use for messages. Check your network and VPN{(address.Messages.Length > 0 ? "." : ", or add this connection again with its Messages address.")}";
    }

    internal static RabbitException? Explain(Exception failure) => failure switch
    {
        RabbitException known => known,
        OperationInterruptedException { ShutdownReason: { ReplyCode: 403 } } => new RabbitException("This user may not do that. It needs read permission on this queue, and write permission to send."),
        OperationInterruptedException { ShutdownReason: { ReplyCode: 404 } } => new RabbitException("RabbitMQ doesn’t have this queue any more. Refresh to update the list."),
        OperationInterruptedException { ShutdownReason: { ReplyText.Length: > 0 } reason } => new RabbitException($"RabbitMQ answered: {reason.ReplyText}"),
        OperationInterruptedException or AlreadyClosedException or IOException or TimeoutException => new RabbitException("The connection to RabbitMQ broke."),
        _ => null,
    };

    public async ValueTask DisposeAsync()
    {
        await _opening.WaitAsync();
        try
        {
            _isDisposed = true;
            if (_connection is { } connection) await connection.DisposeAsync();
            _connection = null;
        }
        finally
        {
            _opening.Release();
        }
    }
}

internal sealed class RabbitHold : IRabbitHold
{
    private const int Batch = 32;
    private const long MostBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan SettlePatience = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QuorumRest = TimeSpan.FromSeconds(1);

    private readonly IChannel _channel;
    private readonly BusEntity _queue;
    private readonly Dictionary<ulong, HeldMessage> _held;
    private bool _isSettled;

    private RabbitHold(IChannel channel, BusEntity queue, IReadOnlyList<HeldMessage> messages) =>
        (_channel, _queue, Messages, _held) = (channel, queue, messages, messages.ToDictionary(m => m.Tag));

    public IReadOnlyList<HeldMessage> Messages { get; }

    public static async Task<RabbitHold> Take(IConnection connection, BusEntity queue, int most, HashSet<long>? wanted, CancellationToken cancel)
    {
        var channel = await connection.CreateChannelAsync(cancellationToken: cancel);
        List<HeldMessage> taken = [];
        try
        {
            most = (int)Math.Min(most, (await channel.QueueDeclarePassiveAsync(queue.Name, cancel)).MessageCount);
            if (most > 0)
            {
                var arrivals = Channel.CreateUnbounded<HeldMessage>();
                var marks = new RabbitMarks();
                var kept = 0L;
                var arrived = 0;
                await channel.BasicQosAsync(0, (ushort)most, false, cancel);
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += (_, delivery) =>
                {
                    var held = Read(delivery, queue.Name, ++arrived, marks, wanted, ref kept);
                    arrivals.Writer.TryWrite(held);
                    return Task.CompletedTask;
                };
                consumer.ShutdownAsync += (_, _) =>
                {
                    arrivals.Writer.TryComplete(new RabbitException("The connection to RabbitMQ broke."));
                    return Task.CompletedTask;
                };
                consumer.UnregisteredAsync += (_, _) =>
                {
                    arrivals.Writer.TryComplete();
                    return Task.CompletedTask;
                };
                var tag = await channel.BasicConsumeAsync(queue.Name, false, consumer, cancel);
                for (var quiet = 0; taken.Count < most && quiet < 2;)
                {
                    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    waiting.CancelAfter(Quiet);
                    try
                    {
                        if (!await arrivals.Reader.WaitToReadAsync(waiting.Token)) break;
                        quiet = 0;
                        while (arrivals.Reader.TryRead(out var next)) taken.Add(next);
                    }
                    catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                    {
                        quiet++;
                    }
                }
                await channel.BasicCancelAsync(tag, cancellationToken: CancellationToken.None);
                while (arrivals.Reader.TryRead(out var late)) taken.Add(late);
                if (taken.Count == 0 && (await channel.QueueDeclarePassiveAsync(queue.Name, cancel)).MessageCount > 0) throw new RabbitException("RabbitMQ gave Peekbus no messages, though some are waiting. This queue may serve only one app at a time.");
            }
            cancel.ThrowIfCancellationRequested();
            return new RabbitHold(channel, queue, taken);
        }
        catch
        {
            await new RabbitHold(channel, queue, taken).DisposeAsync();
            throw;
        }
    }

    private static HeldMessage Read(BasicDeliverEventArgs delivery, string queue, int position, RabbitMarks marks, HashSet<long>? wanted, ref long kept)
    {
        var body = delivery.Body;
        var properties = new BasicProperties(delivery.BasicProperties);
        var message = new RabbitMessage(body.Length, delivery.Redelivered, delivery.Exchange, delivery.RoutingKey, "", "", RabbitTable.ToJson(properties));
        var shown = body[..Math.Min(body.Length, RabbitBus.BodyLimit)].ToArray();
        var look = RabbitMarks.Look(message, shown);
        var key = marks.Next(look);
        var isCut = body.Length > shown.Length;
        var whole = isCut ? Convert.ToHexString(SHA256.HashData(body.Span)) : "";
        ReadOnlyMemory<byte> full = !isCut ? shown : default;
        if (isCut && wanted?.Contains(key) != false && (kept += body.Length) <= MostBytes) full = body.ToArray();
        return new HeldMessage(delivery.DeliveryTag, RabbitMessages.ToBusMessage(message, position, queue, key, shown), properties, full, look, whole);
    }

    public Task Remove(IReadOnlyList<HeldMessage> messages) => Explained(() => RemoveAll(messages));

    public Task Settle() => Explained(SettleAll);

    private static async Task Explained(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception failure) when (RabbitLine.Explain(failure) is { } explained)
        {
            throw explained;
        }
    }

    private async Task RemoveAll(IReadOnlyList<HeldMessage> messages)
    {
        foreach (var group in messages.Chunk(Batch))
        {
            foreach (var message in group)
            {
                await _channel.BasicAckAsync(message.Tag, false);
                _held.Remove(message.Tag);
            }
            await _channel.QueueDeclarePassiveAsync(_queue.Name);
        }
    }

    private async Task SettleAll()
    {
        if (_isSettled) return;
        _isSettled = true;
        var left = _held.Count;
        foreach (var group in _held.Values.OrderBy(m => m.Tag).Chunk(Batch))
        {
            foreach (var message in group) await _channel.BasicNackAsync(message.Tag, false, true);
            await _channel.QueueDeclarePassiveAsync(_queue.Name);
        }
        _held.Clear();
        if (_queue.QueueType != "quorum") return;
        var until = Environment.TickCount64 + (long)SettlePatience.TotalMilliseconds;
        while (left > 0 && Environment.TickCount64 < until && (await _channel.QueueDeclarePassiveAsync(_queue.Name)).MessageCount < left) await Task.Delay(Look);
        if (left < Messages.Count) await Task.Delay(QuorumRest);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Settle();
        }
        catch (Exception broken) when (broken is RabbitException or OperationInterruptedException or AlreadyClosedException or IOException or OperationCanceledException or TimeoutException)
        {
        }
        await _channel.DisposeAsync();
    }
}

internal sealed class RabbitPublisher
{
    private readonly IChannel _channel;
    private readonly IReadOnlyList<Parcel> _parcels;
    private readonly Delivery?[] _answers;
    private readonly string[] _looks;
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly HashSet<int> _returned = [];
    private ulong _first;
    private int _open;

    public RabbitPublisher(IChannel channel, IReadOnlyList<Parcel> parcels)
    {
        (_channel, _parcels, _answers, _open) = (channel, parcels, new Delivery?[parcels.Count], parcels.Count);
        _looks = [.. parcels.Select(p => Look(p.Queue, p.Properties, p.Body))];
        channel.BasicAcksAsync += (_, answer) => Answer(answer.DeliveryTag, answer.Multiple, Delivery.Taken);
        channel.BasicNacksAsync += (_, answer) => Answer(answer.DeliveryTag, answer.Multiple, Delivery.Refused);
        channel.BasicReturnAsync += (_, back) => Return(Look(back.RoutingKey, back.BasicProperties, back.Body));
        channel.ChannelShutdownAsync += (_, why) =>
        {
            _finished.TrySetException(new OperationInterruptedException(why));
            return Task.CompletedTask;
        };
    }

    public async Task<IReadOnlyList<Delivery>> Run(TimeSpan patience)
    {
        if (_parcels.Count == 0) return [];
        _first = await _channel.GetNextPublishSequenceNumberAsync();
        foreach (var parcel in _parcels) await _channel.BasicPublishAsync("", parcel.Queue, true, new BasicProperties(parcel.Properties), parcel.Body);
        await _finished.Task.WaitAsync(patience);
        return [.. _answers.Select(a => a!.Value)];
    }

    private static string Look(string queue, IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body) =>
        RabbitMarks.Look(new RabbitMessage(body.Length, false, "", queue, "", "", RabbitTable.ToJson(properties)), body.Span) + Convert.ToHexString(SHA256.HashData(body.Span));

    private Task Return(string look)
    {
        lock (_gate)
        {
            var at = Enumerable.Range(0, _looks.Length).Where(i => !_returned.Contains(i) && _looks[i] == look).DefaultIfEmpty(-1).First();
            if (at < 0) _finished.TrySetException(new RabbitException("RabbitMQ sent back a message Peekbus doesn’t recognise, so it stopped."));
            else _returned.Add(at);
        }
        return Task.CompletedTask;
    }

    private Task Answer(ulong tag, bool isMultiple, Delivery answer)
    {
        lock (_gate)
        {
            var last = (int)(tag - _first);
            for (var i = isMultiple ? 0 : last; i <= last && i < _answers.Length; i++)
            {
                if (_answers[i] is not null) continue;
                _answers[i] = _returned.Contains(i) ? Delivery.NoQueue : answer;
                _open--;
            }
            if (_open == 0) _finished.TrySetResult();
        }
        return Task.CompletedTask;
    }
}

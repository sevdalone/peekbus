using System.Text;
using Peekbus.Features.Bus;
using Peekbus.Features.Plans;
using Peekbus.Features.Rabbit;
using Peekbus.Features.Removed;
using Peekbus.Platform;
using RabbitMQ.Client;

namespace Peekbus.UnitTests;

public sealed class CopiesTests : IDisposable
{
    private static readonly BusEntity Queue = new(EntityKind.Queue, "payments");
    private readonly string _home = Directory.CreateTempSubdirectory("peekbus-copies").FullName;
    private readonly Keys _keys = new();
    private readonly Hands _clock = new();

    private sealed class Keys : ISecretStore
    {
        public Dictionary<string, string> Saved { get; } = [];
        public bool IsLocked { get; set; }
        public void Save(string id, string secret) => Saved[id] = secret;
        public string Read(string id) => !IsLocked && Saved.TryGetValue(id, out var secret) ? secret : throw new SecretStoreException("The keychain is locked.");
        public void Delete(string id) => Saved.Remove(id);
    }

    private sealed class Hands : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 24, 14, 6, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Quiet : IProgress<int>
    {
        public void Report(int value) { }
    }

    private Copies Copies(string connection = "shop", long most = Features.Removed.Copies.MostBytes) => new(new AppFolder(_home), _keys, _clock, connection) { Most = most };

    private static IReadOnlyList<ReadOnlyMemory<byte>> Texts(params string[] texts) => [.. texts.Select(t => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(t))];

    private async Task<string> Keep(Copies copies, int removed, params string[] texts)
    {
        using var batch = copies.Begin(new CopyHeader(Queue, Shelf.DeadLetters, PlanAction.Delete));
        await batch.Keep(Texts(texts));
        batch.Finish(removed);
        return batch.Id;
    }

    private IEnumerable<string> Files() => Directory.EnumerateFiles(_home, "*.copy", SearchOption.AllDirectories);

    [Fact]
    public async Task Kept_messages_are_listed_and_unreadable_on_disk()
    {
        var copies = Copies();
        Assert.False(copies.Any);
        await Keep(copies, 2, "secret-order-1", "secret-order-2");
        var batch = Assert.Single(copies.List());
        Assert.Equal((2, 2, 0, "payments"), (batch.Saved, batch.Left, batch.Unsure, batch.Header!.Entity.Name));
        var file = Assert.Single(Files());
        var text = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("secret-order", text);
        Assert.DoesNotContain("payments", text);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public void A_batch_without_messages_leaves_no_file()
    {
        using (var batch = Copies().Begin(new CopyHeader(Queue, Shelf.DeadLetters, PlanAction.Delete))) batch.Finish(0);
        Assert.Empty(Files());
    }

    [Fact]
    public async Task Removals_that_did_not_finish_are_called_unsure()
    {
        var copies = Copies();
        await Keep(copies, 1, "a", "b", "c");
        Assert.Equal(2, Assert.Single(copies.List()).Unsure);
        using (var crashed = copies.Begin(new CopyHeader(Queue, Shelf.DeadLetters, PlanAction.Purge))) await crashed.Keep(Texts("d", "e"));
        Assert.Contains(copies.List(), b => b.Unsure == 2 && b.Removed is null);
    }

    [Fact]
    public async Task Changed_files_and_a_locked_keychain_are_reported_and_can_be_deleted()
    {
        var copies = Copies();
        var id = await Keep(copies, 1, "a");
        _keys.IsLocked = true;
        Assert.Contains("keychain", Assert.Single(copies.List()).Problem);
        Assert.Throws<CopyFailedException>(() => copies.Begin(new CopyHeader(Queue, Shelf.DeadLetters, PlanAction.Delete)));
        _keys.IsLocked = false;
        Assert.Single(_keys.Saved);
        var file = Files().Single();
        var bytes = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
        bytes[60] ^= 1;
        await File.WriteAllBytesAsync(file, bytes, TestContext.Current.CancellationToken);
        Assert.Contains("damaged", Assert.Single(copies.List()).Problem);
        copies.Delete(id);
        Assert.False(copies.Any);
    }

    [Fact]
    public async Task A_full_copy_stops_before_anything_else_is_removed()
    {
        using var batch = Copies(most: 1500).Begin(new CopyHeader(Queue, Shelf.DeadLetters, PlanAction.Purge));
        await batch.Keep(Texts(new string('a', 600)));
        await Assert.ThrowsAsync<CopyFailedException>(() => batch.Keep(Texts(new string('b', 1000))));
        Assert.Equal(1, batch.Saved);
    }

    [Fact]
    public async Task Copies_go_after_seven_days_and_with_their_connection()
    {
        await Keep(Copies(), 1, "a");
        await Keep(Copies("gone"), 1, "b");
        var folder = new AppFolder(_home);
        Features.Removed.Copies.DeleteOld(folder, null, _clock.Now);
        Assert.Equal(2, Files().Count());
        Features.Removed.Copies.DeleteOld(folder, ["shop"], _clock.Now);
        Assert.Single(Files());
        _clock.Now += TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1);
        Features.Removed.Copies.DeleteOld(folder, ["shop"], _clock.Now);
        Assert.Single(Copies().List());
        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.Empty(Copies().List());
        Features.Removed.Copies.DeleteOld(folder, ["shop"], _clock.Now);
        Assert.Empty(Files());
    }

    [Fact]
    public async Task Sending_again_remembers_what_went_and_sends_only_the_rest()
    {
        using var server = new FakeRabbit("4.3.0").WithFailures(6);
        server.Line.IsReachable = true;
        await using var bus = server.Bus();
        var failed = (await bus.ListEntities(null, TestContext.Current.CancellationToken)).Single(e => e is { Kind: EntityKind.Queue, Name: "billing.failed" });
        var keys = (await bus.Peek(failed, Shelf.DeadLetters, 0, 50, TestContext.Current.CancellationToken)).Select(m => m.Key).ToList();
        var copies = Copies();
        string id;
        using (var batch = copies.Begin(new CopyHeader(failed, Shelf.DeadLetters, PlanAction.Delete)))
        {
            var outcome = await bus.Delete(failed, Shelf.DeadLetters, keys, batch.Keep, new Quiet(), TestContext.Current.CancellationToken);
            batch.Finish(outcome.Done);
            Assert.Equal((6, ""), (outcome.Done, outcome.Problem));
            id = batch.Id;
        }
        Assert.Empty(server.Line.Queues["billing.failed"]);
        server.Line.Full.Add("billing.failed");
        var refused = await copies.SendAgain(bus, copies.Find(id)!, failed, new Quiet(), TestContext.Current.CancellationToken);
        Assert.Equal(0, refused.Done);
        Assert.NotEmpty(refused.Problem);
        Assert.Equal(6, copies.Find(id)!.Left);
        server.Line.Full.Clear();
        var sent = await copies.SendAgain(bus, copies.Find(id)!, failed, new Quiet(), TestContext.Current.CancellationToken);
        Assert.Equal((6, ""), (sent.Done, sent.Problem));
        Assert.Equal((0, true), (copies.Find(id)!.Left, copies.Find(id)!.SentAt is not null));
        var back = server.Line.Queues["billing.failed"];
        Assert.Equal(6, back.Count);
        Assert.All(back, m => Assert.True(m.Properties.Headers!.ContainsKey("x-death") && m.Properties.UserId is null));
        await copies.SendAgain(bus, copies.Find(id)! with { Sent = new HashSet<int>() }, failed, new Quiet(), TestContext.Current.CancellationToken);
        Assert.Equal(6, back.Count);
    }

    [Fact]
    public async Task Nothing_is_removed_when_the_copy_fails()
    {
        using var server = new FakeRabbit("4.3.0").WithFailures(6);
        server.Line.IsReachable = true;
        await using var bus = server.Bus();
        var failed = (await bus.ListEntities(null, TestContext.Current.CancellationToken)).Single(e => e is { Kind: EntityKind.Queue, Name: "billing.failed" });
        KeepCopies broken = _ => throw new CopyFailedException("The disk is full.");
        var purged = await bus.Purge(failed, Shelf.DeadLetters, broken, new Quiet(), TestContext.Current.CancellationToken);
        Assert.Equal((0, "The disk is full."), (purged.Done, purged.Problem));
        Assert.Equal(6, server.Line.Queues["billing.failed"].Count);
        var kept = 0;
        purged = await bus.Purge(failed, Shelf.DeadLetters, messages => { kept += messages.Count; return Task.CompletedTask; }, new Quiet(), TestContext.Current.CancellationToken);
        Assert.Equal((6, 6, ""), (purged.Done, kept, purged.Problem));
    }

    [Fact]
    public void Rabbit_messages_survive_a_copy()
    {
        var properties = new BasicProperties
        {
            MessageId = "m1", CorrelationId = "c1", Type = "t", ContentType = "application/json", ContentEncoding = "gzip", ReplyTo = "r", AppId = "a", Expiration = "9000", Priority = 7, Timestamp = new AmqpTimestamp(1_797_000_000),
            Headers = new Dictionary<string, object?>
            {
                ["text"] = "north"u8.ToArray(), ["none"] = null, ["yes"] = true, ["byte"] = (byte)1, ["sbyte"] = (sbyte)-1, ["short"] = (short)-2, ["ushort"] = (ushort)2, ["int"] = -3, ["uint"] = 3u, ["long"] = -4L, ["ulong"] = 4UL,
                ["double"] = 1.5, ["float"] = 2.5f, ["decimal"] = 3.25m, ["time"] = new AmqpTimestamp(5), ["list"] = new List<object?> { 1, "two", new Dictionary<string, object?> { ["deep"] = 3L } },
            },
        };
        byte[] body = [0, 1, 255];
        var (back, bytes) = RabbitCopy.Unpack(RabbitCopy.Pack(properties, body));
        Assert.Equal(body, bytes.ToArray());
        Assert.Equal(("m1", "c1", "t", "application/json", "gzip", "r", "a", "9000", (byte)7, 1_797_000_000L), (back.MessageId, back.CorrelationId, back.Type, back.ContentType, back.ContentEncoding, back.ReplyTo, back.AppId, back.Expiration, back.Priority, back.Timestamp.UnixTime));
        Assert.Equivalent(properties.Headers, back.Headers, true);
    }

    public void Dispose() => Directory.Delete(_home, true);
}

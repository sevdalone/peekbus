using System.Diagnostics;
using System.Text;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Messages;
using Peekbus.Features.Plans;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

public class EngineTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MemorySecrets : ISecretStore
    {
        public Dictionary<string, string> Values { get; } = [];
        public void Save(string id, string secret) => Values[id] = secret;
        public string Read(string id) => Values[id];
        public void Delete(string id) => Values.Remove(id);
    }

    private static readonly Progress<int> Quiet = new();

    [Fact]
    public async Task Every_change_is_refused_while_read_only()
    {
        var sample = new SampleBus(TimeProvider.System);
        var bus = new GuardedBus(sample, new WriteLock(TimeProvider.System));
        var billing = (await bus.ListEntities(null, default)).Single(e => e.Name == "billing");
        await Assert.ThrowsAsync<NamespaceIsReadOnlyException>(() => bus.Resend(billing, Shelf.DeadLetters, [88_000], ResendOptions.Default, Quiet, default));
        await Assert.ThrowsAsync<NamespaceIsReadOnlyException>(() => bus.Delete(billing, Shelf.DeadLetters, [88_000], Quiet, default));
        await Assert.ThrowsAsync<NamespaceIsReadOnlyException>(() => bus.Purge(billing, Shelf.DeadLetters, Quiet, default));
        await Assert.ThrowsAsync<NamespaceIsReadOnlyException>(() => bus.Send(billing, new Outgoing("{}"u8.ToArray()), [null], Quiet, default));
        await Assert.ThrowsAsync<NamespaceIsReadOnlyException>(() => bus.CancelScheduled(billing, [1], default));
        Assert.Equal(214, (await bus.ListEntities(null, default)).Single(e => e.Name == "billing").DeadLetters);
    }

    [Fact]
    public void Unlocking_expires_by_itself()
    {
        var clock = new Clock();
        var writeLock = new WriteLock(clock);
        writeLock.Open();
        writeLock.Demand();
        clock.Now += WriteLock.UsualLength;
        Assert.Throws<NamespaceIsReadOnlyException>(writeLock.Demand);
    }

    [Theory]
    [InlineData("ORD-7", true)]
    [InlineData("ord-7", true)]
    [InlineData("ORD-8", false)]
    [InlineData("ΚΑΦΈΣ", true)]
    [InlineData("", true)]
    [InlineData("}", true)]
    public void Body_search_ignores_case(string text, bool found) =>
        Assert.Equal(found, new BodySearch(text).Matches("""{"id":"OORD-7","item":"καφές"}"""u8));

    [Fact]
    public void Body_search_covers_ten_thousand_messages_within_a_frame_budget()
    {
        var bodies = Enumerable.Range(0, 10_000).Select(i => Encoding.UTF8.GetBytes(new string('a', 1500) + $"ORD-{i}")).ToArray();
        var search = new BodySearch("ord-9999");
        for (var i = 0; i < 20; i++) bodies.Count(b => search.Matches(b));
        var samples = Enumerable.Range(0, 11).Select(_ =>
        {
            var start = Stopwatch.GetTimestamp();
            Assert.Equal(1, bodies.Count(b => search.Matches(b)));
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }).Order().ToArray();
        Assert.True(samples[5] < 16, $"median {samples[5]:F2} ms");
    }

    [Fact]
    public void Resend_plan_warns_about_the_other_subscriptions()
    {
        var billing = new BusEntity(EntityKind.Subscription, "billing", "orders") { Active = 38, DeadLetters = 214 };
        var plan = ActionPlan.Resend(billing, 169, [billing, new(EntityKind.Subscription, "audit", "orders"), new(EntityKind.Subscription, "ledger", "payments")]);
        Assert.Equal("214 to 45", plan.Steps[0].Change);
        Assert.Equal("audit", Assert.Single(plan.Steps, s => s.IsWarning).Title);
        Assert.Contains("audit", plan.Caution);
        Assert.DoesNotContain("ledger", plan.Caution);
    }

    [Fact]
    public void Queue_resend_has_no_side_effects_to_warn_about()
    {
        var plan = ActionPlan.Resend(new(EntityKind.Queue, "capture") { Active = 6, DeadLetters = 41 }, 41, []);
        Assert.Equal("", plan.Caution);
        Assert.Equal("6 to 47", plan.Steps[1].Change);
    }

    [Fact]
    public void Message_ids_cannot_be_kept_where_duplicates_are_dropped() =>
        Assert.False(ActionPlan.Resend(new(EntityKind.Queue, "q") { DetectsDuplicates = true }, 1, []).CanKeepIds);

    [Fact]
    public async Task Secrets_never_reach_the_disk()
    {
        var root = Directory.CreateTempSubdirectory("peekbus-test").FullName;
        try
        {
            var secrets = new MemorySecrets();
            var store = new ConnectionStore(new AppFolder(root), secrets, ConnectionStore.Using(new MicrosoftSignIn(new AppFolder(root))));
            var candidate = store.FromConnectionString("Endpoint=sb://shop.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=c2VjcmV0LWtleQ==");
            Assert.Empty(secrets.Values);
            var connection = candidate.Connection;
            store.Keep(candidate);
            store.Keep(store.FromConnectionString("Endpoint=sb://shop.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=c2VjcmV0LXR3bw=="));
            Assert.Single(secrets.Values);
            await store.Cache(connection, [new BusEntity(EntityKind.Queue, "capture") { DeadLetters = 3 }]);
            Assert.All(Directory.GetFiles(root), f => Assert.DoesNotContain("c2VjcmV0", File.ReadAllText(f)));
            Assert.Equal("shop", Assert.Single(store.Load()).Name);
            Assert.Equal(3, Assert.Single(store.CachedEntities(connection)).DeadLetters);
            store.Remove(connection);
            Assert.Empty(secrets.Values);
            Assert.Empty(store.CachedEntities(connection));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("ExceptionType", "Shop.PaymentTimeoutException", "PaymentTimeout")]
    [InlineData("MT-Fault-ExceptionType", "System.Exception", "Exception")]
    [InlineData("Other", "x", "MaxDeliveryCountExceeded")]
    public void Error_label_prefers_the_real_exception(string name, string value, string label) =>
        Assert.Equal(label, new BusMessage { Sequence = 1, Enqueued = default, Body = default, DeadLetterReason = "MaxDeliveryCountExceeded", Properties = [new(name, value)] }.Error);

    [Fact]
    public void Plans_never_show_a_partial_count_as_exact()
    {
        var queue = new BusEntity(EntityKind.Queue, "orders") { Active = 100, DeadLetters = 100, CountsByPeeking = true };
        Assert.Equal(["100 fewer", "100 more"], ActionPlan.Resend(queue, 100, [queue]).Steps.Select(s => s.Change));
        var purge = ActionPlan.Purge(queue, Shelf.DeadLetters);
        Assert.Equal(("Purge 100+ messages", "100+ to 0"), (purge.Title, purge.Steps[0].Change));
        Assert.Contains("There may be more", purge.Caution);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("billing", "billing")]
    [InlineData("https://shop.servicebus.windows.net/billing", "billing")]
    [InlineData("sb://shop.servicebus.windows.net/shop.events/ordercreated", "shop.events/ordercreated")]
    public void Forwarding_targets_are_plain_names(string? target, string name) => Assert.Equal(name, AzureBus.EntityName(target));
}

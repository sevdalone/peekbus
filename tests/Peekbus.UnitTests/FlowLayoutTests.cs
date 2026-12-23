using System.Diagnostics;
using Peekbus.Features.Bus;
using Peekbus.Features.Flow;

namespace Peekbus.UnitTests;

[CollectionDefinition("Timed alone", DisableParallelization = true)]
public class TimedAlone;

[Collection("Timed alone")]
public class FlowLayoutTests
{
    private static BusEntity Topic(string name) => new(EntityKind.Topic, name);
    private static BusEntity Queue(string name, long dead = 0, string to = "") => new(EntityKind.Queue, name) { DeadLetters = dead, ForwardsTo = to };
    private static BusEntity Sub(string topic, string name, string to = "", long dead = 0) => new(EntityKind.Subscription, name, topic) { ForwardsTo = to, DeadLetters = dead };

    private static readonly BusEntity[] Shop =
    [
        Topic("orders"), Sub("orders", "billing", dead: 9), Sub("orders", "stock", "pick-and-pack"), Topic("shipments"), Sub("shipments", "tracking", "WEBHOOK-out"),
        Topic("customers"), Sub("customers", "crm", "webhook-out"), Topic("silent"), Queue("pick-and-pack"), Queue("webhook-out", 3), Queue("refunds"),
    ];

    private static FlowPlan Arrange(IReadOnlyList<BusEntity> entities, string filter = "", bool onlyDead = false) => FlowLayout.Arrange(entities, filter, onlyDead, new(StringComparer.OrdinalIgnoreCase));
    private static FlowNode Node(FlowPlan plan, string label) => plan.Nodes.Single(n => n.Label.Equals(label, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Topics_that_feed_the_same_queue_meet_there()
    {
        var plan = Arrange(Shop);
        Assert.Equal(["crm", "tracking"], Node(plan, "webhook-out").Before.Select(b => b.Label).Order());
        Assert.InRange(Math.Abs(Node(plan, "shipments").Y - Node(plan, "customers").Y), 1, 100);
    }

    [Fact]
    public void Nothing_overlaps()
    {
        foreach (var column in Arrange(Shop).Nodes.GroupBy(n => n.Column))
        {
            var rows = column.Select(n => n.Y).Order().ToList();
            Assert.All(rows.Zip(rows.Skip(1)), pair => Assert.True(pair.Second - pair.First >= FlowLayout.RowHeight));
        }
    }

    [Fact]
    public void Queues_without_a_topic_and_topics_without_subscriptions_are_shown()
    {
        var plan = Arrange(Shop);
        Assert.Empty(Node(plan, "refunds").Before);
        Assert.True(plan.LooseQueuesAt > 0);
        Assert.Contains("dropped", Node(plan, "silent").Note);
    }

    [Fact]
    public void Only_dead_letters_keeps_the_path_to_them() =>
        Assert.Equal(["billing", "crm", "customers", "orders", "shipments", "tracking", "webhook-out"], Arrange(Shop, onlyDead: true).Nodes.Select(n => n.Label.ToLowerInvariant()).Order());

    [Fact]
    public void A_filter_on_a_queue_shows_what_feeds_it() =>
        Assert.Equal(["orders", "pick-and-pack", "stock"], Arrange(Shop, "pick").Nodes.Select(n => n.Label).Order());

    [Fact]
    public void Forwarding_loops_and_unknown_targets_are_drawn_once()
    {
        var plan = Arrange([Topic("a"), Sub("a", "s", "b"), Topic("b"), Sub("b", "s", "a"), Sub("b", "t", "elsewhere")]);
        Assert.Equal(2, plan.Nodes.Count(n => n.Note == "topic"));
        Assert.Null(Node(plan, "elsewhere").Entity);
    }

    [Fact]
    public void Counts_changing_do_not_move_rows()
    {
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var before = FlowLayout.Arrange(Shop, "", false, order);
        var after = FlowLayout.Arrange([.. Shop.Select(e => e.Name == "tracking" ? e with { DeadLetters = 900 } : e)], "", false, order);
        Assert.Equal(before.Nodes.Select(n => (n.Key, n.Y)), after.Nodes.Select(n => (n.Key, n.Y)));
    }

    [Fact]
    public void A_thousand_topics_are_laid_out_quickly()
    {
        var many = Enumerable.Range(0, 1_000).SelectMany(t => Enumerable.Range(0, 6).Select(s => Sub($"topic-{t}", $"handler-{s}", s % 2 == 0 ? $"queue-{t * 7 % 600}" : "", s)).Prepend(Topic($"topic-{t}")))
            .Concat(Enumerable.Range(0, 900).Select(q => Queue($"queue-{q}"))).ToArray();
        for (var i = 0; i < 5; i++) Arrange(many);
        var samples = Enumerable.Range(0, 11).Select(_ =>
        {
            var start = Stopwatch.GetTimestamp();
            Arrange(many);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }).Order().ToArray();
        TestContext.Current.TestOutputHelper!.WriteLine($"layout median {samples[5]:F1} ms");
        Assert.True(samples[5] < 50, $"median {samples[5]:F1} ms");
    }
}

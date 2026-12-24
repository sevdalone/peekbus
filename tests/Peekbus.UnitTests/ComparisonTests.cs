using Azure.Messaging.ServiceBus.Administration;
using Peekbus.Features.Bus;
using Peekbus.Features.Compare;
using Peekbus.Features.Trends;

namespace Peekbus.UnitTests;

public class ComparisonTests
{
    private static Described Queue(string name, string tries = "10") => new("Queue", "inbox", name, [new("Tries before dead letter", tries)]);
    private static Described Topic(string name) => new("Topic", "waypoints", name, []);
    private static Described Subscription(string topic, string name, params Setting[] settings) => new("Subscription", "git-branch", $"{topic}/{name}", settings) { Parent = $"Topic\n{topic}" };

    [Fact]
    public void Finds_what_is_missing_and_what_differs()
    {
        var found = Comparison.Between(
            [Queue("Payments", "3"), Queue("returns"), Topic("orders"), Subscription("orders", "billing", new Setting("Rule paid", "Amount > 0"))],
            [Queue("payments"), Topic("orders"), Subscription("orders", "billing"), Queue("invoices")], StringComparer.OrdinalIgnoreCase);
        Assert.Equal(["returns", "invoices"], found.Missing.Select(d => d.Name));
        Assert.True(found.Missing[0].IsMissingRight && found.Missing[1].IsMissingLeft);
        Assert.Equal([("orders/billing", "Rule paid", "Amount > 0", "Not set"), ("Payments", "Tries before dead letter", "3", "10")], found.Changed.Select(d => (d.Name, d.What, d.Left, d.Right)));
        Assert.Equal((4, 1, "4 differences, 1 the same"), (found.Count, found.Same, found.Summary));
        Assert.Equal(["Set differently", "Payments"], found.Rows("pay").Select(r => r.Name));
    }

    [Fact]
    public void A_missing_topic_counts_once_with_its_subscriptions()
    {
        var found = Comparison.Between([Topic("orders"), Subscription("orders", "billing"), Subscription("orders", "stock")], [], StringComparer.OrdinalIgnoreCase);
        Assert.Equal(("orders", "Topic with 2 subscriptions"), (Assert.Single(found.Missing).Name, found.Missing[0].What));
    }

    [Fact]
    public void Two_big_connections_with_nothing_in_common_compare_cheaply()
    {
        Described[] Side(string name) => [.. Enumerable.Range(0, 1_000).SelectMany(t => Enumerable.Range(0, 9).Select(i => Subscription($"{name}{t}", $"s{i}")).Prepend(Topic($"{name}{t}")))];
        var (left, right) = (Side("a"), Side("b"));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var found = Comparison.Between(left, right, StringComparer.OrdinalIgnoreCase);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 60_000_000);
        Assert.Equal((2_000, "Topic with 9 subscriptions"), (found.Missing.Count, found.Missing[0].What));
    }

    [Fact]
    public void Rabbit_names_keep_their_case() =>
        Assert.Equal(2, Comparison.Between([Queue("Payments")], [Queue("payments")], StringComparer.Ordinal).Missing.Count);

    [Theory]
    [InlineData(30, "30 seconds"), InlineData(60, "1 minute"), InlineData(90, "1 minute 30 seconds"), InlineData(1_209_600, "14 days"), InlineData(0, "0 seconds")]
    public void Spells_times(int seconds, string text) => Assert.Equal(text, AzureSettings.Spell(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Unlimited_times_are_never() => Assert.Equal("Never", AzureSettings.Spell(TimeSpan.MaxValue));

    [Fact]
    public void Spells_rules()
    {
        Assert.Equal("Every message", AzureSettings.Rule(ServiceBusModelFactory(new TrueRuleFilter())));
        Assert.Equal("Subject = paid and region = north", AzureSettings.Rule(ServiceBusModelFactory(new CorrelationRuleFilter { Subject = "paid", ApplicationProperties = { ["region"] = "north" } })));
        Assert.Equal("Amount > 0, then SET x = 1", AzureSettings.Rule(ServiceBusModelFactory(new SqlRuleFilter("Amount > 0"), new SqlRuleAction("SET x = 1"))));
    }

    private static RuleProperties ServiceBusModelFactory(RuleFilter filter, RuleAction? action = null) => Azure.Messaging.ServiceBus.ServiceBusModelFactory.RuleProperties("paid", filter, action);

    private static BusEntity Counted(long dead, long active, string name = "payments") => new(EntityKind.Queue, name) { DeadLetters = dead, Active = active };

    [Fact]
    public void Trends_need_four_readings_and_say_where_counts_go()
    {
        var log = new TrendLog();
        var now = new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 3; i++) log.Read([Counted(100 + i * 10, 500 - i * 100)], now.AddSeconds(20 * i));
        Assert.False(log.Of(Counted(0, 0), Shelf.DeadLetters)!.HasEnough);
        log.Read([Counted(130, 200)], now.AddSeconds(60));
        var trend = log.Of(Counted(0, 0), Shelf.DeadLetters)!;
        Assert.True(trend.HasEnough);
        Assert.Equal(("Growing, 30 more", "Draining, 300 fewer", "130", "last 1 min"), (trend.DeadText, trend.ActiveText, trend.DeadNow, trend.SpanText));
        log.Read([Counted(1, 1, "stock")], now.AddSeconds(80));
        Assert.Null(log.Of(Counted(0, 0), Shelf.DeadLetters));
        log.Forget();
        Assert.Null(log.Of(Counted(0, 0, "stock"), Shelf.DeadLetters));
    }

    [Fact]
    public void Trends_stay_small()
    {
        var log = new TrendLog();
        var now = new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 5_000; i++) log.Read([Counted(i, 7)], now.AddSeconds(20 * i));
        var readings = log.Of(Counted(0, 0), Shelf.DeadLetters)!.Readings;
        Assert.InRange(readings.Count, 60, TrendLog.Most);
        Assert.Equal((now, 4_999), (readings[0].Time, readings[^1].DeadLetters));
        for (var i = 0; i < 500; i++) log.Read([Counted(4_999, 7)], now.AddDays(2).AddSeconds(20 * i));
        Assert.InRange(log.Of(Counted(0, 0), Shelf.DeadLetters)!.Readings.Count, readings.Count, readings.Count + 2);
    }

    [Fact]
    public void Trends_of_a_huge_connection_share_one_budget()
    {
        var log = new TrendLog();
        var now = new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 200; i++) log.Read([.. Enumerable.Range(0, 5_000).Select(q => Counted(i, i * q, $"queue-{q}"))], now.AddSeconds(20 * i));
        var kept = Enumerable.Range(0, 5_000).Select(q => log.Of(Counted(0, 0, $"queue-{q}"), Shelf.DeadLetters)!.Readings).ToList();
        Assert.InRange(kept.Sum(r => r.Count), 5_000 * 20, TrendLog.MostInAll);
        Assert.Equal((now, 199), (kept[7][0].Time, kept[7][^1].DeadLetters));
    }
}

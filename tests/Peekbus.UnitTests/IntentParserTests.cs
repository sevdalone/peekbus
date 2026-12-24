using System.Diagnostics;
using Peekbus.Features.Bus;
using Peekbus.Features.Commands;

namespace Peekbus.UnitTests;

public class IntentParserTests
{
    private static readonly BusEntity Billing = new(EntityKind.Subscription, "billing", "orders") { Active = 38, DeadLetters = 214 };
    private static readonly BusEntity Audit = new(EntityKind.Subscription, "audit", "orders") { Active = 5 };
    private static readonly BusEntity Capture = new(EntityKind.Queue, "payment-capture") { Active = 6, DeadLetters = 41 };
    private static readonly BusEntity Orders = new(EntityKind.Topic, "orders");
    private static readonly BusEntity[] All = [Orders, Billing, Audit, Capture];

    private static CommandContext Context(string current = "", bool unlocked = false) => new(All, current, unlocked);
    private static Intent First(string text, string current = "") => IntentParser.Suggest(text, Context(current))[0].Intent;

    [Theory]
    [InlineData("resend dead letters in billing")]
    [InlineData("retry billing")]
    [InlineData("resend orders billing")]
    [InlineData("RESEND all messages in orders/billing")]
    public void Resend_is_understood_in_plain_words(string text) =>
        Assert.Equal(Billing, Assert.IsType<Intent.Resend>(First(text)).Entity);

    [Fact]
    public void Resend_takes_an_error_filter()
    {
        var resend = Assert.IsType<Intent.Resend>(First("resend dead letters in billing where error is PaymentGatewayTimeout"));
        Assert.Equal("PaymentGatewayTimeout", resend.Filter.Error);
        Assert.Equal(Billing, resend.Entity);
    }

    [Fact]
    public void Resend_takes_a_body_filter() =>
        Assert.Equal("ORD-1", Assert.IsType<Intent.Resend>(First("resend billing where body has ORD-1")).Filter.Text);

    [Fact]
    public void Resend_is_never_offered_where_nothing_is_dead() =>
        Assert.DoesNotContain(IntentParser.Suggest("resend audit", Context()), s => s.Intent is Intent.Resend { Entity.Name: "audit" });

    [Fact]
    public void Purge_means_dead_letters_unless_active_is_said()
    {
        Assert.Equal(Shelf.DeadLetters, Assert.IsType<Intent.Purge>(First("purge payment-capture")).Shelf);
        Assert.Equal(Shelf.Active, Assert.IsType<Intent.Purge>(First("purge active in payment-capture")).Shelf);
    }

    [Theory]
    [InlineData("payment")]
    [InlineData("pcap")]
    [InlineData("open capture")]
    public void Entities_open_by_partial_name(string text) =>
        Assert.Equal(Capture, Assert.IsType<Intent.Open>(First(text)).Entity);

    [Fact]
    public void Find_searches_the_named_entity()
    {
        var find = Assert.IsType<Intent.Find>(First("find ORD-70418 in billing"));
        Assert.Equal(("ORD-70418", Billing), (find.Text, find.Entity));
    }

    [Fact]
    public void Free_text_offers_the_whole_namespace_then_the_open_entity()
    {
        var found = IntentParser.Suggest("ORD-70418", Context("orders/billing")).Select(s => s.Intent).ToList();
        Assert.Equal(new Intent.FindEverywhere("ORD-70418"), found[0]);
        Assert.Equal(new Intent.Find(Billing, Shelf.DeadLetters, "ORD-70418"), found[1]);
    }

    [Theory]
    [InlineData("find ORD-70418 everywhere")]
    [InlineData("find ORD-70418 in everywhere")]
    [InlineData("find \"ORD-70418\" in all")]
    public void Everywhere_searches_the_whole_namespace(string text) =>
        Assert.Equal("ORD-70418", Assert.IsType<Intent.FindEverywhere>(First(text, "orders/billing")).Text);

    [Theory]
    [InlineData("")]
    [InlineData("where")]
    [InlineData("resend where")]
    [InlineData("resend  where ")]
    [InlineData("find in")]
    [InlineData("find \"\" in billing")]
    [InlineData(" / ")]
    public void Unfinished_input_never_throws(string text) => IntentParser.Suggest(text, Context("orders/billing"));

    [Fact]
    public void Comparing_and_removed_messages_are_offered_when_they_can_open()
    {
        var context = Context() with { CanCompare = true, HasRemoved = true };
        Assert.IsType<Intent.CompareConnections>(IntentParser.Suggest("compare", context)[0].Intent);
        Assert.IsType<Intent.CompareConnections>(IntentParser.Suggest("compare with another", context)[0].Intent);
        Assert.IsType<Intent.RemovedMessages>(IntentParser.Suggest("removed messages", context)[0].Intent);
        Assert.IsType<Intent.Ask>(IntentParser.Suggest("compare billing and audit", context)[0].Intent);
        Assert.DoesNotContain(IntentParser.Suggest("removed messages", Context()), s => s.Intent is Intent.RemovedMessages);
    }

    [Fact]
    public void Suggestions_stay_within_a_frame_for_a_huge_namespace()
    {
        var many = Enumerable.Range(0, 10_000).Select(i => new BusEntity(EntityKind.Subscription, $"handler-{i}", $"topic-{i % 400}") { DeadLetters = i % 9 }).ToArray();
        var context = new CommandContext(many, "", false);
        for (var i = 0; i < 30; i++) IntentParser.Suggest("resend dead letters in handler-99 where error is Timeout", context);
        var samples = Enumerable.Range(0, 21).Select(_ =>
        {
            var start = Stopwatch.GetTimestamp();
            IntentParser.Suggest("resend dead letters in handler-99 where error is Timeout", context);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }).Order().ToArray();
        Assert.True(samples[10] < 16, $"median {samples[10]:F2} ms");
    }
}

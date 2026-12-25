using System.Text;
using Peekbus.Features.Bus;
using Peekbus.Features.Messages;

namespace Peekbus.UnitTests;

public sealed class MessagePairTests
{
    private static BusMessage Message(long key, string body, params MessageProperty[] properties) => new() { Sequence = key, Enqueued = default, Body = Encoding.UTF8.GetBytes(body), IsEditable = true, Subject = "Order", Properties = properties };

    private static string Drawn(string left, string right) => string.Join("|", MessagePairViewModel.Lines(left, right).Select(r => $"{(r.IsMissingLeft ? "-" : r.Left)}{(r.Differs ? "!" : "=")}{(r.IsMissingRight ? "-" : r.Right)}"));

    [Theory]
    [InlineData("a\nb\nc", "a\nx\nc", "a=a|b!x|c=c")]
    [InlineData("a\nc", "a\nb\nc", "a=a|-!b|c=c")]
    [InlineData("a\nb\nc", "a\nc", "a=a|b!-|c=c")]
    [InlineData("\"a\": 1\n\"b\": 2", "\"b\": 3", "\"a\": 1!-|\"b\": 2!\"b\": 3")]
    [InlineData("\"b\": 3", "\"a\": 1\n\"b\": 2", "-!\"a\": 1|\"b\": 3!\"b\": 2")]
    [InlineData("", "", "")]
    public void Lines_stand_next_to_their_match(string left, string right, string drawn) => Assert.Equal(drawn, Drawn(left, right));

    [Fact]
    public void Every_line_is_kept_in_order()
    {
        var random = new Random(7);
        for (var round = 0; round < 300; round++)
        {
            var (left, right) = (Text(), Text());
            var rows = MessagePairViewModel.Lines(left, right);
            Assert.Equal(left, string.Join('\n', rows.Where(r => !r.IsMissingLeft).Select(r => r.Left)));
            Assert.Equal(right, string.Join('\n', rows.Where(r => !r.IsMissingRight).Select(r => r.Right)));
        }
        string Text() => string.Join('\n', Enumerable.Range(0, random.Next(1, 14)).Select(_ => $"\"{(char)('a' + random.Next(5))}\": {random.Next(3)}"));
    }

    [Fact]
    public void Only_differences_show_until_asked_for_the_rest()
    {
        var body = "{" + string.Join(",", Enumerable.Range(0, 20).Select(i => $"\"f{i}\":{i}")) + "}";
        var pair = new MessagePairViewModel(Message(1, body, new MessageProperty("Region", "north"), new MessageProperty("Same", "x")), null, Message(2, body.Replace("\"f9\":9", "\"f9\":0"), new MessageProperty("Same", "x")), null, () => { });
        Assert.Equal("1 body line and 1 detail differ", pair.Summary);
        Assert.Equal(2, pair.Rows.Count(r => r.Differs));
        Assert.Contains(pair.Rows, r => r.Gap == "8 lines are the same");
        Assert.Contains(pair.Rows, r => r is { Name: "Region", IsMissingRight: true });
        Assert.Contains(pair.Rows, r => r.Gap == "All the same");
        pair.ShowsAll = true;
        Assert.DoesNotContain(pair.Rows, r => r.IsGap);
    }

    [Fact]
    public void Edits_count_and_equal_messages_say_so()
    {
        Assert.Equal("No differences", new MessagePairViewModel(Message(1, "{\"a\":1}"), null, Message(2, "{\"a\":1}"), null, () => { }).Summary);
        var pair = new MessagePairViewModel(Message(1, "x"), null, Message(2, "x"), "y", () => { });
        Assert.Equal("1 body line differs, the rest is the same", pair.Summary);
        Assert.EndsWith("with your edit", pair.RightTitle);
    }

    [Fact]
    public void A_difference_far_into_a_long_line_is_visible()
    {
        var start = new string('x', 50_000);
        var row = Assert.Single(MessagePairViewModel.Lines(start + "A", start + "B"));
        Assert.EndsWith("A", row.ShownLeft);
        Assert.EndsWith("B", row.ShownRight);
        Assert.InRange(row.ShownLeft.Length, 1, 2_002);
    }
}

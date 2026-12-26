using System.Text;
using System.Text.Json;
using Peekbus.Features.Bus;
using Peekbus.Features.Export;
using Peekbus.Features.Import;
using Peekbus.Features.Messages;
using Peekbus.Features.Rabbit;

namespace Peekbus.UnitTests;

public sealed class PackedTests
{
    private static readonly IProgress<int> Quiet = new Progress<int>();
    private const string Order = """{"orderId":"ORD-1","note":"πληρωμή"}""";

    private static string Unpacked(ReadOnlyMemory<byte> body) => Encoding.UTF8.GetString(new Unpacker().Read(body)!);

    [Fact]
    public void A_packed_body_comes_back() => Assert.Equal(Order, Unpacked(Packed.Pack(Encoding.UTF8.GetBytes(Order))));

    [Fact]
    public void Other_bodies_stay_as_they_are()
    {
        var packed = Packed.Pack(Encoding.UTF8.GetBytes(Order));
        byte[] wrong = [.. packed];
        wrong[14] ^= 0xFF;
        foreach (var body in new byte[][] { [], "{}"u8.ToArray(), [0x1f], [0x1f, 0x8b, 0x08], [0x1f, 0x8b, 0x08, 1, 2, 3, 4, 5, 6, 7, 8, 9], Packed.Pack([0xff, 0xfe, 0x00]), wrong, packed[..^1], packed[..^9], packed[..20] })
            Assert.Null(new Unpacker().Read(body));
    }

    [Fact]
    public void A_body_that_grows_without_end_is_refused()
    {
        var bomb = Packed.Pack(new byte[Unpacker.MostPerBody + 1]);
        Assert.InRange(bomb.Length, 0, 20_000);
        Assert.Null(new Unpacker().Read(bomb));
        var large = Packed.Pack(new byte[Unpacker.MostPerBody]);
        var unpacker = new Unpacker();
        Assert.Equal(16, Enumerable.Range(0, 40).Count(_ => unpacker.Read(large) is not null));
    }

    [Fact]
    public void An_edit_is_packed_only_if_the_message_was()
    {
        Assert.Equal("fixed", Unpacked(Packed.Like(Packed.Pack("old"u8), "fixed")));
        Assert.Equal("fixed", Encoding.UTF8.GetString(Packed.Like("old"u8.ToArray(), "fixed")));
    }

    [Fact]
    public async Task RabbitMQ_shows_the_text_and_resends_it_packed()
    {
        var server = new FakeRabbit().WithFailures(0);
        var body = Packed.Pack(Encoding.UTF8.GetBytes(Order));
        for (var i = 1; i < 3; i++)
        {
            var dead = FakeLine.Dead(i, "billing", body);
            dead.Properties.ContentEncoding = "gzip";
            server.Line.Queues["billing.failed"].Add(dead);
        }
        var bus = server.Bus();
        var failed = (await bus.ListEntities(null, default)).Single(e => e is { Name: "billing.failed", Kind: EntityKind.Queue });
        var shown = await bus.Peek(failed, Shelf.DeadLetters, 0, 1000, default);
        Assert.All(shown, m => Assert.Equal((Order, true, false, (long)body.Length), (m.Text, m.IsEditable, m.IsCut, m.Size)));
        Assert.Equal(new BatchOutcome(2, 0, 0, ""), await bus.Resend(failed, Shelf.DeadLetters, [.. shown.Select(m => m.Key)], new ResendOptions(false, new Dictionary<long, string> { [shown[0].Key] = "fixed" }), Quiet, default));
        var back = server.Line.Queues["billing"];
        Assert.Equal(["fixed", Order], back.Select(m => Unpacked(m.Body)));
        Assert.All(back, m => Assert.Equal("gzip", m.Properties.ContentEncoding));
    }

    [Fact]
    public void An_export_keeps_the_text_and_an_import_packs_it_again()
    {
        var packed = Packed.Pack(Encoding.UTF8.GetBytes(Order));
        var message = new BusMessage { Sequence = 1, Enqueued = default, Body = Encoding.UTF8.GetBytes(Order), PackedSize = packed.Length };
        using var file = new MemoryStream();
        MessageExport.Write(file, ExportFormat.Json, [message]);
        var written = JsonDocument.Parse(file.ToArray()).RootElement[0];
        Assert.Equal(("gzip", "ORD-1"), (written.GetProperty("bodyCompression").GetString(), written.GetProperty("body").GetProperty("orderId").GetString()));
        var read = Assert.Single(MessageFile.Read("a.json", file.ToArray()).Messages);
        Assert.Equal(Order, Unpacked(read.Body));
    }

    [Fact]
    public void A_compression_from_a_newer_version_is_not_sent_unpacked()
    {
        var file = MessageFile.Read("a.json", """[{"body":"x"},{"body":"y","bodyCompression":"zstd"}]"""u8.ToArray());
        Assert.Equal((1, 1), (file.Messages.Count, file.Unreadable));
    }

    [Fact]
    public async Task Search_and_fields_see_the_text()
    {
        var bus = new SampleBus(TimeProvider.System);
        var messages = await bus.Peek(new BusEntity(EntityKind.Queue, "webhook-out"), Shelf.DeadLetters, 0, 10, default);
        Assert.All(messages, m => Assert.True(m.IsPacked && m.Size < m.Body.Length));
        Assert.All(messages, m => Assert.True(new MessageFilter("", "TEA-114").Compile()(m)));
        Assert.Contains(MessageField.In(messages), f => f.Label == "payment.gateway");
        Assert.Contains(InspectorViewModel.Describe(messages[0]), f => f is { Name: "Body" } && f.Value.StartsWith("Compressed with gzip"));
    }
}

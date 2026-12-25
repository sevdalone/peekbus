using System.Text;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Messages;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

public sealed class MessageFieldTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("peekbus-fields").FullName;

    private sealed class NoSecrets : ISecretStore
    {
        public void Save(string id, string secret) { }
        public string Read(string id) => "";
        public void Delete(string id) { }
    }

    public void Dispose() => Directory.Delete(_home, true);

    private static BusMessage Message(string body, params (string Name, string Value)[] properties) => new()
    {
        Sequence = 1, Enqueued = default, Body = Encoding.UTF8.GetBytes(body), CorrelationId = "c-1",
        Properties = [.. properties.Select(p => new MessageProperty(p.Name, p.Value))],
    };

    private static MessageField Body(string key) => new(FieldSource.Body, key);

    private static string KeyOf(string body, string label) => JsonFields.Read(Encoding.UTF8.GetBytes(body))!.Single(s => JsonFields.Label(s.Key) == label).Key;

    [Theory]
    [InlineData("""{"a":{"b":"x"},"c":1}""", "a.b", "x")]
    [InlineData("""{"skip":{"b":"no"},"a":{"z":[1,{"b":2}],"b":"é\n"}}""", "a.b", "é\n")]
    [InlineData("""{"n":12.50}""", "n", "12.50")]
    [InlineData("""{"n":true}""", "n", "true")]
    [InlineData("""{"n":null}""", "n", "null")]
    public void Reads_a_body_field(string body, string label, string value) => Assert.Equal(value, Body(KeyOf(body, label)).Read(Message(body)));

    [Theory]
    [InlineData("""{"b":1}""")]
    [InlineData("""{"a":1}""")]
    [InlineData("""{"a":{"c":1}}""")]
    [InlineData("""{"a":[{"b":1}]}""")]
    [InlineData("""{"a":{"b":{"c":1}}}""")]
    [InlineData("""{"a":{"b":""")]
    [InlineData("""[{"a":{"b":1}}]""")]
    [InlineData("plain text")]
    [InlineData("")]
    public void A_field_that_is_not_there_reads_as_empty(string body) => Assert.Equal("", Body(KeyOf("""{"a":{"b":1}}""", "a.b")).Read(Message(body)));

    [Fact]
    public void Offers_only_fields_the_messages_have()
    {
        var found = MessageField.In([Message("""{"customer":{"id":7}}""", ("region", "eu")), Message("text", ("Tenant", "a"))]);
        Assert.Contains(new MessageField(FieldSource.Detail, "correlationId"), found);
        Assert.DoesNotContain(new MessageField(FieldSource.Detail, "sessionId"), found);
        Assert.Equal(["region", "Tenant"], found.Where(f => f.Source == FieldSource.Property).Select(f => f.Label));
        Assert.Equal("customer.id", Assert.Single(found, f => f.Source == FieldSource.Body).Label);
    }

    [Fact]
    public void Each_queue_keeps_its_own_view_and_forgetting_the_connection_deletes_it()
    {
        var store = new ConnectionStore(new AppFolder(_home), new NoSecrets(), _ => throw new InvalidOperationException());
        var connection = new Connection(new string('a', 32), "shop", ConnectionKind.MicrosoftSignIn, "shop.servicebus.windows.net");
        store.Keep(new Candidate(connection, ""));
        var region = new MessageField(FieldSource.Property, "region");
        var id = Body(KeyOf("""{"a":{"b":1}}""", "a.b"));
        new QueueViews(store, connection).Keep("orders", new QueueView(region, [id]));
        var again = new QueueViews(store, connection);
        Assert.Equal(region, again.For("orders").Group);
        Assert.Equal([id], again.For("orders").Columns);
        Assert.Same(QueueView.Usual, again.For("refunds"));
        store.Remove(connection);
        Assert.Empty(Directory.GetFiles(_home, "views-*"));
    }

    [Theory]
    [InlineData("""{"orders":null}""")]
    [InlineData("""{"orders":{"Group":null,"Columns":[]}}""")]
    [InlineData("""{"orders":{"Group":{"Source":"Body","Key":null},"Columns":[]}}""")]
    [InlineData("""{"orders":{"Group":{"Source":"Detail","Key":"gone"},"Columns":[]}}""")]
    [InlineData("""{"orders":{"Group":{"Source":"Error","Key":""},"Columns":[null]}}""")]
    [InlineData("""{"orders":{"Group":{"Source":"Error","Key":""},"Columns":null}}""")]
    [InlineData("""{"orders":""")]
    public void A_damaged_view_file_falls_back_to_the_usual_view(string content)
    {
        var store = new ConnectionStore(new AppFolder(_home), new NoSecrets(), _ => throw new InvalidOperationException());
        File.WriteAllText(Path.Combine(_home, "views-sample.json"), content);
        Assert.Same(QueueView.Usual, new QueueViews(store, Connection.Sample).For("orders"));
    }

    private static async Task<MessagesViewModel> Sample()
    {
        IReadOnlyList<BusMessage> all = [.. Enumerable.Range(1, 9).Select(i => new BusMessage
        {
            Sequence = i, Enqueued = default, Body = Encoding.UTF8.GetBytes($$"""{"total":{{i}}}"""), DeadLetterReason = i < 6 ? "Late" : "Broken",
            Subject = i < 5 ? "Placed" : "Paid", MessageId = $"m-{i}", Properties = i < 4 ? [new MessageProperty("region", "eu")] : [],
        })];
        var bus = new MessagesTests.ScriptedBus((_, _) => Task.FromResult(all));
        var messages = new MessagesViewModel();
        messages.Attach(bus);
        await messages.Open(new BusEntity(EntityKind.Queue, "orders") { DeadLetters = 9 }, Shelf.DeadLetters, MessageFilter.None);
        return messages;
    }

    [Fact]
    public async Task Grouping_counts_and_filters_by_the_chosen_field()
    {
        var messages = await Sample();
        var all = messages.Rows.Count;
        messages.ToggleChipCommand.Execute(messages.Chips[0]);
        var subject = new MessageField(FieldSource.Detail, "subject");
        await messages.GroupBy(subject);
        Assert.Equal(all, messages.Rows.Count);
        Assert.Equal("Subject", messages.GroupLabel);
        Assert.Equal(all, messages.Chips.Sum(c => c.Count));
        var chip = messages.Chips[0];
        messages.ToggleChipCommand.Execute(chip);
        Assert.Equal(chip.Count, messages.Rows.Count);
        Assert.All(messages.Rows, r => Assert.Equal(chip.Error, subject.Read(r.Message)));
        await messages.GroupBy(MessageField.Error);
        Assert.Equal(all, messages.Rows.Count);
        Assert.Equal("Error", messages.GroupLabel);
    }

    [Fact]
    public async Task Messages_without_the_field_have_their_own_group()
    {
        var messages = await Sample();
        const int without = 6;
        await messages.GroupBy(new MessageField(FieldSource.Property, "region"));
        var blank = messages.Chips.Single(c => c.IsBlank);
        Assert.Equal(("No value", without), (blank.Label, blank.Count));
        messages.ToggleChipCommand.Execute(blank);
        Assert.Equal(without, messages.Rows.Count);
        Assert.True(messages.Chips.Single(c => c.IsBlank).IsOn);
    }

    [Fact]
    public async Task Up_to_three_columns_show_and_come_out_again()
    {
        var messages = await Sample();
        var fields = MessageField.In([.. messages.Rows.Select(r => r.Message)]).Take(4).ToList();
        foreach (var field in fields) messages.ToggleColumn(field);
        Assert.Equal((fields[0].Label, fields[1].Label, fields[2].Label), (messages.Column1, messages.Column2, messages.Column3));
        Assert.Equal(Plain.Show(MessageRow.Shorten(fields[0].Read(messages.Rows[0].Message))), messages.Rows[0].Cell1);
        messages.ToggleColumn(fields[0]);
        Assert.Equal(fields[1].Label, messages.Column1);
        Assert.Null(messages.Rows[0].Cell3);
    }

    [Fact]
    public async Task A_full_column_list_takes_no_more_until_one_is_out()
    {
        var messages = await Sample();
        var picker = messages.PickColumns(out var ready);
        await ready;
        foreach (var choice in picker.Choices.Take(3).ToList()) picker.Pick(choice);
        Assert.False(picker.Choices[3].MayPick);
        Assert.Contains("most", picker.Hint);
        picker.Pick(picker.Choices[0]);
        Assert.True(picker.Choices[3].MayPick);
    }
}

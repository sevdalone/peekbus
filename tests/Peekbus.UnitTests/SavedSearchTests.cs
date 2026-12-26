using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Messages;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

public sealed class SavedSearchTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("peekbus-searches").FullName;
    private static readonly BusEntity Billing = new(EntityKind.Subscription, "billing", "orders") { DeadLetters = 214, Active = 38 };
    private static readonly SavedSearch Late = new("ORD", MessageField.Error, "PaymentGatewayTimeout", true);

    public void Dispose() => Directory.Delete(_home, true);

    private ConnectionStore Store() => new(new AppFolder(_home), new NoSecrets(), _ => throw new InvalidOperationException());

    [Fact]
    public void Searches_come_back_and_go_with_the_connection()
    {
        var store = Store();
        var connection = new Connection(new string('a', 32), "shop", ConnectionKind.MicrosoftSignIn, "shop.servicebus.windows.net");
        store.Keep(new Candidate(connection, ""));
        var saved = new SavedSearches(store, connection);
        var blank = new SavedSearch("", new MessageField(FieldSource.Property, "region"), "", true);
        Assert.True(saved.Add(Late) && saved.Add(blank) && saved.Add(Late));
        Assert.Equal([blank, Late], new SavedSearches(store, connection).All);
        Assert.Empty(new SavedSearches(store, Connection.Sample).All);
        Assert.True(saved.Remove(blank));
        Assert.Equal([Late], new SavedSearches(store, connection).All);
        store.Remove(connection);
        Assert.Empty(Directory.GetFiles(_home, "searches-*"));
    }

    [Theory]
    [InlineData("[null]"), InlineData("["), InlineData("null"), InlineData("""[{"Text":null,"Value":"","IsExact":true}]"""), InlineData("""[{"Text":"a","Value":null}]"""), InlineData("""[{"Text":"","Value":""}]""")]
    [InlineData("""[{"Text":"a","Value":"b","Field":{"Source":"Detail","Key":"gone"}}]"""), InlineData("""[{"Text":"a","Value":"","Field":{"Source":"Error","Key":""}}]""")]
    public void A_damaged_file_is_ignored(string content)
    {
        File.WriteAllText(Path.Combine(_home, "searches-sample.json"), content);
        Assert.Empty(new SavedSearches(Store(), Connection.Sample).All);
    }

    [Fact]
    public void There_is_a_limit()
    {
        var saved = new SavedSearches();
        for (var i = 0; i < SavedSearches.Most; i++) Assert.True(saved.Add(new SavedSearch($"{i}", null, "", false)));
        Assert.False(saved.Add(Late));
        var picker = new SavedSearchPicker(saved, Late, _ => Task.CompletedTask);
        Assert.Equal((false, true), (picker.MaySave, picker.Hint.Contains("Remove one")));
        picker.RemoveCommand.Execute(saved.All[0]);
        Assert.True(picker.MaySave);
    }

    [Fact]
    public void The_label_says_what_it_finds()
    {
        var region = new MessageField(FieldSource.Property, "region");
        Assert.Equal(["“ORD” and Error is PaymentGatewayTimeout", "“x”", "region has eu", "no region"],
            new[] { Late, new SavedSearch("x", null, "", false), new SavedSearch("", region, "eu", false), new SavedSearch("", region, "", true) }.Select(s => s.Label));
    }

    [Fact]
    public async Task A_saved_search_brings_back_the_text_and_the_group()
    {
        var messages = new MessagesViewModel();
        messages.Attach(new SampleBus(TimeProvider.System));
        await messages.Open(Billing, Shelf.DeadLetters, MessageFilter.None);
        await messages.Whole;
        messages.ToggleChipCommand.Execute(messages.Chips.Single(c => c.Error == "PaymentGatewayTimeout"));
        messages.Search = " ORD-7 ";
        var found = messages.Rows.Select(r => r.Message.Key).ToList();
        Assert.NotEmpty(found);
        messages.PickSearch().SaveCommand.Execute(null);
        messages.Search = "";
        await messages.GroupBy(new MessageField(FieldSource.Detail, "subject"));
        Assert.Equal(214, messages.Rows.Count);
        var picker = messages.PickSearch();
        Assert.False(picker.MaySave);
        await picker.UseCommand.ExecuteAsync(picker.Items[0]);
        Assert.Equal(("ORD-7", "Error", "PaymentGatewayTimeout"), (messages.Search, messages.GroupLabel, messages.ActiveError));
        Assert.Equal(found, messages.Rows.Select(r => r.Message.Key));
        Assert.Contains("is saved", messages.PickSearch().Hint);
    }

    [Fact]
    public async Task A_search_without_a_group_turns_the_group_off_and_keeps_the_field()
    {
        var messages = new MessagesViewModel();
        messages.Attach(new SampleBus(TimeProvider.System));
        await messages.Open(Billing, Shelf.DeadLetters, MessageFilter.None);
        await messages.Whole;
        messages.Search = "ORD-7";
        var found = messages.Rows.Count;
        messages.PickSearch().SaveCommand.Execute(null);
        messages.Search = "";
        await messages.GroupBy(new MessageField(FieldSource.Detail, "subject"));
        messages.ToggleChipCommand.Execute(messages.Chips[0]);
        var picker = messages.PickSearch();
        await picker.UseCommand.ExecuteAsync(picker.Items[0]);
        Assert.Equal(("", "Subject", found), (messages.ActiveError, messages.GroupLabel, messages.Rows.Count));
    }

    [Fact]
    public async Task A_group_that_is_not_here_shows_no_messages()
    {
        var messages = new MessagesViewModel();
        messages.Attach(new SampleBus(TimeProvider.System));
        await messages.Open(Billing, Shelf.DeadLetters, MessageFilter.None);
        await messages.Whole;
        var elsewhere = new SavedSearch("", MessageField.Error, "Elsewhere", true);
        await messages.PickSearch().UseCommand.ExecuteAsync(elsewhere);
        Assert.Equal((0, "Elsewhere", "No messages match"), (messages.Rows.Count, messages.ActiveError, messages.EmptyTitle));
    }

    private sealed class NoSecrets : ISecretStore
    {
        public void Save(string id, string secret) { }
        public string Read(string id) => "";
        public void Delete(string id) { }
    }
}

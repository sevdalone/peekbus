using System.Text;
using Peekbus.Features.Bus;
using Peekbus.Features.Compose;
using Peekbus.Features.Connections;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

public sealed class ComposeTests : IDisposable
{
    private static readonly TimeZoneInfo Athens = TimeZoneInfo.FindSystemTimeZoneById("Europe/Athens");
    private static readonly DateTimeOffset Wednesday = new(2026, 12, 23, 15, 0, 0, TimeSpan.FromHours(2));
    private readonly string _home = Directory.CreateTempSubdirectory("peekbus-compose").FullName;
    private readonly HandClock _clock = new();
    private readonly WriteLock _lock;
    private readonly SampleBus _bus;

    public ComposeTests()
    {
        _lock = new WriteLock(_clock);
        _bus = new SampleBus(_clock);
    }

    private sealed class HandClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Wednesday;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => Athens;
    }

    private sealed class NoSecrets : ISecretStore
    {
        public void Save(string id, string secret) { }
        public string Read(string id) => "";
        public void Delete(string id) { }
    }

    private static readonly Connection Shop = new("5a0b5f0c9c1e4c5f8b7a6d5e4f3c2b1a", "shop", ConnectionKind.MicrosoftSignIn, "shop.servicebus.windows.net");
    private ConnectionStore Store() => new(new AppFolder(_home), new NoSecrets(), _ => _bus);
    private ScheduledRuns Runs() => new(Store(), Shop, _clock);
    private ComposeViewModel Draft(BusEntity? target = null) => new("shop", target ?? new BusEntity(EntityKind.Queue, "refunds"), new GuardedBus(_bus, _lock), _lock, Runs(), _clock);

    [Theory]
    [InlineData("in 20 minutes", "2026-12-23 15:20:00")]
    [InlineData("90s", "2026-12-23 15:01:30")]
    [InlineData("+2h", "2026-12-23 17:00:00")]
    [InlineData("in 3 days", "2026-12-26 15:00:00")]
    [InlineData("16:30", "2026-12-23 16:30:00")]
    [InlineData("14:30", "2026-12-24 14:30:00")]
    [InlineData("at 16:30:05", "2026-12-23 16:30:05")]
    [InlineData("9am", "2026-12-24 09:00:00")]
    [InlineData("12:15 AM", "2026-12-24 00:15:00")]
    [InlineData("tomorrow 09:00", "2026-12-24 09:00:00")]
    [InlineData("Tomorrow at 9:00", "2026-12-24 09:00:00")]
    [InlineData("today 14:00", "2026-12-23 14:00:00")]
    [InlineData("fri 08:00", "2026-12-25 08:00:00")]
    [InlineData("wednesday 08:00", "2026-12-30 08:00:00")]
    [InlineData("2027-01-31 09:00", "2027-01-31 09:00:00")]
    [InlineData("31 Jan 09:00", "2027-01-31 09:00:00")]
    [InlineData("Dec 24, 09:00", "2026-12-24 09:00:00")]
    public void Reads_a_time_the_way_people_write_it(string text, string expected) =>
        Assert.Equal(expected, WhenText.Read(text, Wednesday, Athens)?.ToString("yyyy-MM-dd HH:mm:ss"));

    [Theory, InlineData(""), InlineData("soon"), InlineData("tomorrow"), InlineData("25:00"), InlineData("12:75"), InlineData("30"), InlineData("someday 09:00"), InlineData("13pm")]
    public void Refuses_a_time_it_does_not_understand(string text) => Assert.Null(WhenText.Read(text, Wednesday, Athens));

    [Fact]
    public void Intervals_count_from_the_start()
    {
        var times = new Timetable(null, 5, Interval.Minutes, 3).Times(Wednesday, Athens);
        Assert.Equal([null, Wednesday.AddMinutes(5), Wednesday.AddMinutes(10)], times);
    }

    [Fact]
    public void Daily_messages_keep_their_time_of_day_when_the_clocks_change()
    {
        var start = WhenText.At(new DateTime(2027, 3, 27, 9, 0, 0), Athens);
        var times = new Timetable(start, 1, Interval.Days, 3).Times(Wednesday, Athens);
        Assert.All(times, t => Assert.Equal(9, t!.Value.Hour));
        Assert.Equal(TimeSpan.FromHours(23), times[1] - times[0]);
    }

    [Fact]
    public void Says_what_is_wrong_next_to_the_field()
    {
        var draft = Draft(new BusEntity(EntityKind.Queue, "refunds") { RequiresSession = true });
        Assert.Contains("session ID", draft.SessionError);
        Assert.False(draft.RunCommand.CanExecute(null));
        draft.SessionId = "s1";
        Assert.True(draft.RunCommand.CanExecute(null));
        draft.Repeats = true;
        foreach (var (step, unit, count) in new[] { ("0", 1, "10"), ("x", 1, "10"), ("5", 1, "1"), ("5", 1, "1001"), ("9999", 3, "1000") })
        {
            (draft.StepText, draft.UnitIndex, draft.CountText) = (step, unit, count);
            Assert.NotEmpty(draft.RepeatError);
            Assert.False(draft.RunCommand.CanExecute(null));
        }
        (draft.StepText, draft.UnitIndex, draft.CountText) = ("1", 0, "1000");
        Assert.Empty(draft.RepeatError);
        draft.IsLater = true;
        draft.When = "today 14:00";
        Assert.Equal("That time has passed", draft.WhenError);
        draft.When = "16:00";
        Assert.Equal("Today at 16:00, in 1 hour", draft.WhenResult);
        _clock.Now = Wednesday.AddHours(2);
        draft.Tick();
        Assert.False(draft.RunCommand.CanExecute(null));
    }

    [Fact]
    public async Task Nothing_goes_out_until_it_is_unlocked_and_sent_again()
    {
        var draft = Draft();
        await draft.RunCommand.ExecuteAsync(null);
        Assert.True(_lock.IsOpen);
        Assert.False(draft.IsDone);
        await draft.RunCommand.ExecuteAsync(null);
        Assert.False(draft.IsDone);
        Thread.Sleep(450);
        await draft.RunCommand.ExecuteAsync(null);
        Assert.Equal(("1 message sent", "It went to refunds."), (draft.ResultTitle, draft.ResultText));
        await draft.RunCommand.ExecuteAsync(null);
        Assert.Single(await _bus.Peek(draft.Target, Shelf.Active, 0, 10, default));
    }

    [Fact]
    public async Task Repeats_are_remembered_after_a_restart_without_their_contents()
    {
        Store().Keep(new Candidate(Shop, ""));
        _lock.Open();
        var draft = Draft();
        draft.Document.Text = "secret-body";
        (draft.Repeats, draft.CountText, draft.MessageId) = (true, "4", "tick");
        await draft.RunCommand.ExecuteAsync(null);
        Assert.DoesNotContain("secret-body", string.Concat(Directory.GetFiles(_home).Select(File.ReadAllText)));
        _clock.Now = Wednesday.AddMinutes(6);
        var reopened = Draft();
        Assert.Equal("2 messages still to go", Assert.Single(reopened.Pending).Title);
        await reopened.CancelRunCommand.ExecuteAsync(reopened.Pending[0]);
        Assert.Empty(reopened.Pending);
        Assert.Empty(Draft().Pending);
        var arrived = await _bus.Peek(draft.Target, Shelf.Active, 0, 10, default);
        Assert.Equal(["tick-1", "tick-2"], arrived.Select(m => m.MessageId).Order());
        Store().Remove(Shop);
        Assert.DoesNotContain(Directory.GetFiles(_home), f => f.Contains("scheduled"));
    }

    [Fact]
    public async Task An_untouched_copy_keeps_its_exact_body_and_property_types()
    {
        _lock.Open();
        var id = Guid.NewGuid();
        var source = new BusMessage
        {
            Sequence = 1, Enqueued = Wednesday, Body = Encoding.UTF8.GetBytes("""{"a":1}"""), MessageId = "old", ReplyTo = "answers",
            Properties = [new("Attempt", "3", 3), new("Key", id.ToString(), id), new("Rush", "True", true)],
        };
        var draft = Draft();
        draft.Copy(source, null);
        Assert.True(draft.ShowsMore);
        Assert.Contains("\n", draft.Document.Text);
        draft.Properties[0].Text = "4";
        await draft.RunCommand.ExecuteAsync(null);
        var sent = Assert.Single(await _bus.Peek(draft.Target, Shelf.Active, 0, 10, default));
        Assert.Equal("""{"a":1}""", sent.Text);
        Assert.Equal("answers", sent.ReplyTo);
        Assert.NotEqual("old", sent.MessageId);
        Assert.Equal([4L, id, true], sent.Properties.Select(p => p.Raw!));
    }

    [Fact]
    public async Task A_body_that_is_not_text_goes_out_unchanged()
    {
        _lock.Open();
        byte[] bytes = [0xFF, 0x00, 0xC3, 0x28];
        var draft = Draft();
        draft.Copy(new BusMessage { Sequence = 1, Enqueued = Wednesday, Body = bytes }, null);
        Assert.False(draft.IsBodyWritable);
        await draft.RunCommand.ExecuteAsync(null);
        Assert.Equal(bytes, Assert.Single(await _bus.Peek(draft.Target, Shelf.Active, 0, 10, default)).Body.ToArray());
    }

    [Fact]
    public void Properties_are_checked_against_their_type()
    {
        PropertyRow Row(string name, string text, PropertyKind kind) => new() { Name = name, Text = text, KindIndex = (int)kind };
        var rows = new[] { Row("a", "x", PropertyKind.Number), Row("b", "yes", PropertyKind.TrueOrFalse), Row("c", "never", PropertyKind.Date), Row("", "x", PropertyKind.Text), Row("d", "1", PropertyKind.Text), Row("d", "2", PropertyKind.Text) };
        Assert.All(rows, r => Assert.NotEmpty(r.Check(rows)));
        Assert.Empty(new PropertyRow().Check(rows));
        Assert.Equal(3.5, Row("a", "3.5", PropertyKind.Number).Value());
    }

    public void Dispose() => Directory.Delete(_home, true);
}

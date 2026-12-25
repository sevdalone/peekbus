using System.Net;
using Peekbus.Features.Settings;
using Peekbus.Features.Updates;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

public sealed class UpdateTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("peekbus-updates").FullName;
    private readonly Clock _clock = new();
    private readonly Shelf _shelf = new();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Shelf : IReleases
    {
        public Version? Out { get; set; } = new(0, 9, 0);
        public int Asked;
        public Task<Version> Newest(CancellationToken cancel)
        {
            Interlocked.Increment(ref Asked);
            return Out is { } version ? Task.FromResult(version) : throw new HttpRequestException("offline");
        }
    }

    private sealed class Answer(HttpStatusCode status, string? location) : HttpMessageHandler
    {
        public HttpRequestMessage? Asked { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Asked = request;
            var answer = new HttpResponseMessage(status);
            if (location is not null) answer.Headers.TryAddWithoutValidation("Location", location);
            return Task.FromResult(answer);
        }
    }

    private UpdatesViewModel Page() => new(_shelf, new AppFolder(_home), new Version(0, 8, 0, 0), _clock);

    private static async Task Until(Func<bool> ready)
    {
        for (var i = 0; i < 400 && !ready(); i++) await Task.Delay(5);
        Assert.True(ready());
    }

    [Theory]
    [InlineData("https://github.com/sevdalone/peekbus/releases/tag/v0.9.0", "0.9.0")]
    [InlineData("/sevdalone/peekbus/releases/tag/v1.20.3", "1.20.3")]
    [InlineData("https://github.com/sevdalone/peekbus/releases/tag/v0.9.0-beta", null)]
    [InlineData("https://github.com/sevdalone/peekbus/releases/tag/v0.9", null)]
    [InlineData("https://github.com/sevdalone/peekbus/releases/tag/v0.9.99999999999", null)]
    [InlineData("https://github.com/sevdalone/peekbus/releases", null)]
    [InlineData("https://github.com/other/peekbus/releases/tag/v0.9.0", null)]
    [InlineData(null, null)]
    public void Reads_only_a_plain_version(string? address, string? version) => Assert.Equal(version, GitHubReleases.Read(address)?.ToString());

    [Fact]
    public async Task The_request_says_nothing_about_the_user()
    {
        var handler = new Answer(HttpStatusCode.Found, "https://github.com/sevdalone/peekbus/releases/tag/v0.9.0");
        Assert.Equal(new Version(0, 9, 0), await new GitHubReleases(() => handler).Newest(default));
        Assert.Equal("https://github.com/sevdalone/peekbus/releases/latest", handler.Asked!.RequestUri!.ToString());
        Assert.Equal("User-Agent: Peekbus", handler.Asked.Headers.ToString().Trim());
        Assert.Null(handler.Asked.Content);
        await Assert.ThrowsAsync<HttpRequestException>(() => new GitHubReleases(() => new Answer(HttpStatusCode.OK, null)).Newest(default));
    }

    [Fact]
    public void It_is_off_until_chosen()
    {
        var store = new PreferenceStore(new AppFolder(_home));
        Assert.False(store.Read().TellsAboutVersions);
        store.Save(Preferences.Usual);
        Assert.False(store.Read().TellsAboutVersions);
        store.Save(Preferences.Usual with { TellsAboutVersions = true });
        Assert.True(store.Read().TellsAboutVersions);
        Assert.Equal((0, false), (_shelf.Asked, Page().ShowsNews));
    }

    [Fact]
    public async Task Asks_once_a_day_and_remembers_in_between()
    {
        var first = Page();
        first.Watch(true);
        await Until(() => first.ShowsNews);
        Assert.Equal("Peekbus 0.9.0 is out. You have 0.8.0.", first.News);
        first.Watch(false);
        Assert.False(first.ShowsNews);
        _clock.Now += TimeSpan.FromHours(23);
        var second = Page();
        second.Watch(true);
        Assert.True(second.ShowsNews);
        await Task.Delay(50);
        Assert.Equal(1, _shelf.Asked);
        second.Watch(false);
        _clock.Now += TimeSpan.FromHours(2);
        _shelf.Out = new Version(0, 10, 0);
        var third = Page();
        third.Watch(true);
        await Until(() => third.News.StartsWith("Peekbus 0.10.0", StringComparison.Ordinal));
        Assert.Equal(2, _shelf.Asked);
    }

    [Fact]
    public async Task A_dismissed_version_stays_away_until_the_next_one()
    {
        var page = Page();
        page.Watch(true);
        await Until(() => page.ShowsNews);
        page.Dismiss();
        Assert.False(page.ShowsNews);
        page.Watch(false);
        var later = Page();
        await later.Check();
        later.Watch(true);
        Assert.False(later.ShowsNews);
        _shelf.Out = new Version(0, 10, 0);
        await later.Check();
        Assert.True(later.ShowsNews);
    }

    [Fact]
    public async Task A_failed_look_is_quiet_unless_the_user_asked()
    {
        _shelf.Out = null;
        var page = Page();
        page.Watch(true);
        await Until(() => _shelf.Asked == 1);
        Assert.Equal((false, ""), (page.ShowsNews, page.Answer));
        await page.Check();
        Assert.StartsWith("GitHub didn’t answer", page.Answer);
        _shelf.Out = new Version(0, 8, 0);
        await page.Check();
        Assert.Equal(("You have the newest version.", false), (page.Answer, page.HasNewer));
    }

    [Fact]
    public async Task GitHub_answers_as_expected()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("PEEKBUS_REAL_GITHUB") is null, "Set PEEKBUS_REAL_GITHUB to ask the real GitHub.");
        Assert.True(await new GitHubReleases(() => new SocketsHttpHandler { AllowAutoRedirect = false }).Newest(default) >= new Version(0, 8, 0));
    }

    public void Dispose() => Directory.Delete(_home, true);
}

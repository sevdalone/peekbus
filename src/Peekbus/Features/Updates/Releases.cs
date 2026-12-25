using System.Globalization;
using System.Net;

namespace Peekbus.Features.Updates;

public interface IReleases
{
    Task<Version> Newest(CancellationToken cancel);
}

public sealed class GitHubReleases(Func<HttpMessageHandler> transport) : IReleases
{
    private static readonly Uri Latest = new("https://github.com/sevdalone/peekbus/releases/latest");

    public static Uri PageOf(Version version) => new($"https://github.com/sevdalone/peekbus/releases/tag/v{version.ToString(3)}");

    public async Task<Version> Newest(CancellationToken cancel)
    {
        using var client = new HttpClient(transport()) { Timeout = TimeSpan.FromSeconds(15) };
        using var request = new HttpRequestMessage(HttpMethod.Head, Latest);
        request.Headers.UserAgent.ParseAdd("Peekbus");
        using var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        return answer.StatusCode == HttpStatusCode.Found && Read(answer.Headers.Location?.OriginalString) is { } version ? version
            : throw new HttpRequestException($"GitHub gave no version number (answer {(int)answer.StatusCode}).");
    }

    internal static Version? Read(string? address)
    {
        const string start = "/sevdalone/peekbus/releases/tag/v";
        if (!Uri.TryCreate(Latest, address, out var page) || !page.AbsolutePath.StartsWith(start, StringComparison.Ordinal)) return null;
        var parts = page.AbsolutePath[start.Length..].Split('.');
        var numbers = new int[3];
        if (parts.Length != numbers.Length) return null;
        for (var i = 0; i < numbers.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return null;
        return new Version(numbers[0], numbers[1], numbers[2]);
    }
}

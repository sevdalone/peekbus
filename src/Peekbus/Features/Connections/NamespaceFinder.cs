using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Azure;
using Azure.Core;
using Azure.Identity;

namespace Peekbus.Features.Connections;

public sealed record FoundNamespace(string Name, string Host, string Subscription, string Region, string Tier)
{
    public AzureAccount Account { get; init; } = AzureAccount.Default;
    public string Spoken => $"{Name}, {Subscription}, {Region}, {Tier}";
}

public sealed record Discovery(IReadOnlyList<FoundNamespace> Namespaces, IReadOnlyList<AzureAccount> Unread);

public interface INamespaceFinder
{
    Task<Discovery> Find(CancellationToken cancel);
}

public sealed class NamespaceFinder(IAzureAccounts accounts, Func<HttpMessageHandler> transport) : INamespaceFinder
{
    private const string Scope = "https://management.azure.com/.default";
    private const string Address = "https://management.azure.com/providers/Microsoft.ResourceGraph/resources?api-version=2022-10-01";
    private const string Query = """
        resources
        | where type =~ 'microsoft.servicebus/namespaces'
        | project id, name, location, tier = tostring(sku.name), endpoint = tostring(properties.serviceBusEndpoint), subscriptionId
        | join kind=leftouter (resourcecontainers | where type =~ 'microsoft.resources/subscriptions' | project subscription = name, subscriptionId) on subscriptionId
        | project id, name, location, tier, endpoint, subscription
        | order by name asc
        """;

    public async Task<Discovery> Find(CancellationToken cancel)
    {
        var known = await accounts.List(cancel);
        if (known.Count == 0) return new Discovery(await Read(AzureAccount.Default, cancel), []);
        var readings = known.Select(account => Read(account, cancel)).ToArray();
        await Task.WhenAll(readings.Select(r => r.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default)));
        cancel.ThrowIfCancellationRequested();
        var read = readings.Where(r => r.IsCompletedSuccessfully).SelectMany(r => r.Result).DistinctBy(n => n.Host, StringComparer.OrdinalIgnoreCase);
        if (!readings.Any(r => r.IsCompletedSuccessfully)) await readings[0];
        return new Discovery(
            [.. read.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)],
            [.. known.Where((_, i) => readings[i].Exception?.InnerException is AuthenticationFailedException)]);
    }

    private async Task<List<FoundNamespace>> Read(AzureAccount account, CancellationToken cancel)
    {
        var token = await accounts.For(account).GetTokenAsync(new TokenRequestContext([Scope]), cancel);
        using var client = new HttpClient(transport()) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        var found = new List<FoundNamespace>();
        string? next = null;
        do
        {
            using var body = JsonContent.Create(new GraphRequest(Query, new GraphOptions(next)), GraphJson.Default.GraphRequest);
            using var response = await client.PostAsync(Address, body, cancel);
            if (!response.IsSuccessStatusCode) throw new RequestFailedException((int)response.StatusCode, "Azure didn’t return a list of namespaces.");
            var page = await response.Content.ReadFromJsonAsync(GraphJson.Default.GraphPage, cancel);
            found.AddRange((page?.Data ?? []).Select(row => Read(row) with { Account = account }));
            next = page?.SkipToken;
        }
        while (!string.IsNullOrEmpty(next));
        return found;
    }

    private static FoundNamespace Read(GraphRow row) => new(
        row.Name,
        Uri.TryCreate(row.Endpoint, UriKind.Absolute, out var endpoint) ? endpoint.Host : $"{row.Name}.servicebus.windows.net",
        row.Subscription ?? "", row.Location ?? "", row.Tier ?? "");
}

internal sealed record GraphRequest(string Query, GraphOptions Options);

internal sealed record GraphOptions([property: JsonPropertyName("$skipToken"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SkipToken)
{
    public string ResultFormat => "objectArray";
}

internal sealed record GraphRow(string Name, string? Location, string? Tier, string? Endpoint, string? Subscription);

internal sealed record GraphPage(List<GraphRow>? Data, [property: JsonPropertyName("$skipToken")] string? SkipToken);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(GraphRequest))]
[JsonSerializable(typeof(GraphPage))]
internal sealed partial class GraphJson : JsonSerializerContext;

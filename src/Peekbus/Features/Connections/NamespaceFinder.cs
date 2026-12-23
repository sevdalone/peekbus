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

public sealed record Unread(AzureAccount Account, bool NeedsSignIn, int Status = 0);

public sealed record Discovery(IReadOnlyList<FoundNamespace> Namespaces, IReadOnlyList<Unread> Unread);

public interface INamespaceFinder
{
    Task<Discovery> Find(IReadOnlyList<AzureAccount> signedIn, CancellationToken cancel);
}

public sealed class NamespaceFinder(IAzureAccounts accounts, Func<HttpMessageHandler> transport) : INamespaceFinder
{
    internal const string Scope = "https://management.azure.com/.default";
    private const string Address = "https://management.azure.com/providers/Microsoft.ResourceGraph/resources?api-version=2022-10-01";
    private const string ManagementHost = "management.azure.com";
    private const string TenantsAddress = "https://management.azure.com/tenants?api-version=2022-12-01";
    private const string SubscriptionsAddress = "https://management.azure.com/subscriptions?api-version=2022-12-01";
    private const string UnnamedTenant = "Default Directory";
    private const string Query = """
        resources
        | where type =~ 'microsoft.servicebus/namespaces'
        | project id, name, location, tier = tostring(sku.name), endpoint = tostring(properties.serviceBusEndpoint), subscriptionId
        | join kind=leftouter (resourcecontainers | where type =~ 'microsoft.resources/subscriptions' | project subscription = name, subscriptionId) on subscriptionId
        | project id, name, location, tier, endpoint, subscription
        | order by name asc
        """;

    public async Task<Discovery> Find(IReadOnlyList<AzureAccount> signedIn, CancellationToken cancel)
    {
        var tenants = await Settle(signedIn, account => account.UsesBrowser ? TenantsOrKnown(account, cancel) : Task.FromResult<List<AzureAccount>>([account]), cancel);
        var places = tenants.SelectMany(t => t.Read ?? []).ToList();
        var readings = await Settle(places, account => Read(account, cancel), cancel);
        if (readings.All(r => r.Read is null) && (readings.Concat<IOutcome>(tenants).FirstOrDefault(r => r.Failure is not null)?.Failure) is { } failure && failure is not AuthenticationFailedException)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return new Discovery(
            [.. readings.SelectMany(r => r.Read ?? []).DistinctBy(n => n.Host, StringComparer.OrdinalIgnoreCase).OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)],
            [.. tenants.Concat<IOutcome>(readings).Where(r => r.Failure is not null).Select(r => new Unread(r.Account, r.Failure is AuthenticationFailedException, (r.Failure as RequestFailedException)?.Status ?? 0)).OrderByDescending(u => u.NeedsSignIn)]);
    }

    private interface IOutcome
    {
        AzureAccount Account { get; }
        Exception? Failure { get; }
    }

    private sealed record Outcome<T>(AzureAccount Account, T? Read, Exception? Failure) : IOutcome;

    private static async Task<Outcome<T>[]> Settle<T>(IReadOnlyList<AzureAccount> accounts, Func<AzureAccount, Task<T>> read, CancellationToken cancel) where T : class =>
        await Task.WhenAll(accounts.Select(async account =>
        {
            try
            {
                return new Outcome<T>(account, await read(account), null);
            }
            catch (Exception failure) when (!cancel.IsCancellationRequested && failure is AuthenticationFailedException or RequestFailedException or HttpRequestException or OperationCanceledException)
            {
                return new Outcome<T>(account, null, failure);
            }
        }));

    private async Task<List<AzureAccount>> TenantsOrKnown(AzureAccount account, CancellationToken cancel)
    {
        try
        {
            var tenants = await Tenants(account, cancel);
            accounts.KeepTenants(account, tenants);
            return tenants;
        }
        catch (Exception failure) when (!cancel.IsCancellationRequested && failure is AuthenticationFailedException or RequestFailedException or HttpRequestException or OperationCanceledException)
        {
            if (accounts.KnownTenants(account) is { Count: > 0 } known) return [.. known];
            throw;
        }
    }

    private async Task<List<AzureAccount>> Tenants(AzureAccount account, CancellationToken cancel)
    {
        using var client = await Client(account, cancel);
        var found = new List<AzureAccount>();
        for (string? next = TenantsAddress; next is not null;)
        {
            using var response = await client.GetAsync(next, cancel);
            if (!response.IsSuccessStatusCode) throw new RequestFailedException((int)response.StatusCode, "Azure didn’t return a list of tenants.");
            var page = await response.Content.ReadFromJsonAsync(GraphJson.Default.TenantPage, cancel);
            found.AddRange((page?.Value ?? []).Select(t => account with { Tenant = t.TenantId, TenantName = NameOf(t) }));
            next = page?.NextLink is { Length: > 0 } link && new Uri(link) is { Scheme: "https", Host: ManagementHost } ? link : null;
        }
        return found;
    }

    private static string NameOf(TenantRow tenant) =>
        tenant.DisplayName is { Length: > 0 } and not UnnamedTenant ? tenant.DisplayName : tenant.DefaultDomain is { Length: > 0 } domain ? domain : tenant.DisplayName ?? "";

    private static async Task<bool> HasNoSubscriptions(HttpClient client, CancellationToken cancel)
    {
        using var response = await client.GetAsync(SubscriptionsAddress, cancel);
        return response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync(GraphJson.Default.SubscriptionPage, cancel) is { Value.Count: 0 };
    }

    private async Task<HttpClient> Client(AzureAccount account, CancellationToken cancel)
    {
        var token = await accounts.For(account, mayAsk: false).GetTokenAsync(new TokenRequestContext([Scope]), cancel);
        var client = new HttpClient(transport()) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return client;
    }

    private async Task<List<FoundNamespace>> Read(AzureAccount account, CancellationToken cancel)
    {
        using var client = await Client(account, cancel);
        var found = new List<FoundNamespace>();
        string? next = null;
        do
        {
            using var body = JsonContent.Create(new GraphRequest(Query, new GraphOptions(next)), GraphJson.Default.GraphRequest);
            using var response = await client.PostAsync(Address, body, cancel);
            if (!response.IsSuccessStatusCode)
            {
                if (await HasNoSubscriptions(client, cancel)) return [];
                throw new RequestFailedException((int)response.StatusCode, "Azure didn’t return a list of namespaces.");
            }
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

internal sealed record TenantRow(string TenantId, string? DisplayName, string? DefaultDomain);

internal sealed record SubscriptionRow(string? SubscriptionId);

internal sealed record SubscriptionPage(List<SubscriptionRow>? Value);

internal sealed record TenantPage(List<TenantRow>? Value, string? NextLink);

internal sealed record GraphPage(List<GraphRow>? Data, [property: JsonPropertyName("$skipToken")] string? SkipToken);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(GraphRequest))]
[JsonSerializable(typeof(GraphPage))]
[JsonSerializable(typeof(TenantPage))]
[JsonSerializable(typeof(SubscriptionPage))]
internal sealed partial class GraphJson : JsonSerializerContext;

using System.Text.Json.Serialization;
using Peekbus.Platform;

namespace Peekbus.Features.Connections;

internal sealed record KnownTenant(string Home, string Id, string Name);

[JsonSerializable(typeof(List<KnownTenant>))]
internal sealed partial class TenantJson : JsonSerializerContext;

internal sealed class TenantStore(AppFolder folder)
{
    private const string FileName = "tenants.json";
    private readonly Lock _gate = new();

    public IReadOnlyList<AzureAccount> Of(AzureAccount account) =>
        [.. Load().Where(t => t.Home == account.Home).Select(t => account with { Tenant = t.Id, TenantName = t.Name })];

    public void Keep(AzureAccount account, IReadOnlyList<AzureAccount> tenants)
    {
        lock (_gate) folder.Write(FileName, [.. Load().Where(t => t.Home != account.Home), .. tenants.Select(t => new KnownTenant(account.Home, t.Tenant, t.TenantName))], TenantJson.Default.ListKnownTenant);
    }

    private List<KnownTenant> Load() => folder.Read(FileName, TenantJson.Default.ListKnownTenant) ?? [];
}

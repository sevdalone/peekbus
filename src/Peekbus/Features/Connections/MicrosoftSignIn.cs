using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Core;
using Azure.Identity;

namespace Peekbus.Features.Connections;

public sealed record AzureAccount(string Subscription, string Tenant, string User)
{
    public static AzureAccount Default { get; } = new("", "", "");
}

public interface IAzureAccounts
{
    Task<IReadOnlyList<AzureAccount>> List(CancellationToken cancel);
    TokenCredential For(AzureAccount account);
}

public sealed class MicrosoftSignIn : IAzureAccounts
{
    private const string CommandLine = "az";
    private const string ListAccounts = "account list --output json --only-show-errors";
    private static readonly TimeSpan CommandLineWait = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, TokenCredential> _accounts = new();

    public TokenCredential For(AzureAccount account) => _accounts.GetOrAdd(account.Subscription, _ => new RememberedSignIn(account));

    public async Task<IReadOnlyList<AzureAccount>> List(CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(CommandLineWait);
        var start = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", $"/d /c {CommandLine} {ListAccounts}") : new ProcessStartInfo(CommandLine, ListAccounts);
        (start.RedirectStandardOutput, start.RedirectStandardError, start.UseShellExecute, start.CreateNoWindow) = (true, true, false, true);
        try
        {
            using var process = Process.Start(start)!;
            try
            {
                _ = process.StandardError.ReadToEndAsync(limit.Token);
                return Read(await process.StandardOutput.ReadToEndAsync(limit.Token));
            }
            catch (OperationCanceledException)
            {
                process.Kill(true);
                cancel.ThrowIfCancellationRequested();
                return [];
            }
        }
        catch (Win32Exception)
        {
            return [];
        }
    }

    internal static IReadOnlyList<AzureAccount> Read(string json)
    {
        try
        {
            return [.. (JsonSerializer.Deserialize(json, AccountJson.Default.ListCommandLineAccount) ?? [])
                .Where(a => a.Id != a.TenantId)
                .OrderByDescending(a => a.IsDefault)
                .DistinctBy(a => (a.TenantId, a.User?.Name))
                .Select(a => new AzureAccount(a.Id, a.TenantId, a.User?.Name ?? ""))];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

internal sealed record CommandLineAccount(string Id, string TenantId, bool IsDefault, CommandLineUser? User);

internal sealed record CommandLineUser(string? Name);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<CommandLineAccount>))]
internal sealed partial class AccountJson : JsonSerializerContext;

internal sealed class RememberedSignIn(AzureAccount account) : TokenCredential
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    private readonly Lazy<TokenCredential> _account = new(() => new ChainedTokenCredential(
        account.Subscription.Length == 0 ? new AzureCliCredential() : new AzureCliCredential(new AzureCliCredentialOptions { Subscription = account.Subscription }),
        account.Tenant.Length == 0 ? new InteractiveBrowserCredential() : new InteractiveBrowserCredential(new InteractiveBrowserCredentialOptions { TenantId = account.Tenant })));
    private readonly ConcurrentDictionary<string, AccessToken> _tokens = new();

    public override AccessToken GetToken(TokenRequestContext request, CancellationToken cancel) =>
        Known(request) ?? Remember(request, _account.Value.GetToken(request, cancel));

    public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext request, CancellationToken cancel) =>
        Known(request) ?? Remember(request, await _account.Value.GetTokenAsync(request, cancel));

    private AccessToken? Known(TokenRequestContext request) =>
        request.Claims is null && _tokens.TryGetValue(KeyFor(request), out var token) && token.ExpiresOn - RenewBefore > DateTimeOffset.UtcNow ? token : null;

    private AccessToken Remember(TokenRequestContext request, AccessToken token) => _tokens[KeyFor(request)] = token;

    private static string KeyFor(TokenRequestContext request) => $"{request.TenantId} {string.Join(' ', request.Scopes)}";
}

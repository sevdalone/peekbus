using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Core;
using Azure.Identity;
using Peekbus.Platform;

namespace Peekbus.Features.Connections;

public sealed record AzureAccount(string Subscription, string Tenant, string User)
{
    public string Home { get; init; } = "";
    public string TenantName { get; init; } = "";
    public bool UsesBrowser => Home.Length > 0;
    public static AzureAccount Default { get; } = new("", "", "");
}

public interface IAzureAccounts
{
    Task<IReadOnlyList<AzureAccount>> InBrowser(CancellationToken cancel);
    Task<IReadOnlyList<AzureAccount>> InCommandLine(CancellationToken cancel);
    Task<AzureAccount> SignIn(AzureAccount? again, CancellationToken cancel);
    Task SignOut(AzureAccount account);
    TokenCredential For(AzureAccount account, bool mayAsk = true);
    IReadOnlyList<AzureAccount> KnownTenants(AzureAccount account);
    void KeepTenants(AzureAccount account, IReadOnlyList<AzureAccount> tenants);
}

public sealed class MicrosoftSignIn(AppFolder folder) : IAzureAccounts
{
    private const string CommandLine = "az";
    private const string ListAccounts = "account list --output json --only-show-errors";
    private static readonly TimeSpan CommandLineWait = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, TokenCredential> _accounts = new();
    private readonly BrowserSignIn _browser = new(folder);
    private readonly TenantStore _tenants = new(folder);

    public IReadOnlyList<AzureAccount> KnownTenants(AzureAccount account) => _tenants.Of(account);
    public void KeepTenants(AzureAccount account, IReadOnlyList<AzureAccount> tenants) => _tenants.Keep(account, tenants);

    public TokenCredential For(AzureAccount account, bool mayAsk = true) =>
        _accounts.GetOrAdd($"{account.Subscription} {account.Home} {account.Tenant} {mayAsk}", _ => new RememberedSignIn(Create(account, mayAsk)));

    private TokenCredential Create(AzureAccount account, bool mayAsk) =>
        account.UsesBrowser ? new BrowserCredential(_browser, account, mayAsk)
        : account.Subscription.Length > 0 ? new AzureCliCredential(new AzureCliCredentialOptions { Subscription = account.Subscription })
        : new ChainedTokenCredential(new AzureCliCredential(), new BrowserCredential(_browser, account, mayAsk));

    public Task<IReadOnlyList<AzureAccount>> InBrowser(CancellationToken cancel) => Task.Run(() => _browser.Accounts(cancel), cancel);

    public Task<AzureAccount> SignIn(AzureAccount? again, CancellationToken cancel) => Task.Run(() => _browser.SignIn(again, cancel), cancel);

    public async Task SignOut(AzureAccount account)
    {
        await Task.Run(() => _browser.SignOut(account));
        _tenants.Keep(account, []);
        foreach (var key in _accounts.Keys.Where(k => k.Contains(account.Home))) _accounts.TryRemove(key, out _);
    }

    public Task<IReadOnlyList<AzureAccount>> InCommandLine(CancellationToken cancel) => Task.Run(() => ListCommandLine(cancel), cancel);

    private static async Task<IReadOnlyList<AzureAccount>> ListCommandLine(CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(CommandLineWait);
        var start = OperatingSystem.IsWindows() ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /c {CommandLine} {ListAccounts}") { WorkingDirectory = Environment.SystemDirectory } : new ProcessStartInfo(CommandLineTool.Find(CommandLine) ?? CommandLine, ListAccounts);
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

internal sealed class RememberedSignIn(TokenCredential account) : TokenCredential
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, AccessToken> _tokens = new();

    public override AccessToken GetToken(TokenRequestContext request, CancellationToken cancel) =>
        Known(request) ?? Remember(request, account.GetToken(request, cancel));

    public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext request, CancellationToken cancel) =>
        Known(request) ?? Remember(request, await account.GetTokenAsync(request, cancel));

    private AccessToken? Known(TokenRequestContext request) =>
        request.Claims is null && _tokens.TryGetValue(KeyFor(request), out var token) && token.ExpiresOn - RenewBefore > DateTimeOffset.UtcNow ? token : null;

    private AccessToken Remember(TokenRequestContext request, AccessToken token) => _tokens[KeyFor(request)] = token;

    private static string KeyFor(TokenRequestContext request) => $"{request.TenantId} {string.Join(' ', request.Scopes)}";
}

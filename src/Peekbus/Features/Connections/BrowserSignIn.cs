using System.Collections.Concurrent;
using Azure.Core;
using Azure.Identity;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;
using Peekbus.Platform;

namespace Peekbus.Features.Connections;

internal sealed class BrowserSignIn
{
    private const string AzureCommandLineApp = "04b07795-8ddb-461a-bbee-02f9e1bf7b46";
    private const string Anyone = "https://login.microsoftonline.com/organizations";
    private const string BackToApp = "http://localhost";
    private const string FileName = "sign-in.cache";
    private const string Vault = "Peekbus";
    private const string Entry = "microsoft-sign-in";
    private static readonly TimeSpan BrowserWait = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    private readonly Lazy<Task<IPublicClientApplication>> _app;
    private readonly ConcurrentDictionary<string, AuthenticationResult> _fresh = new();

    public BrowserSignIn(AppFolder folder) => _app = new(() => Create(folder.Root));

    private static async Task<IPublicClientApplication> Create(string root)
    {
        var app = PublicClientApplicationBuilder.Create(AzureCommandLineApp).WithAuthority(Anyone).WithRedirectUri(BackToApp).Build();
        try
        {
            Directory.CreateDirectory(root);
            var storage = new StorageCreationPropertiesBuilder(FileName, root)
                .WithMacKeyChain(Vault, Entry)
                .WithLinuxKeyring("app.peekbus.signin", MsalCacheHelper.LinuxKeyRingDefaultCollection, "Peekbus Microsoft sign-in", new("app", Vault), new("kind", Entry))
                .Build();
            var cache = await MsalCacheHelper.CreateAsync(storage);
            if (OperatingSystem.IsLinux()) cache.VerifyPersistence();
            cache.RegisterCache(app.UserTokenCache);
        }
        catch (Exception unavailable) when (unavailable is MsalCachePersistenceException or IOException or UnauthorizedAccessException)
        {
        }
        return app;
    }

    public async Task<IReadOnlyList<AzureAccount>> Accounts(CancellationToken cancel)
    {
        var app = await _app.Value.WaitAsync(cancel);
        return [.. (await app.GetAccountsAsync()).Where(a => a.HomeAccountId is not null).Select(Describe)];
    }

    public async Task<AzureAccount> SignIn(AzureAccount? again, CancellationToken cancel)
    {
        var result = await Ask([NamespaceFinder.Scope], again, null, cancel);
        var account = Describe(result.Account);
        if (again is not { Tenant.Length: > 0 }) _fresh[account.Home] = result;
        return account;
    }

    public async Task SignOut(AzureAccount account)
    {
        _fresh.TryRemove(account.Home, out _);
        var app = await _app.Value;
        if (await Known(app, account) is { } known) await app.RemoveAsync(known);
    }

    public async Task<AuthenticationResult?> Quietly(TokenRequestContext request, AzureAccount account, CancellationToken cancel)
    {
        if (account.Tenant.Length == 0 && request.Claims is null && request.Scopes is [NamespaceFinder.Scope]
            && _fresh.TryGetValue(account.Home, out var fresh) && fresh.ExpiresOn - RenewBefore > DateTimeOffset.UtcNow) return fresh;
        var app = await _app.Value.WaitAsync(cancel);
        if (await Known(app, account) is not { } known) return null;
        var silent = app.AcquireTokenSilent(request.Scopes, known);
        if (TenantFor(request, account) is { Length: > 0 } tenant) silent = silent.WithTenantId(tenant);
        if (request.Claims is { Length: > 0 } claims) silent = silent.WithClaims(claims);
        try
        {
            return await silent.ExecuteAsync(cancel);
        }
        catch (MsalUiRequiredException)
        {
            return null;
        }
        catch (MsalException failure)
        {
            throw new AuthenticationFailedException(failure.Message, failure);
        }
    }

    public Task<AuthenticationResult> Ask(TokenRequestContext request, AzureAccount account, CancellationToken cancel) =>
        Ask(request.Scopes, account with { Tenant = TenantFor(request, account) }, request.Claims, cancel);

    private async Task<AuthenticationResult> Ask(string[] scopes, AzureAccount? account, string? claims, CancellationToken cancel)
    {
        var app = await _app.Value.WaitAsync(cancel);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(BrowserWait);
        var ask = app.AcquireTokenInteractive(scopes).WithUseEmbeddedWebView(false);
        var known = account is { UsesBrowser: true } ? await Known(app, account) : null;
        ask = known is null ? ask.WithPrompt(Prompt.SelectAccount) : ask.WithAccount(known);
        if (account is { Tenant.Length: > 0 }) ask = ask.WithTenantId(account.Tenant);
        if (claims is { Length: > 0 }) ask = ask.WithClaims(claims);
        try
        {
            return await ask.ExecuteAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new AuthenticationFailedException("The browser sign-in took too long.");
        }
        catch (MsalException failure)
        {
            throw new AuthenticationFailedException(failure.Message, failure);
        }
    }

    private static string TenantFor(TokenRequestContext request, AzureAccount account) => account.Tenant.Length > 0 ? account.Tenant : request.TenantId ?? "";

    private static async Task<IAccount?> Known(IPublicClientApplication app, AzureAccount account)
    {
        var known = await app.GetAccountsAsync();
        return account.UsesBrowser ? known.FirstOrDefault(a => a.HomeAccountId?.Identifier == account.Home) : known.FirstOrDefault();
    }

    private static AzureAccount Describe(IAccount account) => new("", "", account.Username ?? "") { Home = account.HomeAccountId.Identifier };
}

internal sealed class BrowserCredential(BrowserSignIn browser, AzureAccount account, bool mayAsk) : TokenCredential
{
    private readonly SemaphoreSlim _one = new(1);
    private bool _wasRefused;

    public override AccessToken GetToken(TokenRequestContext request, CancellationToken cancel) => GetTokenAsync(request, cancel).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext request, CancellationToken cancel)
    {
        await _one.WaitAsync(cancel);
        try
        {
            var result = await browser.Quietly(request, account, cancel);
            if (result is null)
            {
                if (!mayAsk || _wasRefused) throw new AuthenticationFailedException("This account needs a new sign-in.");
                _wasRefused = true;
                result = await browser.Ask(request, account, cancel);
                _wasRefused = false;
            }
            return new AccessToken(result.AccessToken, result.ExpiresOn);
        }
        finally
        {
            _one.Release();
        }
    }
}

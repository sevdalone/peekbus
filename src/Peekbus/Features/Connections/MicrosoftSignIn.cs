using System.Collections.Concurrent;
using Azure.Core;
using Azure.Identity;

namespace Peekbus.Features.Connections;

public sealed class MicrosoftSignIn : TokenCredential
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    private readonly Lazy<TokenCredential> _account = new(() => new ChainedTokenCredential(new AzureCliCredential(), new InteractiveBrowserCredential()));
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

using System.Net;
using System.Text;
using Azure;
using Azure.Core;
using Azure.Identity;
using Peekbus.Features.Connections;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

public class NamespaceFinderTests
{
    private static readonly AzureAccount Shop = new("s", "t", "shop");

    private sealed class Account : TokenCredential
    {
        public List<string> Scopes { get; } = [];
        public override AccessToken GetToken(TokenRequestContext request, CancellationToken cancel)
        {
            Scopes.AddRange(request.Scopes);
            return new AccessToken("pass", DateTimeOffset.MaxValue);
        }
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext request, CancellationToken cancel) => new(GetToken(request, cancel));
    }

    private sealed class Accounts(params (AzureAccount Account, TokenCredential Pass)[] known) : IAzureAccounts
    {
        public IReadOnlyList<AzureAccount> All => [.. known.Select(k => k.Account)];
        public Task<IReadOnlyList<AzureAccount>> InBrowser(CancellationToken cancel) => throw new NotSupportedException();
        public Task<IReadOnlyList<AzureAccount>> InCommandLine(CancellationToken cancel) => throw new NotSupportedException();
        public Task<AzureAccount> SignIn(AzureAccount? again, CancellationToken cancel) => throw new NotSupportedException();
        public Task SignOut(AzureAccount account) => throw new NotSupportedException();
        public IReadOnlyList<AzureAccount> Tenants { get; set; } = [];
        public IReadOnlyList<AzureAccount> KnownTenants(AzureAccount account) => Tenants;
        public void KeepTenants(AzureAccount account, IReadOnlyList<AzureAccount> tenants) => Tenants = tenants;
        public TokenCredential For(AzureAccount account, bool mayAsk)
        {
            Assert.False(mayAsk);
            return known.Single(k => k.Account == account).Pass;
        }
    }

    private sealed class Expired : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext request, CancellationToken cancel) => throw new AuthenticationFailedException("expired");
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext request, CancellationToken cancel) => throw new AuthenticationFailedException("expired");
    }

    private sealed class Azure(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Assert.Equal("management.azure.com", request.RequestUri!.Host);
            Assert.Equal("Bearer pass", request.Headers.Authorization!.ToString());
            Requests.Add(request.Content is null ? request.RequestUri.PathAndQuery : await request.Content.ReadAsStringAsync(cancel));
            var (status, body) = answers[Requests.Count - 1];
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Reads_every_page()
    {
        var azure = new Azure(
            (HttpStatusCode.OK, """{"count":1,"data":[{"id":"/x","name":"shop-dev","location":"westeurope","tier":"Standard","endpoint":"https://shop-dev.servicebus.windows.net:443/","subscription":"Shop"}],"$skipToken":"more"}"""),
            (HttpStatusCode.OK, """{"count":1,"data":[{"id":"/y","name":"shop-cn","location":"chinaeast","tier":"Premium","endpoint":"https://shop-cn.servicebus.chinacloudapi.cn:443/","subscription":null}]}"""));
        var account = new Account();
        var found = (await new NamespaceFinder(new Accounts((Shop, account)), () => azure).Find([Shop], default)).Namespaces;
        Assert.Equal([new("shop-cn", "shop-cn.servicebus.chinacloudapi.cn", "", "chinaeast", "Premium") { Account = Shop }, new("shop-dev", "shop-dev.servicebus.windows.net", "Shop", "westeurope", "Standard") { Account = Shop }], found);
        Assert.DoesNotContain("skipToken", azure.Requests[0]);
        Assert.Contains("\"$skipToken\":\"more\"", azure.Requests[1]);
        Assert.Contains("\"resultFormat\":\"objectArray\"", azure.Requests[0]);
        Assert.Equal(["https://management.azure.com/.default"], account.Scopes);
    }

    [Fact]
    public async Task A_refusal_is_reported() =>
        Assert.Equal(403, (await Assert.ThrowsAsync<RequestFailedException>(() => new NamespaceFinder(new Accounts((Shop, new Account())), () => new Azure((HttpStatusCode.Forbidden, "{}"), (HttpStatusCode.Forbidden, "{}"))).Find([Shop], default))).Status);

    [Fact]
    public async Task Every_signed_in_account_is_read_and_an_expired_one_is_named()
    {
        var (work, old, home) = (new AzureAccount("s1", "t1", "work"), new AzureAccount("s2", "t2", "old"), new AzureAccount("s3", "t3", "home"));
        var accounts = new Accounts((work, new Account()), (old, new Expired()), (home, new Account()));
        const string row = """{"data":[{"id":"/x","name":"shop-dev","endpoint":"https://shop-dev.servicebus.windows.net:443/"}]}""";
        var found = await new NamespaceFinder(accounts, () => new Azure((HttpStatusCode.OK, row))).Find(accounts.All, default);
        Assert.Equal(work, Assert.Single(found.Namespaces).Account);
        Assert.Equal([new Unread(old, true)], found.Unread);
    }

    [Fact]
    public async Task A_browser_account_is_read_in_every_tenant()
    {
        var sam = new AzureAccount("", "", "sam") { Home = "sam" };
        var (shop, warehouse) = (sam with { Tenant = "t1", TenantName = "Shop" }, sam with { Tenant = "t2", TenantName = "Warehouse" });
        var answers = new Queue<string>(["""{"value":[{"tenantId":"t1","displayName":"Shop"},{"tenantId":"t2","displayName":"Warehouse"}],"nextLink":"https://elsewhere.example/tenants"}""", """{"data":[{"id":"/x","name":"shop-dev"}]}"""]);
        var accounts = new Accounts((sam, new Account()), (shop, new Account()), (warehouse, new Expired()));
        var found = await new NamespaceFinder(accounts, () => new Azure((HttpStatusCode.OK, answers.Dequeue()))).Find([sam], default);
        Assert.Equal(shop, Assert.Single(found.Namespaces).Account);
        Assert.Equal([new Unread(warehouse, true)], found.Unread);
        Assert.Equal([shop, warehouse], accounts.Tenants);
    }

    [Fact]
    public async Task A_personal_account_is_read_in_the_tenants_it_had_at_sign_in()
    {
        var sam = new AzureAccount("", "", "sam") { Home = "sam" };
        var (shop, slow) = (sam with { Tenant = "t1", TenantName = "Shop" }, sam with { Tenant = "t2", TenantName = "Slow" });
        var answers = new Queue<(HttpStatusCode, string)[]>([[(HttpStatusCode.OK, """{"data":[{"id":"/x","name":"shop-dev"}]}""")], [(HttpStatusCode.ServiceUnavailable, "{}"), (HttpStatusCode.OK, """{"value":[{"subscriptionId":"s"}]}""")]]);
        var accounts = new Accounts((sam, new Expired()), (shop, new Account()), (slow, new Account())) { Tenants = [shop, slow] };
        var found = await new NamespaceFinder(accounts, () => new Azure(answers.Dequeue())).Find([sam], default);
        Assert.Equal(shop, Assert.Single(found.Namespaces).Account);
        Assert.Equal([new Unread(slow, false, 503)], found.Unread);
    }

    [Fact]
    public async Task A_tenant_without_subscriptions_is_empty_rather_than_broken()
    {
        var found = await new NamespaceFinder(new Accounts((Shop, new Account())), () => new Azure((HttpStatusCode.BadRequest, "{}"), (HttpStatusCode.OK, """{"value":[]}"""))).Find([Shop], default);
        Assert.Empty(found.Namespaces);
        Assert.Empty(found.Unread);
    }

    [Fact]
    public async Task Tenants_that_share_the_default_name_go_by_their_domain()
    {
        var sam = new AzureAccount("", "", "sam") { Home = "sam" };
        var accounts = new Accounts((sam, new Account()));
        await Assert.ThrowsAnyAsync<Exception>(() => new NamespaceFinder(accounts, () => new Azure((HttpStatusCode.OK, """{"value":[{"tenantId":"t1","displayName":"Default Directory","defaultDomain":"shop.example"},{"tenantId":"t2","displayName":"Warehouse","defaultDomain":"w.example"}]}"""))).Find([sam], default));
        Assert.Equal(["shop.example", "Warehouse"], accounts.Tenants.Select(t => t.TenantName));
    }

    [Fact]
    public void Signing_out_forgets_the_tenants_of_that_account_only()
    {
        var home = Directory.CreateTempSubdirectory("peekbus-tenants").FullName;
        try
        {
            var store = new TenantStore(new AppFolder(home));
            var (sam, kim) = (new AzureAccount("", "", "sam") { Home = "sam" }, new AzureAccount("", "", "kim") { Home = "kim" });
            store.Keep(sam, [sam with { Tenant = "t1", TenantName = "Shop" }]);
            store.Keep(kim, [kim with { Tenant = "t1", TenantName = "Shop" }]);
            store.Keep(sam, []);
            Assert.Empty(store.Of(sam));
            Assert.Equal("t1", Assert.Single(store.Of(kim)).Tenant);
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    [Fact]
    public void Each_tenant_and_user_is_read_once_starting_with_the_default()
    {
        var accounts = MicrosoftSignIn.Read("""
            [{"id":"a","tenantId":"t1","isDefault":false,"user":{"name":"home"}},{"id":"b","tenantId":"t2","isDefault":true,"user":{"name":"work"}},
             {"id":"c","tenantId":"t2","isDefault":false,"user":{"name":"work"}},{"id":"t3","tenantId":"t3","isDefault":false,"user":{"name":"work"}}]
            """);
        Assert.Equal([new("b", "t2", "work"), new("a", "t1", "home")], accounts);
        Assert.Empty(MicrosoftSignIn.Read("not json"));
    }
}

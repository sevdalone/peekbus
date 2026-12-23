using System.Net;
using System.Text;
using Azure;
using Azure.Core;
using Peekbus.Features.Connections;

namespace Peekbus.UnitTests;

public class NamespaceFinderTests
{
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

    private sealed class Azure(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Assert.Equal("management.azure.com", request.RequestUri!.Host);
            Assert.Equal("Bearer pass", request.Headers.Authorization!.ToString());
            Requests.Add(await request.Content!.ReadAsStringAsync(cancel));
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
        var found = await new NamespaceFinder(account, () => azure).Find(default);
        Assert.Equal([new("shop-dev", "shop-dev.servicebus.windows.net", "Shop", "westeurope", "Standard"), new("shop-cn", "shop-cn.servicebus.chinacloudapi.cn", "", "chinaeast", "Premium")], found);
        Assert.DoesNotContain("skipToken", azure.Requests[0]);
        Assert.Contains("\"$skipToken\":\"more\"", azure.Requests[1]);
        Assert.Contains("\"resultFormat\":\"objectArray\"", azure.Requests[0]);
        Assert.Equal(["https://management.azure.com/.default"], account.Scopes);
    }

    [Fact]
    public async Task A_refusal_is_reported() =>
        Assert.Equal(403, (await Assert.ThrowsAsync<RequestFailedException>(() => new NamespaceFinder(new Account(), () => new Azure((HttpStatusCode.Forbidden, "{}"))).Find(default))).Status);
}

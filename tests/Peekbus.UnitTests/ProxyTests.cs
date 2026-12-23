using System.Net;
using System.Net.Sockets;
using Peekbus.Features.Rabbit;

namespace Peekbus.UnitTests;

[CollectionDefinition(nameof(ProxyTests), DisableParallelization = true)]
[Collection(nameof(ProxyTests))]
public class ProxyTests
{
    [Fact]
    public async Task A_password_for_this_computer_never_goes_through_a_proxy()
    {
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var before = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}");
        try
        {
            await using var bus = new RabbitBus(new RabbitAddress(new Uri("http://127.0.0.1:1/"), "shop", "/"), "right");
            await Assert.ThrowsAsync<RabbitException>(() => bus.Check(TestContext.Current.CancellationToken));
            Assert.False(proxy.Pending());
        }
        finally
        {
            HttpClient.DefaultProxy = before;
        }
    }
}

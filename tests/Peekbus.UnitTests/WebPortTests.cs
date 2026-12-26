using System.Net;
using System.Net.Sockets;
using Azure.Messaging.ServiceBus;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Shell;

namespace Peekbus.UnitTests;

public sealed class WebPortTests
{
    private const string Secret = "Endpoint=sb://shop.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=c2VjcmV0";
    private const string Emulator = "Endpoint=sb://localhost;SharedAccessKeyName=Root;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

    [Fact]
    public async Task Messages_go_over_443_only_when_asked()
    {
        await using var usual = AzureBus.FromConnectionString(Secret);
        await using var web = AzureBus.FromConnectionString(Secret, true);
        await using var emulator = AzureBus.FromConnectionString(Emulator, true);
        Assert.Equal((false, true, false), (usual.UsesWebSockets, web.UsesWebSockets, emulator.UsesWebSockets));
        Assert.True(await web.ReachesMessages(default));
        Assert.True(await emulator.ReachesMessages(default));
    }

    [Fact]
    public async Task A_port_that_never_answers_counts_as_blocked()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        Assert.False(await AzureBus.IsOpen("localhost", port, TimeSpan.FromMilliseconds(300), default));
        silent.Stop();
        Assert.False(await AzureBus.IsOpen("localhost", port, TimeSpan.FromSeconds(5), default));
    }

    [Fact]
    public async Task Stopping_the_check_is_not_a_blocked_port()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        using var stopped = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AzureBus.IsOpen("localhost", ((IPEndPoint)silent.LocalEndpoint).Port, TimeSpan.FromSeconds(30), stopped.Token));
    }

    [Theory]
    [InlineData(ConnectionKind.MicrosoftSignIn, "shop.servicebus.windows.net", true), InlineData(ConnectionKind.ConnectionString, "shop.servicebus.windows.net", true)]
    [InlineData(ConnectionKind.ConnectionString, "localhost", false), InlineData(ConnectionKind.RabbitMq, "https://rabbit.servicebus.windows.net", false), InlineData(ConnectionKind.Sample, "sample data", false)]
    public void Only_azure_has_the_choice(ConnectionKind kind, string host, bool may) => Assert.Equal(may, new Connection("a", "a", kind, host).MayUseWebSockets);

    [Fact]
    public void A_blocked_network_points_to_the_setting() =>
        Assert.Contains("tick Port 443", Friendly.Explain(new ServiceBusException("gone", ServiceBusFailureReason.ServiceCommunicationProblem)));
}

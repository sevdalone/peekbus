using Peekbus.Features.Connections;
using Peekbus.Features.Docker;
using Peekbus.Features.Projects;
using Peekbus.Features.Terminal;

namespace Peekbus.UnitTests;

public class StartTests
{
    private static readonly Connection Shop = new("1", "shop-test", ConnectionKind.ConnectionString, "shop-test.servicebus.windows.net");

    [Fact]
    public void Terminal_words_choose_a_window_a_connection_or_a_folder()
    {
        var here = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        Assert.Equal(OpenRequest.Window, OpenRequest.Read([], here, []).Request);
        Assert.Equal("shop-test", OpenRequest.Read(["SHOP-test"], here, [Shop]).Request!.Name);
        Assert.Equal(here, Path.TrimEndingDirectorySeparator(OpenRequest.Read(["."], here, [Shop]).Request!.Folder));
        Assert.Contains("You have: shop-test.", OpenRequest.Read(["shop"], here, [Shop]).Problem);
        Assert.Contains("There is no folder", OpenRequest.Read(["./nowhere-at-all"], here, []).Problem);
    }

    [Theory]
    [InlineData("Endpoint=sb://shop.example/;SharedAccessKeyName=a;SharedAccessKey=topsecret"), InlineData("amqp://shop:topsecret@localhost"), InlineData("sharedaccesskey=topsecret")]
    public void Terminal_refuses_secrets_without_repeating_them(string word)
    {
        var (request, problem) = OpenRequest.Read([word], "/", [Shop]);
        Assert.Null(request);
        Assert.Contains("history", problem);
        Assert.DoesNotContain("topsecret", problem);
    }

    [Fact]
    public async Task A_second_start_reaches_the_open_window()
    {
        var home = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.False(OpenWindow.HandOver(home, OpenRequest.Window));
        using var closing = new CancellationTokenSource();
        var asked = new List<OpenRequest>();
        var listening = Task.Run(() => OpenWindow.Listen(home, asked.Add, closing.Token), TestContext.Current.CancellationToken);
        OpenRequest[] wanted = [new("shop-test ö", ""), new("", "/some/folder")];
        foreach (var request in wanted)
        {
            var isTaken = false;
            for (var i = 0; i < 50 && !isTaken; i++)
            {
                isTaken = await Task.Run(() => OpenWindow.HandOver(home, request), TestContext.Current.CancellationToken);
                if (!isTaken) await Task.Delay(20, TestContext.Current.CancellationToken);
            }
            Assert.True(isTaken);
        }
        await closing.CancelAsync();
        await listening;
        Assert.Equal(wanted, asked);
        Assert.False(OpenWindow.HandOver(home, OpenRequest.Window));
    }

    [Fact]
    public void Docker_asks_only_about_brokers() => Assert.Equal(["a", "b", "d"], Containers.Brokers(
        "a\trabbitmq:4-management\t0.0.0.0:15672->15672/tcp\nb\tmcr.microsoft.com/azure-messaging/servicebus-emulator:latest\t0.0.0.0:5672->5672/tcp\nc\tpostgres:17\t0.0.0.0:5432->5432/tcp\nd\tshop/broker\t15672/tcp\n"));

    [Fact]
    public void Docker_containers_become_connections()
    {
        var answer = Containers.Read("""
            [
              {"Name":"/shop-rabbitmq","Config":{"Image":"rabbitmq:4-management","Env":["PATH=/bin","RABBITMQ_DEFAULT_USER=shop","RABBITMQ_DEFAULT_PASS=a=b"]},"NetworkSettings":{"Ports":{"15672/tcp":[{"HostIp":"0.0.0.0","HostPort":"15673"},{"HostIp":"::","HostPort":"15673"}],"5672/tcp":[{"HostIp":"","HostPort":"5673"}],"4369/tcp":null}}},
              {"Name":"/plain-rabbit","Config":{"Image":"rabbitmq:4","Env":null},"NetworkSettings":{"Ports":{"5672/tcp":[{"HostIp":"0.0.0.0","HostPort":"5674"}]}}},
              {"Name":"/file-rabbit","Config":{"Image":"rabbitmq:4-management","Env":["RABBITMQ_DEFAULT_PASS_FILE=/run/secrets/x"]},"NetworkSettings":{"Ports":{"15672/tcp":[{"HostIp":"127.0.0.1","HostPort":"15672"}]}}},
              {"Name":"/shop-emulator","Config":{"Image":"mcr.microsoft.com/azure-messaging/servicebus-emulator:latest","Env":[]},"NetworkSettings":{"Ports":{"5672/tcp":[{"HostIp":"0.0.0.0","HostPort":"5672"}],"5300/tcp":[{"HostIp":"0.0.0.0","HostPort":"5300"}]}}}
            ]
            """);
        Assert.Equal(["file-rabbit", "shop-emulator", "shop-rabbitmq"], answer.Findings.Select(f => f.Name));
        Assert.Contains("plain-rabbit", answer.Note);
        var shop = answer.Findings[2];
        Assert.Equal(("http://localhost:15673", "amqp://localhost:5673", "shop", "a=b", "/", true), (shop.Address, shop.Messages, shop.User, shop.Secret, shop.VirtualHost, shop.IsReady));
        Assert.Equal("shop-rabbitmq, RabbitMQ, user shop, at localhost:15673", shop.Spoken);
        Assert.False(answer.Findings[0].IsReady);
        Assert.Equal((FindingKind.ServiceBusString, true), (answer.Findings[1].Kind, answer.Findings[1].IsReady));
        Assert.All(answer.Findings, f => Assert.DoesNotContain("a=b", f.ToString()));
    }
}

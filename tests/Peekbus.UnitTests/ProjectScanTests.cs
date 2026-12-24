using Peekbus.Features.Projects;

namespace Peekbus.UnitTests;

public sealed class ProjectScanTests : IDisposable
{
    private const string Shop = "Endpoint=sb://shop-dev.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=c2hvcC1rZXk=";
    private readonly string _root = Directory.CreateTempSubdirectory("peekbus-project").FullName;

    private void Put(string name, string text)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private ScanResult Scan() => ProjectScan.Read(_root, default);

    [Theory]
    [InlineData("appsettings.json", "{\"Bus\":\"" + Shop + "\"}")]
    [InlineData("local.settings.json", "{\"Bus\":\"" + Shop + ";EntityPath=orders\"}")]
    [InlineData(".env.local", "BUS=\"" + Shop + "\"\r\nOTHER=1")]
    [InlineData("web.config", "<add name=\"Bus\" connectionString=\"" + Shop + "\" />")]
    [InlineData("values.yaml", "bus: '" + Shop + ";'")]
    [InlineData("escaped.json", "{\"Bus\":\"Endpoint=sb://shop-dev.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey\\u003Dc2hvcC1rZXk=\"}")]
    public void FindsAConnectionStringInEveryKindOfFile(string name, string text)
    {
        Put(name, text);
        var found = Assert.Single(Scan().Findings);
        Assert.Equal((FindingKind.ServiceBusString, "shop-dev", Shop, name), (found.Kind, found.Name, found.Secret, found.Place));
    }

    [Theory]
    [InlineData("Endpoint=sb://shop-dev.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=<your key>")]
    [InlineData("fullyQualifiedNamespace: shop-dev.servicebus.windows.net")]
    public void OffersToSignInWhenThereIsNoUsableKey(string text)
    {
        Put("a.yml", text);
        var found = Assert.Single(Scan().Findings);
        Assert.Equal((FindingKind.ServiceBusName, "shop-dev.servicebus.windows.net", ""), (found.Kind, found.Host, found.Secret));
    }

    [Theory]
    [InlineData("a.env", "R=amqp://sam:p%40ss@rabbit.shop.example/orders", "rabbit.shop.example", "sam", "p@ss", "orders", 5672, false)]
    [InlineData("a.env", "R=amqps://sam:pass@rabbit.shop.example:5700", "rabbit.shop.example", "sam", "pass", "/", 5700, true)]
    [InlineData("a.env", "R=amqp://${USER}:${PASS}@rabbit", "rabbit", "", "", "/", 5672, false)]
    [InlineData("a.json", "{ // shop\n \"RabbitMq\": { \"HostName\": \"rabbit\", \"Port\": \"5671\", \"UserName\": \"sam\", \"Password\": \"a${b}\", \"VirtualHost\": \"orders\", }, }", "rabbit", "sam", "", "orders", 5671, true)]
    [InlineData("a.json", """{ "MassTransit": { "Rabbit": { "Host": "rabbitmq://rabbit/orders", "UserName": "sam", "Password": "pass" } } }""", "rabbit", "sam", "pass", "orders", 5672, false)]
    public void ReadsRabbitAddresses(string file, string text, string host, string user, string password, string virtualHost, int port, bool isEncrypted)
    {
        Put(file, text);
        var found = Assert.Single(Scan().Findings);
        Assert.Equal((FindingKind.Rabbit, host, user, password, virtualHost, port, isEncrypted), (found.Kind, found.Host, found.User, found.Secret, found.VirtualHost, found.Port, found.IsEncrypted));
    }

    [Fact]
    public void ListsOneAddressOnceWithEveryFile()
    {
        Put("src/Api/appsettings.json", Shop);
        Put("src/Worker/appsettings.json", Shop);
        Put("src/Worker/deploy.yaml", "host: shop-dev.servicebus.windows.net");
        var found = Assert.Single(Scan().Findings);
        Assert.Equal("src/Api/appsettings.json and 1 more file", found.Place);
    }

    [Fact]
    public void SkipsBuildOutputPackagesCodeAndLinks()
    {
        foreach (var folder in new[] { "bin", "obj", "node_modules", ".git" }) Put($"{folder}/a.json", Shop);
        Put("Program.cs", Shop);
        Put("big.json", Shop + new string(' ', 2 << 20));
        var outside = Directory.CreateTempSubdirectory("peekbus-outside").FullName;
        File.WriteAllText(Path.Combine(outside, "a.json"), Shop);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "link"), outside);
            File.CreateSymbolicLink(Path.Combine(_root, "link.json"), Path.Combine(outside, "a.json"));
        }
        var result = Scan();
        Directory.Delete(outside, true);
        Assert.Empty(result.Findings);
        Assert.Equal(0, result.Files);
    }

    [Theory]
    [InlineData("EventHub: Endpoint=sb://shop-dev.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=c2hvcC1rZXk=")]
    [InlineData("host: your-namespace.servicebus.windows.net")]
    [InlineData("host: ${NAME}.servicebus.windows.net")]
    [InlineData("amqp://{host}")]
    public void LeavesOutExamplesAndOtherServices(string text) => Assert.Empty(ProjectScan.In(text, false));

    [Fact]
    public void NeverShowsThePasswordAsText()
    {
        Put("a.env", $"A={Shop}\nB=amqp://sam:hunter2@rabbit");
        foreach (var found in Scan().Findings)
        {
            var shown = $"{found} {found.Name} {found.Way} {found.Place} {found.AllFiles}";
            Assert.DoesNotContain("hunter2", shown);
            Assert.DoesNotContain("c2hvcC1rZXk=", shown);
        }
    }

    public void Dispose() => Directory.Delete(_root, true);
}

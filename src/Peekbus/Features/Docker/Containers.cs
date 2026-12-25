using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Peekbus.Features.Projects;
using Peekbus.Platform;

namespace Peekbus.Features.Docker;

public enum DockerState { Running, Stopped, Missing }

public sealed record DockerAnswer(DockerState State, IReadOnlyList<Finding> Findings, string Note);

public interface IContainers
{
    Task<DockerAnswer> Find(CancellationToken cancel);
}

internal sealed record Container(string Name, ContainerConfig Config, ContainerNetwork NetworkSettings);
internal sealed record ContainerConfig(string Image, List<string>? Env);
internal sealed record ContainerNetwork(Dictionary<string, List<PublishedPort>?>? Ports);
internal sealed record PublishedPort(string? HostIp, string HostPort);

[JsonSerializable(typeof(List<Container>))]
internal sealed partial class ContainerJson : JsonSerializerContext;

public sealed class Containers : IContainers
{
    private const string Tool = "docker";
    private const string ListFormat = "{{.ID}}\t{{.Image}}\t{{.Ports}}";
    private const string RabbitImage = "rabbitmq";
    private const string EmulatorImage = "servicebus-emulator";
    private const string Management = "15672/tcp";
    private const string SecureManagement = "15671/tcp";
    private const string Amqp = "5672/tcp";
    private const string EmulatorAdmin = "5300/tcp";
    private const string EmulatorAdminPort = "5300";
    private const string AmqpPort = "5672";
    private const string Usual = "guest";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    public async Task<DockerAnswer> Find(CancellationToken cancel)
    {
        var (state, list) = await Ask(["ps", "--no-trunc", "--format", ListFormat], cancel);
        if (state != DockerState.Running) return new DockerAnswer(state, [], "");
        var brokers = Brokers(list);
        if (brokers.Count == 0) return new DockerAnswer(state, [], "");
        var (_, details) = await Ask(["inspect", "--type", "container", .. brokers], cancel);
        return Read(details);
    }

    internal static IReadOnlyList<string> Brokers(string list) =>
        [.. list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.Split('\t'))
            .Where(p => p.Length > 1 && (IsRabbit(p[1]) || IsEmulator(p[1]) || p.Length > 2 && p[2].Contains(Management, StringComparison.Ordinal))).Select(p => p[0])];

    private static bool IsRabbit(string image) => image.Contains(RabbitImage, StringComparison.OrdinalIgnoreCase);
    private static bool IsEmulator(string image) => image.Contains(EmulatorImage, StringComparison.OrdinalIgnoreCase);

    internal static DockerAnswer Read(string details)
    {
        List<Container> containers;
        try
        {
            containers = JsonSerializer.Deserialize(details, ContainerJson.Default.ListContainer) ?? [];
        }
        catch (JsonException)
        {
            return new DockerAnswer(DockerState.Running, [], "");
        }
        var found = new List<Finding>();
        var notes = new List<string>();
        foreach (var container in containers.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            var name = container.Name.TrimStart('/');
            if (IsEmulator(container.Config.Image)) ReadEmulator(name, container);
            else ReadRabbit(name, container);
        }
        return new DockerAnswer(DockerState.Running, found, string.Join(" ", notes));

        void ReadEmulator(string name, Container container)
        {
            if (Port(container, Amqp) is not { } line || Port(container, EmulatorAdmin) is not { Port: EmulatorAdminPort })
            {
                notes.Add($"{name} doesn’t publish ports {AmqpPort} and {EmulatorAdminPort}, so Peekbus can’t reach it.");
                return;
            }
            var place = line.Port == AmqpPort ? line.Host : $"{line.Host}:{line.Port}";
            found.Add(new Finding(FindingKind.ServiceBusString, line.Host, $"Endpoint=sb://{place};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey={Bus.AzureBus.EmulatorKey};UseDevelopmentEmulator=true;")
                { Label = name, Broker = "Service Bus emulator", Files = [$"{line.Host}:{line.Port}"] });
        }

        void ReadRabbit(string name, Container container)
        {
            var isSecure = Port(container, Management) is null;
            if ((Port(container, Management) ?? Port(container, SecureManagement)) is not { } site)
            {
                notes.Add($"{name} doesn’t publish its management port, 15672, so Peekbus can’t reach it.");
                return;
            }
            var line = Port(container, Amqp);
            found.Add(new Finding(FindingKind.Rabbit, site.Host, Value(container, "RABBITMQ_DEFAULT_PASS") ?? (Value(container, "RABBITMQ_DEFAULT_PASS_FILE") is null ? Usual : ""))
            {
                Label = name, Address = $"{(isSecure ? "https" : "http")}://{site.Host}:{site.Port}", User = Value(container, "RABBITMQ_DEFAULT_USER") ?? Usual,
                VirtualHost = Value(container, "RABBITMQ_DEFAULT_VHOST") ?? "/", Messages = isSecure || line is null or { Port: AmqpPort } ? "" : $"amqp://{line.Value.Host}:{line.Value.Port}",
                Files = [$"{site.Host}:{site.Port}"],
            });
        }
    }

    private static string? Value(Container container, string name) =>
        container.Config.Env?.Find(e => e.StartsWith($"{name}=", StringComparison.Ordinal)) is { } line && line.Length > name.Length + 1 ? line[(name.Length + 1)..] : null;

    private static (string Host, string Port)? Port(Container container, string inside)
    {
        if (container.NetworkSettings.Ports?.GetValueOrDefault(inside) is not { Count: > 0 } published) return null;
        var first = published.Find(p => p.HostIp?.Contains(':') != true) ?? published[0];
        var host = first.HostIp is null or "" or "0.0.0.0" or "::" or "127.0.0.1" or "::1" ? "localhost" : first.HostIp.Contains(':') ? $"[{first.HostIp}]" : first.HostIp;
        return (host, first.HostPort);
    }

    private static async Task<(DockerState State, string Text)> Ask(string[] words, CancellationToken cancel)
    {
        if (CommandLineTool.Find(Tool) is not { } tool) return (DockerState.Missing, "");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Wait);
        var start = new ProcessStartInfo(tool, words) { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        try
        {
            using var process = Process.Start(start)!;
            try
            {
                _ = process.StandardError.ReadToEndAsync(limit.Token);
                var text = await process.StandardOutput.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                return (process.ExitCode == 0 || text.Length > 2 ? DockerState.Running : DockerState.Stopped, text);
            }
            catch (OperationCanceledException)
            {
                process.Kill(true);
                cancel.ThrowIfCancellationRequested();
                return (DockerState.Stopped, "");
            }
        }
        catch (Win32Exception)
        {
            return (DockerState.Missing, "");
        }
    }
}

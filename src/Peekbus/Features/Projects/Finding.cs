namespace Peekbus.Features.Projects;

public enum FindingKind { ServiceBusString, ServiceBusName, Rabbit }

public sealed record Finding(FindingKind Kind, string Host, string Secret)
{
    public string User { get; init; } = "";
    public string VirtualHost { get; init; } = "";
    public int Port { get; init; }
    public bool IsEncrypted { get; init; }
    public bool IsSaved { get; init; }
    public IReadOnlyList<string> Files { get; init; } = [];

    public string Address { get; init; } = "";
    public string Messages { get; init; } = "";
    public bool IsReady => Kind == FindingKind.ServiceBusString || Address.Length > 0 && Secret.Length > 0;
    public bool IsContainer => Label.Length > 0;
    public string Label { get; init; } = "";
    public string Broker { get; init; } = "";
    public string Name => Label.Length > 0 ? Label : Kind != FindingKind.Rabbit ? Host.Split('.')[0] : VirtualHost is "" or "/" ? Host : $"{Host} {VirtualHost}";
    public string Way => Broker.Length > 0 ? Broker : Kind switch
    {
        FindingKind.ServiceBusString => "Connection string",
        FindingKind.ServiceBusName => "Microsoft account",
        _ => User.Length > 0 ? $"RabbitMQ, user {User}" : "RabbitMQ",
    };
    public string Place => Files.Count switch { 0 => "", 1 => Files[0], 2 => $"{Files[0]} and 1 more file", _ => $"{Files[0]} and {Files.Count - 1} more files" };
    public string AllFiles => string.Join('\n', Files);
    public string Spoken => $"{Name}, {Way}, {(IsContainer ? "at" : "in")} {Place}{(IsSaved ? ", already saved" : "")}";

    public override string ToString() => Spoken;
}

public sealed record ScanResult(IReadOnlyList<Finding> Findings, int Files, bool IsPartial);

using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Messaging.ServiceBus;
using Peekbus.Features.Bus;
using Peekbus.Features.Compose;
using Peekbus.Features.Messages;
using Peekbus.Features.Rabbit;
using Peekbus.Features.Removed;
using Peekbus.Platform;

namespace Peekbus.Features.Connections;

public enum ConnectionKind { ConnectionString, MicrosoftSignIn, Sample, RabbitMq }

public sealed record Connection(string Id, string Name, ConnectionKind Kind, string Host)
{
    public static Connection Sample { get; } = new("sample", "Sample shop", ConnectionKind.Sample, "sample data") { AiMayRead = true };

    public bool AiMayRead { get; init; }
    public bool IsKeptReadOnly { get; init; }
    public bool IsProduction { get; init; }
    public string Subscription { get; init; } = "";
    public string Tenant { get; init; } = "";
    public string Home { get; init; } = "";
    public string User { get; init; } = "";
    public string VirtualHost { get; init; } = "";
    public string Messages { get; init; } = "";
    public bool UsesWebSockets { get; init; }
    public bool MayUseWebSockets => Kind is (ConnectionKind.ConnectionString or ConnectionKind.MicrosoftSignIn) && AzureBus.IsInAzure(Host);
    public bool IsRabbit => Kind == ConnectionKind.RabbitMq;
    public bool HasSecret => Kind is ConnectionKind.ConnectionString or ConnectionKind.RabbitMq;
    public AzureAccount Account => new(Subscription, Tenant, "") { Home = Home };
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(List<Connection>))]
[JsonSerializable(typeof(List<BusEntity>))]
[JsonSerializable(typeof(List<ScheduledRun>))]
[JsonSerializable(typeof(Dictionary<string, QueueView>))]
[JsonSerializable(typeof(List<SavedSearch>))]
internal sealed partial class StoreJson : JsonSerializerContext;

public sealed record Candidate(Connection Connection, string Secret);

public sealed class ConnectionStore(AppFolder folder, ISecretStore secrets, Func<Candidate, IBus> connect, TimeProvider? clock = null)
{
    private const string FileName = "connections.json";
    private readonly Lock _caching = new();
    private readonly HashSet<string> _forgotten = [];

    public List<Connection> Load() => Saved(folder);

    public static List<Connection> Saved(AppFolder folder) => [.. (folder.Read(FileName, StoreJson.Default.ListConnection) ?? []).Where(c => IsId(c?.Id))];

    private static bool IsId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower);

    public Candidate FromConnectionString(string connectionString)
    {
        var parsed = ServiceBusConnectionStringProperties.Parse(AzureBus.RefuseInClear(connectionString));
        var host = parsed.FullyQualifiedNamespace;
        return new Candidate(new Connection(IdFor(host, ConnectionKind.ConnectionString), host.Split('.')[0], ConnectionKind.ConnectionString, host), connectionString);
    }

    public Candidate FromMicrosoftSignIn(string host, AzureAccount? account = null)
    {
        var full = host.Contains('.') ? host : $"{host}.servicebus.windows.net";
        AzureBus.RefuseOtherHost(full);
        return new Candidate(new Connection(IdFor(full, ConnectionKind.MicrosoftSignIn), full.Split('.')[0], ConnectionKind.MicrosoftSignIn, full) { Subscription = account?.Subscription ?? "", Tenant = account?.Tenant ?? "", Home = account?.Home ?? "" }, "");
    }

    public Candidate FromRabbit(string address, string user, string password, string virtualHost, string messages = "")
    {
        var place = RabbitAddress.Parse(address, user, virtualHost);
        var line = AmqpPlace.Parse(messages, place.Management.Scheme == Uri.UriSchemeHttps)?.ToString() ?? "";
        var host = place.Management.ToString();
        return new Candidate(new Connection(IdFor(host, ConnectionKind.RabbitMq, place.VirtualHost), place.Name, ConnectionKind.RabbitMq, host) { User = place.User, VirtualHost = place.VirtualHost, Messages = line }, password);
    }

    private string IdFor(string host, ConnectionKind kind, string virtualHost = "") =>
        Load().Find(c => c.Kind == kind && c.VirtualHost == virtualHost && c.Host.Equals(host, StringComparison.OrdinalIgnoreCase))?.Id ?? Guid.NewGuid().ToString("N");

    public void Keep(Candidate candidate)
    {
        if (candidate.Connection.HasSecret) secrets.Save(candidate.Connection.Id, candidate.Secret);
        var others = Load();
        var before = others.Find(c => c.Id == candidate.Connection.Id) ?? candidate.Connection;
        Save([.. others.Where(c => c.Id != candidate.Connection.Id), candidate.Connection with { IsKeptReadOnly = before.IsKeptReadOnly, IsProduction = before.IsProduction, UsesWebSockets = candidate.Connection.UsesWebSockets || before.UsesWebSockets }]);
    }

    public void Remove(Connection connection)
    {
        if (connection.HasSecret) secrets.Delete(connection.Id);
        lock (_caching)
        {
            _forgotten.Add(connection.Id);
            folder.Delete(CacheName(connection));
        }
        folder.Delete(ScheduledName(connection));
        folder.Delete(ViewsName(connection));
        folder.Delete(SearchesName(connection));
        CopiesOf(connection).DeleteAll();
        Save([.. Load().Where(c => c.Id != connection.Id)]);
    }

    public IReadOnlyList<Connection> ReadableByAi() => [.. Load().Where(c => c.AiMayRead), Connection.Sample];

    public void Change(string id, Func<Connection, Connection> change) => Save([.. Load().Select(c => c.Id == id ? change(c) : c)]);

    public bool IsKeptReadOnly(Connection connection) => (Load().Find(c => c.Id == connection.Id) ?? connection).IsKeptReadOnly;

    public IBus Open(Connection connection) => Open(new Candidate(connection, connection.HasSecret ? secrets.Read(connection.Id) : ""));

    public IBus Open(Candidate candidate) => connect(candidate);

    public static Func<Candidate, IBus> Using(IAzureAccounts accounts) => candidate => candidate.Connection.Kind switch
    {
        ConnectionKind.Sample => new SampleBus(TimeProvider.System),
        ConnectionKind.RabbitMq => new RabbitBus(new RabbitAddress(new Uri(candidate.Connection.Host), candidate.Connection.User, candidate.Connection.VirtualHost) { Messages = candidate.Connection.Messages }, candidate.Secret),
        ConnectionKind.ConnectionString => AzureBus.FromConnectionString(candidate.Secret, candidate.Connection.UsesWebSockets),
        _ => AzureBus.FromCredential(candidate.Connection.Host, accounts.For(candidate.Connection.Account), candidate.Connection.UsesWebSockets),
    };

    public List<BusEntity> CachedEntities(Connection connection) => folder.Read(CacheName(connection), StoreJson.Default.ListBusEntity) ?? [];

    public Task Cache(Connection connection, IReadOnlyList<BusEntity> entities) => !IsKept(connection) ? Task.CompletedTask : Task.Run(() =>
    {
        lock (_caching)
            if (!_forgotten.Contains(connection.Id)) folder.Write(CacheName(connection), [.. entities], StoreJson.Default.ListBusEntity);
    });

    public List<ScheduledRun> Scheduled(Connection connection) => folder.Read(ScheduledName(connection), StoreJson.Default.ListScheduledRun) ?? [];

    public void KeepScheduled(Connection connection, List<ScheduledRun> runs)
    {
        if (IsKept(connection)) folder.Write(ScheduledName(connection), runs, StoreJson.Default.ListScheduledRun);
    }

    public Dictionary<string, QueueView> Views(Connection connection) =>
        (folder.Read(ViewsName(connection), StoreJson.Default.DictionaryStringQueueView) ?? [])
            .Where(v => v.Value is { Group.IsKnown: true, Columns.Count: <= RowFields.Most } view && view.Columns.All(c => c is { IsKnown: true, IsError: false })).ToDictionary();

    public void KeepViews(Connection connection, Dictionary<string, QueueView> views)
    {
        if (!IsKept(connection)) return;
        try
        {
            folder.Write(ViewsName(connection), views, StoreJson.Default.DictionaryStringQueueView);
        }
        catch (Exception full) when (full is IOException or UnauthorizedAccessException)
        {
        }
    }

    public List<SavedSearch> Searches(Connection connection) =>
        [.. (folder.Read(SearchesName(connection), StoreJson.Default.ListSavedSearch) ?? []).Where(s => s is { IsUsable: true }).Distinct().Take(SavedSearches.Most)];

    public bool KeepSearches(Connection connection, List<SavedSearch> searches)
    {
        if (!IsKept(connection)) return true;
        try
        {
            folder.Write(SearchesName(connection), searches, StoreJson.Default.ListSavedSearch);
            return true;
        }
        catch (Exception full) when (full is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public Copies CopiesOf(Connection connection) => new(folder, secrets, clock ?? TimeProvider.System, connection.Id);

    public void DeleteOldCopies() =>
        Copies.DeleteOld(folder, folder.Read(FileName, StoreJson.Default.ListConnection)?.Append(Connection.Sample).Select(c => c.Id), (clock ?? TimeProvider.System).GetUtcNow());

    public void DeleteLeftovers()
    {
        DeleteOldCopies();
        if (folder.Read(FileName, StoreJson.Default.ListConnection) is not { } kept) return;
        foreach (var name in folder.Find("entities-*.json").Except(kept.Append(Connection.Sample).Select(CacheName))) folder.Delete(name);
    }

    private bool IsKept(Connection connection) => connection.Kind == ConnectionKind.Sample || Load().Exists(c => c.Id == connection.Id);

    private void Save(List<Connection> connections) => folder.Write(FileName, connections, StoreJson.Default.ListConnection);
    private static string ScheduledName(Connection connection) => $"scheduled-{connection.Id}.json";
    private static string ViewsName(Connection connection) => $"views-{connection.Id}.json";
    private static string SearchesName(Connection connection) => $"searches-{connection.Id}.json";
    private static string CacheName(Connection connection) => $"entities-{connection.Id}.json";
}

using System.Text.Json;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Rabbit;

internal static class RabbitSettings
{
    private const string BuiltIn = "amq.";

    private static readonly Dictionary<string, string> Names = new()
    {
        ["message-ttl"] = "Messages expire after", ["expires"] = "Deleted when unused for", ["dead-letter-exchange"] = "Dead letters go to", ["dead-letter-routing-key"] = "Dead letter routing key",
        ["delivery-limit"] = "Tries before dead letter", ["max-length"] = "Most messages", ["max-length-bytes"] = "Largest size in bytes", ["overflow"] = "When full", ["single-active-consumer"] = "One app at a time",
        ["max-priority"] = "Priorities", ["alternate-exchange"] = "Unmatched messages go to", ["max-age"] = "Messages expire after",
    };

    public static IReadOnlyList<Described> Of(IReadOnlyList<RabbitQueue> queues, IReadOnlyList<RabbitExchange> exchanges, IReadOnlyList<RabbitBinding> bindings) =>
    [
        .. queues.Select(q => new Described("Queue", "inbox", q.Name, Of(q))),
        .. exchanges.Where(e => e.Name.Length > 0 && !e.Name.StartsWith(BuiltIn, StringComparison.Ordinal)).Select(e => new Described("Exchange", "waypoints", e.Name, Of(e))),
        .. bindings.Where(b => b.Source.Length > 0).Select(b => new Described($"Binding, {Route(b)}", "git-branch", $"{b.Source} to {b.Destination}", [])),
    ];

    public static IReadOnlyList<Setting> Of(RabbitQueue queue) => [new("Type", queue.Type ?? Text(queue.Arguments, "x-queue-type") ?? "classic"), .. Kept(queue.Durable, queue.AutoDelete), .. Values(queue.Arguments, queue.EffectivePolicyDefinition)];

    public static IReadOnlyList<Setting> Of(RabbitExchange exchange) => [new("Type", exchange.Type), new("Internal", YesNo(exchange.Internal)), .. Kept(exchange.Durable, exchange.AutoDelete), .. Values(exchange.Arguments, default)];

    public static IReadOnlyList<Setting> Bindings(IReadOnlyList<RabbitBinding> bindings, bool fromExchange) =>
        [.. bindings.Where(b => b.Source.Length > 0).Select(b => new Setting(fromExchange ? $"To {b.Destination}" : $"From {b.Source}", Route(b))).OrderBy(b => b.Name, StringComparer.Ordinal).ThenBy(b => b.Value, StringComparer.Ordinal)];

    private static IEnumerable<Setting> Kept(bool? isDurable, bool? autoDelete)
    {
        if (isDurable is { } durable) yield return new Setting("Survives a restart", YesNo(durable));
        if (autoDelete is { } deletes) yield return new Setting("Deleted after the last use", YesNo(deletes));
    }

    private static IEnumerable<Setting> Values(Dictionary<string, JsonElement>? arguments, JsonElement policy)
    {
        var all = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        if (policy.ValueKind == JsonValueKind.Object) foreach (var part in policy.EnumerateObject()) all[part.Name] = part.Value;
        foreach (var (name, value) in arguments ?? []) if (name != "x-queue-type") all[name.StartsWith("x-", StringComparison.Ordinal) ? name[2..] : name] = value;
        return all.Select(a => new Setting(Names.GetValueOrDefault(a.Key, a.Key), Spell(a.Key, a.Value))).DistinctBy(s => s.Name);
    }

    private static string Spell(string name, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when name is "message-ttl" or "expires" && value.TryGetInt64(out var time) && time < 3_153_600_000_000 => AzureSettings.Spell(TimeSpan.FromMilliseconds(time)),
        JsonValueKind.True => "Yes",
        JsonValueKind.False => "No",
        JsonValueKind.String when value.GetString() is { Length: 0 } => name == "dead-letter-exchange" ? "The default exchange" : "Empty",
        _ => value.ToString(),
    };

    private static string Route(RabbitBinding binding)
    {
        var key = binding.RoutingKey.Length > 0 ? binding.RoutingKey : "no routing key";
        var arguments = string.Join(", ", (binding.Arguments ?? []).OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key} = {a.Value}"));
        return arguments.Length == 0 ? key : $"{key}, {arguments}";
    }

    private static string? Text(Dictionary<string, JsonElement>? values, string name) => values?.TryGetValue(name, out var value) == true && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string YesNo(bool value) => value ? "Yes" : "No";
}

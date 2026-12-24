using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Rabbit;

internal static class RabbitTopology
{
    private const string BuiltIn = "amq.";
    private const string MassTransitErrors = "_error";
    private const long DefaultDeliveryLimit = 20;
    private static readonly Version DeliveryLimitByDefault = new(4, 0);
    private static readonly Version ReadingIsFree = new(4, 3);
    private static readonly TimeSpan PatternPatience = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan AllPatternsPatience = TimeSpan.FromMilliseconds(500);

    public static IReadOnlyList<BusEntity> Build(IReadOnlyList<RabbitQueue> queues, IReadOnlyList<RabbitExchange> exchanges, IReadOnlyList<RabbitBinding> bindings, IReadOnlyList<RabbitPolicy> policies, Version version)
    {
        var ordered = policies.OrderByDescending(p => p.Priority).Select(p => (Policy: p, Pattern: Compile(p.Pattern))).Where(p => p.Pattern is not null).ToList();
        var named = bindings.Where(b => b.Source.Length > 0).ToList();
        var types = exchanges.DistinctBy(e => e.Name).ToDictionary(e => e.Name, e => e.Type);
        var started = Stopwatch.GetTimestamp();
        var dead = new HashSet<string>();
        var facts = new List<(RabbitQueue Queue, string Type, string DeadTo, Dictionary<string, JsonElement>? Policy)>();
        foreach (var queue in queues)
        {
            var type = queue.Type ?? Text(queue.Arguments, "x-queue-type") ?? "classic";
            var policy = ordered.FirstOrDefault(p => Stopwatch.GetElapsedTime(started) < AllPatternsPatience && Covers(p.Policy.ApplyTo, type) && Matches(p.Pattern!, queue.Name)).Policy?.Definition;
            var exchange = Text(queue.Arguments, "x-dead-letter-exchange") ?? Text(policy, "dead-letter-exchange");
            var key = Text(queue.Arguments, "x-dead-letter-routing-key") ?? Text(policy, "dead-letter-routing-key");
            foreach (var place in exchange switch
                     {
                         null => [],
                         "" => key is null ? [] : [key],
                         _ => named.Where(b => b.Source == exchange && b.DestinationType == "queue" && (key is null || types.GetValueOrDefault(exchange) != "direct" || b.RoutingKey == key)).Select(b => b.Destination),
                     }) dead.Add(place);
            facts.Add((queue, type, exchange is "" ? key ?? "" : exchange ?? "", policy));
        }

        var entities = new List<BusEntity>(queues.Count + exchanges.Count + named.Count);
        foreach (var (queue, type, deadTo, policy) in facts)
        {
            var limit = Limit(queue, policy, version);
            entities.Add(Counted(new BusEntity(EntityKind.Queue, queue.Name)
            {
                Broker = Broker.RabbitMq,
                QueueType = type,
                DeadLettersTo = deadTo,
                IsDeadLetterQueue = dead.Contains(queue.Name) || queue.Name.EndsWith(MassTransitErrors, StringComparison.OrdinalIgnoreCase),
                DeliveryLimit = type == "quorum" ? limit ?? 0 : 0,
                ReadCost = type == "stream" ? ReadCost.Unreadable : type == "quorum" && version < ReadingIsFree && limit is not null ? ReadCost.UsesDelivery : ReadCost.MarksRedelivered,
            }, queue.MessagesReady ?? 0));
        }
        var sources = named.Select(b => b.Source).ToHashSet();
        entities.AddRange(exchanges.Where(e => e.Name.Length > 0 && (!e.Name.StartsWith(BuiltIn, StringComparison.Ordinal) || sources.Contains(e.Name)))
            .Select(e => new BusEntity(EntityKind.Topic, e.Name) { Broker = Broker.RabbitMq, QueueType = e.Type, TakesNoMessages = e.Internal }));
        entities.AddRange(named.Select(b => new BusEntity(EntityKind.Subscription, b.Destination, b.Source)
        {
            Broker = Broker.RabbitMq, ForwardsTo = b.Destination, ToExchange = b.DestinationType == "exchange", Route = Route(types.GetValueOrDefault(b.Source, ""), b), BindingKey = b.RoutingKey,
        }).DistinctBy(b => b.Key));
        return entities;
    }

    public static BusEntity Counted(BusEntity queue, long messages) => queue.IsDeadLetterQueue ? queue with { DeadLetters = messages, Active = 0 } : queue with { Active = messages, DeadLetters = 0 };

    private static string Route(string type, RabbitBinding binding) => type switch
    {
        "fanout" => "every message",
        "headers" => $"headers {string.Join(", ", (binding.Arguments ?? []).Select(a => $"{a.Key}={a.Value}"))}".TrimEnd(),
        "topic" when binding.RoutingKey == "#" => "every message",
        _ => binding.RoutingKey.Length > 0 ? binding.RoutingKey : "no routing key",
    };

    private static long? Limit(RabbitQueue queue, Dictionary<string, JsonElement>? policy, Version version)
    {
        if (queue.DeliveryLimit.ValueKind == JsonValueKind.Number && queue.DeliveryLimit.TryGetInt64(out var reported)) return reported >= 0 ? reported : null;
        var effective = queue.EffectivePolicyDefinition;
        var inForce = effective.ValueKind == JsonValueKind.Object && effective.TryGetProperty("delivery-limit", out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var limit) ? limit : (long?)null;
        long[] set = [.. new[] { Number(queue.Arguments, "x-delivery-limit"), Number(policy, "delivery-limit"), inForce }.OfType<long>()];
        if (set.Any(l => l >= 0)) return set.Where(l => l >= 0).Min();
        if (set.Length == 0 && (version >= DeliveryLimitByDefault || version.Major == 0)) return DefaultDeliveryLimit;
        return effective.ValueKind == JsonValueKind.Object ? null : BusEntity.UnknownDeliveryLimit;
    }

    private static bool Covers(string? applyTo, string type) => applyTo is null or "all" or "queues" || applyTo == $"{type}_queues" || applyTo == "streams" && type == "stream";

    private static Regex? Compile(string pattern)
    {
        try
        {
            return new Regex(pattern, RegexOptions.CultureInvariant, PatternPatience);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool Matches(Regex pattern, string name)
    {
        try
        {
            return pattern.IsMatch(name);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string? Text(Dictionary<string, JsonElement>? values, string name) => values?.TryGetValue(name, out var value) == true && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static long? Number(Dictionary<string, JsonElement>? values, string name) => values?.TryGetValue(name, out var value) == true && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}

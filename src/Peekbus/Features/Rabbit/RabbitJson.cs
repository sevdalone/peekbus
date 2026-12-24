using System.Text.Json;
using System.Text.Json.Serialization;

namespace Peekbus.Features.Rabbit;

internal sealed record RabbitOverview(string? RabbitmqVersion, List<RabbitListener>? Listeners);

internal sealed record RabbitListener(string Protocol, int Port);

internal sealed record RabbitRouted(bool Routed);

internal sealed record RabbitPage<T>(List<T> Items, int PageCount);

internal sealed record RabbitQueue(string Name, string? Type, long? MessagesReady, Dictionary<string, JsonElement>? Arguments, JsonElement DeliveryLimit = default, JsonElement EffectivePolicyDefinition = default, bool? Durable = null, bool? AutoDelete = null);

internal sealed record RabbitExchange(string Name, string Type, bool Internal, bool? Durable = null, bool? AutoDelete = null, Dictionary<string, JsonElement>? Arguments = null);

internal sealed record RabbitBinding(string Source, string Destination, string DestinationType, string RoutingKey, Dictionary<string, JsonElement>? Arguments);

internal sealed record RabbitPolicy(string Pattern, [property: JsonPropertyName("apply-to")] string? ApplyTo, int Priority, Dictionary<string, JsonElement> Definition);

internal sealed record RabbitGet(int Count, string Ackmode, string Encoding, int Truncate);

internal sealed record RabbitMessage(long PayloadBytes, bool Redelivered, string Exchange, string RoutingKey, string Payload, string PayloadEncoding, JsonElement Properties);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, MaxDepth = 512)]
[JsonSerializable(typeof(RabbitOverview))]
[JsonSerializable(typeof(RabbitPage<RabbitQueue>))]
[JsonSerializable(typeof(RabbitPage<RabbitExchange>))]
[JsonSerializable(typeof(List<RabbitBinding>))]
[JsonSerializable(typeof(List<RabbitPolicy>))]
[JsonSerializable(typeof(RabbitQueue))]
[JsonSerializable(typeof(RabbitGet))]
[JsonSerializable(typeof(RabbitRouted))]
[JsonSerializable(typeof(List<RabbitMessage>))]
internal sealed partial class RabbitJson : JsonSerializerContext;

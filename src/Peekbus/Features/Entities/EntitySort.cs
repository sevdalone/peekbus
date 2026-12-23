using System.Text.Json.Serialization;

namespace Peekbus.Features.Entities;

public enum EntitySort { Name, DeadLetters, Active }

public sealed record EntityView(EntitySort Sort);

[JsonSerializable(typeof(EntityView))]
internal sealed partial class EntityViewJson : JsonSerializerContext;

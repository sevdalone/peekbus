namespace Peekbus.Features.Bus;

internal static class ErrorLabel
{
    private static readonly string[] ExceptionProperties =
        ["MT-Fault-ExceptionType", "NServiceBus.ExceptionInfo.ExceptionType", "ExceptionType"];

    public static string For(BusMessage message)
    {
        foreach (var name in ExceptionProperties)
        foreach (var property in message.Properties)
            if (property.Name == name && property.Value.Length > 0)
                return Shorten(property.Value);
        return message.DeadLetterReason.Length > 0 ? Shorten(message.DeadLetterReason) : "";
    }

    private static string Shorten(string type)
    {
        if (type.Contains(' ')) return type;
        var name = type[(type.LastIndexOf('.') + 1)..];
        return name.Length > "Exception".Length && name.EndsWith("Exception", StringComparison.Ordinal)
            ? name[..^"Exception".Length]
            : name;
    }
}

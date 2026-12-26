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
        if (type.Contains(' ')) return WithoutTracking(type);
        var name = type[(type.LastIndexOf('.') + 1)..];
        return name.Length > "Exception".Length && name.EndsWith("Exception", StringComparison.Ordinal)
            ? name[..^"Exception".Length]
            : name;
    }

    private static string WithoutTracking(string reason)
    {
        var end = reason.IndexOf(" TrackingId:", StringComparison.Ordinal);
        if (end <= 0) return reason;
        var start = reason.StartsWith("BR", StringComparison.Ordinal) && reason[2..end].TakeWhile(char.IsAsciiDigit).Count() is > 0 and var digits ? digits + 2 : 0;
        return start < end ? reason[start..end].TrimEnd(' ', '.') : reason[..end];
    }
}

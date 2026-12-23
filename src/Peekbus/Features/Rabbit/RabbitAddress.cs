namespace Peekbus.Features.Rabbit;

public sealed record RabbitAddress(Uri Management, string User, string VirtualHost)
{
    public const string DefaultHost = "/";

    public static RabbitAddress Parse(string address, string user, string virtualHost)
    {
        var text = address.Trim();
        if (text.StartsWith("amqp", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("This is the address apps use for messages. Peekbus needs the one you open in a browser to manage RabbitMQ, for example http://localhost:15672.");
        if (!text.Contains("://", StringComparison.Ordinal)) text = $"{(IsLocal(text.Split(':', '/')[0]) ? "http" : "https")}://{text}";
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new FormatException("This isn’t a web address. Type the one you open in a browser to manage RabbitMQ, for example http://localhost:15672.");
        if (uri.UserInfo.Length > 0) throw new FormatException("Type the user name and password in their own boxes, not in the address.");
        return new RabbitAddress(new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/"), user.Trim(), virtualHost.Trim() is { Length: > 0 } host ? host : DefaultHost);
    }

    public string Name => VirtualHost == DefaultHost ? Management.Host : $"{Management.Host} {VirtualHost}";

    public static bool SendsPasswordInClear(string address)
    {
        var text = address.Trim();
        return text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(text, UriKind.Absolute, out var uri) && !IsLocal(uri.Host);
    }

    private static bool IsLocal(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address);
}

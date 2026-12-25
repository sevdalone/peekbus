namespace Peekbus.Features.Rabbit;

public sealed record AmqpPlace(string Host, int Port, bool IsEncrypted)
{
    public const int UsualPort = 5672;
    public const int EncryptedPort = 5671;

    public static AmqpPlace? Parse(string address, bool isEncrypted)
    {
        var text = address.Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://", StringComparison.Ordinal)) text = $"{(isEncrypted ? "amqps" : "amqp")}://{text}";
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("amqp" or "amqps") || uri.Host.Length == 0)
            throw new FormatException("The messages address isn’t valid. Type the one your apps use, for example amqps://rabbit.example:5671.");
        if (uri.UserInfo.Length > 0) throw new FormatException("Type the user name and password in their own boxes, not in the address.");
        var usesTls = uri.Scheme == "amqps";
        return new AmqpPlace(uri.Host.Trim('[', ']'), uri.Port > 0 ? uri.Port : usesTls ? EncryptedPort : UsualPort, usesTls);
    }

    public override string ToString() => $"{(IsEncrypted ? "amqps" : "amqp")}://{(Host.Contains(':') ? $"[{Host}]" : Host)}:{Port}";
}

public sealed record RabbitAddress(Uri Management, string User, string VirtualHost)
{
    public string Messages { get; init; } = "";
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

    private string Server => Management.IsDefaultPort || Management.Port is 15672 or 15671 ? Management.Host : $"{Management.Host}:{Management.Port}";
    public string Name => VirtualHost == DefaultHost ? Server : $"{Server} {VirtualHost}";

    public static bool SendsPasswordInClear(string address)
    {
        var text = address.Trim();
        return text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(text, UriKind.Absolute, out var uri) && !IsLocal(uri.Host);
    }

    public static bool SendsPasswordInClear(string address, string messages)
    {
        if (SendsPasswordInClear(address)) return true;
        try
        {
            return AmqpPlace.Parse(messages, address.Trim().Length > 0 && Parse(address, "", "").Management.Scheme == Uri.UriSchemeHttps) is { IsEncrypted: false } place && !IsLocal(place.Host);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsLocal(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address);
}

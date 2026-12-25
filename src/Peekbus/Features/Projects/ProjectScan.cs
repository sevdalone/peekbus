using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Messaging.ServiceBus;

namespace Peekbus.Features.Projects;

public static partial class ProjectScan
{
    public const int MostFolders = 20_000;
    private const int MostFindings = 200;
    private const long LargestFile = 1 << 20;
    private const string EmulatorKey = "SAS_KEY_VALUE";

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".vs", ".idea", ".nuget", ".terraform", ".venv", ".gradle", ".dotnet", "bin", "obj", "node_modules", "packages", "venv", "vendor", "dist", "target" };

    private static readonly HashSet<string> Kinds = new(StringComparer.OrdinalIgnoreCase)
        { ".json", ".jsonc", ".yml", ".yaml", ".config", ".xml", ".properties", ".toml", ".ini", ".env", ".conf", ".tfvars" };

    private static readonly EnumerationOptions Entries = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
    private static readonly JsonDocumentOptions Loose = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    public static ScanResult Read(string root, CancellationToken cancel)
    {
        var found = new List<Finding>();
        var folders = new Queue<string>([root]);
        var (files, visited) = (0, 0);
        while (folders.TryDequeue(out var folder) && visited++ < MostFolders)
        {
            cancel.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", Entries))
            {
                if (entry is DirectoryInfo inner)
                {
                    if (!SkippedFolders.Contains(inner.Name)) folders.Enqueue(inner.FullName);
                    continue;
                }
                if (entry is not FileInfo { Length: > 0 and <= LargestFile } file || !IsSettings(file.Name) || TextOf(file) is not { } text) continue;
                cancel.ThrowIfCancellationRequested();
                files++;
                var name = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                found.AddRange(In(text, file.Extension.StartsWith(".json", StringComparison.OrdinalIgnoreCase)).Select(f => f with { Files = [name] }));
            }
        }
        var merged = Merge(found);
        return new ScanResult([.. merged.Take(MostFindings)], files, folders.Count > 0 || merged.Count > MostFindings);
    }

    private static bool IsSettings(string name) => name.StartsWith(".env", StringComparison.OrdinalIgnoreCase) || Kinds.Contains(Path.GetExtension(name));

    private static string? TextOf(FileInfo file)
    {
        try
        {
            return File.ReadAllText(file.FullName);
        }
        catch (Exception locked) when (locked is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static IEnumerable<Finding> In(string text, bool isJson)
    {
        var plain = Escaped().Replace(text, m => ((char)ushort.Parse(m.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString()).Replace("\\/", "/").Replace("&amp;", "&");
        foreach (var line in plain.Split('\n'))
        {
            if (line.Contains("eventhub", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (Match match in ConnectionStrings().Matches(line))
                if (FromString(match.Value.TrimEnd('\\', ';')) is { } finding) yield return finding;
            foreach (Match match in Hosts().Matches(line))
                if (!match.Value.StartsWith("your", StringComparison.OrdinalIgnoreCase)) yield return new Finding(FindingKind.ServiceBusName, match.Value.ToLowerInvariant(), "");
            foreach (Match match in RabbitAddresses().Matches(line))
                if (FromAddress(match.Value.TrimEnd('\\', '/', ';')) is { } finding) yield return finding;
        }
        if (!isJson || !text.Contains("rabbit", StringComparison.OrdinalIgnoreCase)) yield break;
        foreach (var finding in Sections(text)) yield return finding;
    }

    private static Finding? FromString(string value)
    {
        try
        {
            var usable = EntityPath().Replace(value, "");
            var parsed = ServiceBusConnectionStringProperties.Parse(usable);
            var key = parsed.SharedAccessKey ?? "";
            var isKey = key == EmulatorKey || key.Length > 0 && Convert.TryFromBase64String(key, new byte[key.Length], out _);
            return isKey ? new Finding(FindingKind.ServiceBusString, parsed.FullyQualifiedNamespace.ToLowerInvariant(), usable) : null;
        }
        catch (Exception invalid) when (invalid is FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static Finding? FromAddress(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !IsHost(uri.Host) || uri.Host.Contains(".servicebus.", StringComparison.OrdinalIgnoreCase)) return null;
        var person = uri.UserInfo.Split(':', 2);
        var isEncrypted = uri.Scheme is "amqps" or "rabbitmqs";
        var path = uri.AbsolutePath.TrimStart('/');
        return new Finding(FindingKind.Rabbit, uri.Host.Trim('[', ']'), person.Length > 1 ? Known(Uri.UnescapeDataString(person[1])) : "")
        {
            User = Known(Uri.UnescapeDataString(person[0])),
            VirtualHost = path.Length == 0 ? "/" : Known(Uri.UnescapeDataString(path)) is { Length: > 0 } host ? host : "/",
            Port = uri.Port > 0 ? uri.Port : isEncrypted ? Rabbit.AmqpPlace.EncryptedPort : Rabbit.AmqpPlace.UsualPort,
            IsEncrypted = isEncrypted,
        };
    }

    private static List<Finding> Sections(string text)
    {
        var found = new List<Finding>();
        try
        {
            using var document = JsonDocument.Parse(text, Loose);
            Walk(document.RootElement, false, found);
        }
        catch (Exception invalid) when (invalid is JsonException or InvalidOperationException)
        {
        }
        return found;
    }

    private static void Walk(JsonElement element, bool isRabbit, List<Finding> found)
    {
        if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) Walk(item, isRabbit, found);
        if (element.ValueKind != JsonValueKind.Object) return;
        if (isRabbit && FromSection(element) is { } finding) found.Add(finding);
        foreach (var property in element.EnumerateObject())
            Walk(property.Value, isRabbit || property.Name.Contains("rabbit", StringComparison.OrdinalIgnoreCase), found);
    }

    private static Finding? FromSection(JsonElement section)
    {
        var host = Value(section, "Host", "HostName", "Server");
        if (host.Length == 0) return null;
        var place = FromAddress(host.Contains("://", StringComparison.Ordinal) ? host : $"amqp://{host}");
        if (place is null) return null;
        var (user, password, virtualHost) = (Value(section, "UserName", "User", "Login"), Value(section, "Password", "Pass"), Value(section, "VirtualHost", "VHost"));
        var hasPort = int.TryParse(Value(section, "Port"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535;
        var isEncrypted = place.IsEncrypted || hasPort && port == Rabbit.AmqpPlace.EncryptedPort;
        return place with
        {
            User = user.Length > 0 ? user : place.User,
            Secret = password.Length > 0 ? password : place.Secret,
            VirtualHost = virtualHost.Length > 0 ? virtualHost : place.VirtualHost,
            Port = hasPort ? port : place.Port,
            IsEncrypted = isEncrypted,
        };
    }

    private static string Value(JsonElement section, params ReadOnlySpan<string> names)
    {
        foreach (var property in section.EnumerateObject())
            foreach (var name in names)
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return property.Value.ValueKind switch { JsonValueKind.String => Known(property.Value.GetString() ?? ""), JsonValueKind.Number => property.Value.GetRawText(), _ => "" };
        return "";
    }

    private static string Known(string value) => value.IndexOfAny(['{', '}', '$', '<', '>']) >= 0 && Placeholder().IsMatch(value) ? "" : value.Trim();

    private static bool IsHost(string host) => host.Length > 0 && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '[' or ']');

    private static List<Finding> Merge(List<Finding> found)
    {
        var strings = found.Where(f => f.Kind == FindingKind.ServiceBusString).Select(f => f.Host).ToHashSet();
        var signedIn = found.Where(f => f is { Kind: FindingKind.Rabbit, User.Length: > 0 }).Select(Server).ToHashSet();
        return [.. found.Where(f => f.Kind switch
            {
                FindingKind.ServiceBusName => !strings.Contains(f.Host),
                FindingKind.Rabbit => f.User.Length > 0 || !signedIn.Contains(Server(f)),
                _ => true,
            })
            .GroupBy(f => (f.Kind, Server(f), f.User, f.Secret))
            .Select(g => g.First() with { Files = [.. g.SelectMany(f => f.Files).Distinct().Order(StringComparer.OrdinalIgnoreCase)] })
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Place, StringComparer.OrdinalIgnoreCase)];
    }

    private static (string, int, string) Server(Finding finding) => (finding.Host.ToLowerInvariant(), finding.Port, finding.VirtualHost);

    [GeneratedRegex(@"\\u(00[0-7][0-9a-f])", RegexOptions.IgnoreCase)]
    private static partial Regex Escaped();

    [GeneratedRegex(@"Endpoint=sb://[^\s""'`<>,]+", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionStrings();

    [GeneratedRegex(@";EntityPath=[^;]*", RegexOptions.IgnoreCase)]
    private static partial Regex EntityPath();

    [GeneratedRegex(@"(?<![\w.-])[a-z][a-z0-9-]{4,48}[a-z0-9]\.servicebus\.(?:windows\.net|usgovcloudapi\.net|chinacloudapi\.cn)(?![\w-])", RegexOptions.IgnoreCase)]
    private static partial Regex Hosts();

    [GeneratedRegex(@"\b(?:amqps?|rabbitmqs?)://[^\s""'`<>,]+", RegexOptions.IgnoreCase)]
    private static partial Regex RabbitAddresses();

    [GeneratedRegex(@"\$\{|\$\(|\{\{|^\{.*\}$|^<.*>$|^\$\w+$")]
    private static partial Regex Placeholder();
}

using Peekbus.Features.Connections;

namespace Peekbus.Features.Terminal;

public sealed record OpenRequest(string Name, string Folder)
{
    public const string Help = """
        peekbus                Open Peekbus, or bring its window forward
        peekbus shop-test      Open the saved connection shop-test
        peekbus .              Search this folder for connections
        """;

    private static readonly string[] SecretMarks = ["Endpoint=", "SharedAccessKey", "://"];

    public static OpenRequest Window { get; } = new("", "");

    public static bool LooksSecret(IEnumerable<string> words) => words.Any(w => SecretMarks.Any(m => w.Contains(m, StringComparison.OrdinalIgnoreCase)));

    public static Connection? Find(IEnumerable<Connection> connections, string name) => connections.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static (OpenRequest? Request, string Problem) Read(IReadOnlyList<string> words, string from, IReadOnlyList<Connection> connections)
    {
        if (words.Count == 0) return (Window, "");
        if (LooksSecret(words)) return (null, "Don’t type a connection string or address here, because your terminal keeps it in its history. Open Peekbus and paste it there.");
        var word = string.Join(' ', words);
        if (Find(connections, word) is { } saved) return (new OpenRequest(saved.Name, ""), "");
        if (word is "." or ".." || word.Contains('/') || word.Contains('\\'))
        {
            var folder = Path.GetFullPath(word, from);
            return Directory.Exists(folder) ? (new OpenRequest("", folder), "") : (null, $"There is no folder at {folder}.");
        }
        return (null, connections.Count == 0 ? $"No connection called {word}, because none is saved yet. Run peekbus to add one."
            : $"No saved connection is called {word}. You have: {string.Join(", ", connections.Select(c => c.Name))}.");
    }
}

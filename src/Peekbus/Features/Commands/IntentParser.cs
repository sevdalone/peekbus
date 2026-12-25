using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Messages;

namespace Peekbus.Features.Commands;

public sealed record CommandContext(IReadOnlyList<BusEntity> Entities, string CurrentKey, bool IsUnlocked)
{
    public IReadOnlyList<Connection> OtherConnections { get; init; } = [];
    public string UnlockLabel { get; init; } = "";
    public bool CanExport { get; init; }
    public bool CanImport { get; init; }
    public bool CanCompare { get; init; }
    public bool HasRemoved { get; init; }
}

public static class IntentParser
{
    private const int Limit = 7;

    private enum Verb { None, Open, Find, Resend, Delete, Purge, Send }

    private static readonly Dictionary<string, Verb> Verbs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["open"] = Verb.Open, ["go"] = Verb.Open, ["show"] = Verb.Open,
        ["find"] = Verb.Find, ["search"] = Verb.Find,
        ["resend"] = Verb.Resend, ["retry"] = Verb.Resend, ["replay"] = Verb.Resend,
        ["delete"] = Verb.Delete, ["remove"] = Verb.Delete,
        ["purge"] = Verb.Purge, ["empty"] = Verb.Purge, ["clear"] = Verb.Purge,
        ["send"] = Verb.Send, ["new"] = Verb.Send, ["compose"] = Verb.Send, ["schedule"] = Verb.Send,
    };

    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
        { "to", "in", "from", "on", "the", "all", "dead", "letter", "letters", "dlq", "messages", "message", "a", "new", "active", "queue", "topic", "subscription", "of" };

    private static readonly HashSet<string> Questions = new(StringComparer.OrdinalIgnoreCase)
        { "ask", "why", "what", "whats", "what’s", "what's", "which", "how", "when", "who", "where", "is", "are", "did", "does", "do", "can", "has", "have", "explain", "summarize", "summarise", "compare" };

    private static readonly string[] FilterLeads = ["error is ", "reason is ", "error ", "reason ", "with ", "is "];

    public static IReadOnlyList<Suggestion> Suggest(string text, CommandContext context)
    {
        var input = text.Trim();
        if (input.Length == 0) return Starters(context);
        var space = input.IndexOf(' ');
        var first = space < 0 ? input : input[..space];
        var rest = space < 0 ? "" : input[(space + 1)..].Trim();
        var suggestions = Verbs.GetValueOrDefault(first) switch
        {
            Verb.Open => Opens(rest, context),
            Verb.Find => Finds(rest, context),
            Verb.Resend => Batches(rest, context, Resend),
            Verb.Delete => Batches(rest, context, Delete),
            Verb.Purge => Purges(rest, context),
            Verb.Send => Sends(rest, context),
            _ => Opens(input, context).Concat(FindHere(input, context)),
        };
        if (IsQuestion(input, first, rest) && !Actions(input, context).Any()) return [Ask(input, first, rest), .. suggestions.Take(Limit - 1)];
        return [.. Actions(input, context).Concat(suggestions).Take(Limit)];
    }

    private static bool IsQuestion(string input, string first, string rest) => rest.Length > 0 && !Verbs.ContainsKey(first) && (input.EndsWith('?') || Questions.Contains(first));

    private static Suggestion Ask(string input, string first, string rest) =>
        new($"Ask AI “{(first.Equals("ask", StringComparison.OrdinalIgnoreCase) ? rest : input)}”", "Looks it up in this connection and answers", "message-question",
            new Intent.Ask(first.Equals("ask", StringComparison.OrdinalIgnoreCase) ? rest : input));

    private static IReadOnlyList<Suggestion> Starters(CommandContext context)
    {
        var worst = context.Entities.Where(e => e.DeadLetters > 0 && e.Key != context.CurrentKey).OrderByDescending(e => e.DeadLetters).Take(3)
            .Select(e => Open(e, Shelf.DeadLetters));
        var current = Current(context);
        var here = current is { DeadLetters: > 0, MayFix: true } ? [Resend(current, MessageFilter.None)] : Array.Empty<Suggestion>();
        return [.. worst, .. here, .. AllActions(context).Where(a => a.Intent is not (Intent.AiApps or Intent.Export or Intent.Import or Intent.CompareConnections))];
    }

    private static IEnumerable<Suggestion> AllActions(CommandContext context) =>
    [
        .. context.IsUnlocked ? [new("Make read-only", "Block changes to this connection", "lock", new Intent.MakeReadOnly())]
            : context.UnlockLabel.Length > 0 ? new Suggestion[] { new(context.UnlockLabel, "Allow send, resend, delete and purge", "lock-open", new Intent.Unlock()) } : [],
        .. context.CanExport ? new Suggestion[] { new("Export messages", "Save these messages to a JSON or CSV file", "download", new Intent.Export()) } : [],
        .. context.CanImport ? new Suggestion[] { new("Import messages", "Send the messages of an exported JSON file", "upload", new Intent.Import()) } : [],
        new("Ask AI", "Ask about queues, errors and messages in plain words", "message-question", new Intent.Ask("")),
        new("Flow map", "See how topics, subscriptions and queues connect", "route", new Intent.FlowMap()),
        .. context.HasRemoved ? new Suggestion[] { new("Removed messages", "Copies of what you deleted or purged here", "history", new Intent.RemovedMessages()) } : [],
        .. context.CanCompare ? new Suggestion[] { new("Compare with another connection", "See what is missing or set differently", "columns", new Intent.CompareConnections()) } : [],
        new("Refresh", "Read counts and messages again", "refresh-cw", new Intent.Refresh()),
        new("Add a connection", "Azure Service Bus or RabbitMQ", "plus", new Intent.Connect()),
        new("AI apps", "Let Claude Code and other AI apps read this connection", "plug", new Intent.AiApps()),
        new("Settings", "Theme, unlock time, AI and what each connection allows", "settings", new Intent.Settings()),
    ];

    private static IEnumerable<Suggestion> Actions(string input, CommandContext context) =>
        input.Length < 2 ? [] : AllActions(context).Where(a => a.Title.StartsWith(input, StringComparison.OrdinalIgnoreCase))
            .Concat(Switches(input, context));

    private static IEnumerable<Suggestion> Switches(string input, CommandContext context)
    {
        var name = input.StartsWith("switch to ", StringComparison.OrdinalIgnoreCase) ? input["switch to ".Length..].Trim() : input;
        return context.OtherConnections
            .Where(c => c.Name.Contains(name, StringComparison.OrdinalIgnoreCase) || "switch to".StartsWith(name, StringComparison.OrdinalIgnoreCase))
            .Select(c => new Suggestion($"Switch to {c.Name}", c.Host, "server", new Intent.Switch(c)));
    }

    private static IEnumerable<Suggestion> Opens(string query, CommandContext context)
    {
        var shelf = query.Contains("dead", StringComparison.OrdinalIgnoreCase) || query.Contains("dlq", StringComparison.OrdinalIgnoreCase)
            ? Shelf.DeadLetters
            : (Shelf?)null;
        return Rank(query, context, e => !e.IsBinding).Select(e => Open(e, shelf ?? (e.DeadLetters > 0 ? Shelf.DeadLetters : Shelf.Active)));
    }

    private static Suggestion Open(BusEntity entity, Shelf shelf) => new(
        $"Open {Display(entity)}",
        (!entity.HoldsMessages ? entity.IsRabbit ? "exchange" : "topic"
            : entity.DeadLetters > 0 ? $"{Count(entity.DeadLetters, "dead letter")}, {entity.Active:N0} active"
            : $"{entity.Active:N0} active") + Place(entity),
        entity.Kind switch { EntityKind.Queue => "inbox", EntityKind.Topic => "waypoints", _ => "git-branch" },
        new Intent.Open(entity, shelf));

    private static IEnumerable<Suggestion> Finds(string rest, CommandContext context)
    {
        var split = rest.LastIndexOf(" in ", StringComparison.OrdinalIgnoreCase);
        if (rest.EndsWith(" everywhere", StringComparison.OrdinalIgnoreCase) && split != rest.Length - " in everywhere".Length) return Everywhere(rest[..^" everywhere".Length], context);
        if (split < 0) return FindHere(rest, context);
        if (rest[(split + 4)..].Trim().ToLowerInvariant() is "all" or "everywhere" or "connection" or "namespace") return Everywhere(rest[..split], context);
        var text = Unquote(rest[..split]);
        return text.Length == 0 ? [] : Rank(rest[(split + 4)..], context, e => e.HoldsMessages).Select(e => Find(e, text));
    }

    private static IEnumerable<Suggestion> FindHere(string text, CommandContext context) =>
        Unquote(text).Length == 0 ? []
        : Current(context) is { HoldsMessages: true } entity ? [.. Everywhere(text, context), Find(entity, Unquote(text))]
        : Everywhere(text, context);

    private static IEnumerable<Suggestion> Everywhere(string text, CommandContext context) =>
        Unquote(text).Length < 2 ? [] : [new($"Find “{Unquote(text)}” everywhere", $"in every queue and subscription, {context.Entities.Count(e => e.HoldsMessages && e.Active + e.DeadLetters > 0):N0} with messages", "search", new Intent.FindEverywhere(Unquote(text)))];

    private static Suggestion Find(BusEntity entity, string text) => new(
        $"Find “{text}”", $"in {Display(entity)}", "text-search",
        new Intent.Find(entity, entity.DeadLetters > 0 ? Shelf.DeadLetters : Shelf.Active, text));

    private static IEnumerable<Suggestion> Batches(string rest, CommandContext context, Func<BusEntity, MessageFilter, Suggestion> build)
    {
        var split = $" {rest} ".IndexOf(" where ", StringComparison.OrdinalIgnoreCase);
        var target = split < 0 ? rest : rest[..Math.Max(0, split - 1)];
        var filter = split < 0 ? MessageFilter.None : ParseFilter(rest[Math.Min(rest.Length, split + 5)..].Trim());
        return Rank(target, context, e => e is { DeadLetters: > 0, MayFix: true }).Select(e => build(e, filter));
    }

    private static MessageFilter ParseFilter(string text)
    {
        foreach (var lead in FilterLeads)
            if (text.StartsWith(lead, StringComparison.OrdinalIgnoreCase))
                return new MessageFilter(Unquote(text[lead.Length..]), "");
        return text.StartsWith("body has ", StringComparison.OrdinalIgnoreCase)
            ? new MessageFilter("", Unquote(text["body has ".Length..]))
            : new MessageFilter("", Unquote(text));
    }

    private static Suggestion Resend(BusEntity entity, MessageFilter filter) => new(
        $"Resend dead letters in {Display(entity)}", Describe(entity, filter), "send", new Intent.Resend(entity, filter));

    private static Suggestion Delete(BusEntity entity, MessageFilter filter) => new(
        $"Delete dead letters in {Display(entity)}", Describe(entity, filter), "trash-2", new Intent.Delete(entity, filter));

    private static string Describe(BusEntity entity, MessageFilter filter) =>
        filter.Error.Length > 0 ? $"where the error has “{filter.Error}”"
        : filter.Text.Length > 0 ? $"where the message has “{filter.Text}”"
        : $"{Count(entity.DeadLetters, "message")}, you review before it runs";

    private static IEnumerable<Suggestion> Sends(string rest, CommandContext context) =>
        Rank(rest, context, e => e.MaySend && (e.Kind != EntityKind.Subscription || context.Entities.All(o => o.Kind != EntityKind.Topic || o.Name != e.Topic))).Select(e => new Suggestion(
            $"New message to {(e.Kind == EntityKind.Subscription ? e.ShortTopic : e.ShortName)}", (e.Kind == EntityKind.Queue ? "queue" : e.IsRabbit ? "exchange" : "topic") + Place(e) + ", write it and review before it goes", "pencil", new Intent.Compose(e)));

    private static IEnumerable<Suggestion> Purges(string rest, CommandContext context)
    {
        var active = rest.Contains("active", StringComparison.OrdinalIgnoreCase);
        Shelf ShelfOf(BusEntity entity) => entity.OnlyShelf ?? (active ? Shelf.Active : Shelf.DeadLetters);
        return Rank(rest, context, e => e.HoldsMessages && e.MayPurge && e.Count(ShelfOf(e)) > 0 && !(active && e.RequiresSession)).Select(e => new Suggestion(
            $"Purge {(ShelfOf(e) == Shelf.Active ? "active messages" : "dead letters")} in {Display(e)}",
            $"{Count(e.Count(ShelfOf(e)), "message")} would be deleted for good, you review before it runs",
            "trash-2", new Intent.Purge(e, ShelfOf(e))));
    }

    private static IEnumerable<BusEntity> Rank(string query, CommandContext context, Func<BusEntity, bool> allowed)
    {
        var words = string.Join(' ', query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Noise.Contains(w)));
        var best = new PriorityQueue<BusEntity, double>();
        foreach (var entity in context.Entities)
        {
            if (!allowed(entity)) continue;
            double score = FuzzyMatch.Score(entity.Key, words);
            if (score == 0) continue;
            if (entity.Key == context.CurrentKey) score += 50;
            score += Math.Log2(1 + entity.DeadLetters);
            best.Enqueue(entity, score);
            if (best.Count > Limit) best.Dequeue();
        }
        var ranked = new List<BusEntity>(best.Count);
        while (best.TryDequeue(out var entity, out _)) ranked.Add(entity);
        ranked.Reverse();
        return ranked;
    }

    private static BusEntity? Current(CommandContext context)
    {
        foreach (var entity in context.Entities)
            if (entity.Key == context.CurrentKey) return entity;
        return null;
    }

    private static string Display(BusEntity entity) => entity.Kind == EntityKind.Subscription ? $"{entity.ShortTopic} / {entity.Name}" : entity.ShortName;
    private static string Place(BusEntity entity) => entity.Path.Length > 0 ? $", {entity.Path}" : "";
    private static string Unquote(string text) => text.Trim().Trim('"', '“', '”');
    private static string Count(long count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";
}

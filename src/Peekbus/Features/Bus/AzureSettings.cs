using System.Globalization;
using Azure.Messaging.ServiceBus.Administration;

namespace Peekbus.Features.Bus;

internal static class AzureSettings
{
    private const string Nowhere = "Nowhere";

    public static Described Of(QueueProperties queue) => new("Queue", "inbox", queue.Name,
    [
        new("Lock lasts", Spell(queue.LockDuration)),
        new("Tries before dead letter", Number(queue.MaxDeliveryCount)),
        new("Messages expire after", Spell(queue.DefaultMessageTimeToLive)),
        new("Expired messages", Expired(queue.DeadLetteringOnMessageExpiration)),
        new("Forwards to", Target(queue.ForwardTo)),
        new("Dead letters forward to", Target(queue.ForwardDeadLetteredMessagesTo)),
        new("Needs sessions", YesNo(queue.RequiresSession)),
        new("Drops duplicates", Duplicates(queue.RequiresDuplicateDetection, queue.DuplicateDetectionHistoryTimeWindow)),
        new("Largest size", $"{Number(queue.MaxSizeInMegabytes)} MB"),
        new("Partitioned", YesNo(queue.EnablePartitioning)),
        new("Deleted when unused for", Spell(queue.AutoDeleteOnIdle)),
        new("Status", $"{queue.Status}"),
    ]);

    public static Described Of(TopicProperties topic) => new("Topic", "waypoints", topic.Name,
    [
        new("Messages expire after", Spell(topic.DefaultMessageTimeToLive)),
        new("Drops duplicates", Duplicates(topic.RequiresDuplicateDetection, topic.DuplicateDetectionHistoryTimeWindow)),
        new("Keeps order", YesNo(topic.SupportOrdering)),
        new("Largest size", $"{Number(topic.MaxSizeInMegabytes)} MB"),
        new("Partitioned", YesNo(topic.EnablePartitioning)),
        new("Deleted when unused for", Spell(topic.AutoDeleteOnIdle)),
        new("Status", $"{topic.Status}"),
    ]);

    public static Described Of(SubscriptionProperties subscription, IReadOnlyList<RuleProperties> rules) => new("Subscription", "git-branch", $"{subscription.TopicName}/{subscription.SubscriptionName}",
    [
        new("Lock lasts", Spell(subscription.LockDuration)),
        new("Tries before dead letter", Number(subscription.MaxDeliveryCount)),
        new("Messages expire after", Spell(subscription.DefaultMessageTimeToLive)),
        new("Expired messages", Expired(subscription.DeadLetteringOnMessageExpiration)),
        new("Rule errors", Expired(subscription.EnableDeadLetteringOnFilterEvaluationExceptions)),
        new("Forwards to", Target(subscription.ForwardTo)),
        new("Dead letters forward to", Target(subscription.ForwardDeadLetteredMessagesTo)),
        new("Needs sessions", YesNo(subscription.RequiresSession)),
        new("Deleted when unused for", Spell(subscription.AutoDeleteOnIdle)),
        new("Status", $"{subscription.Status}"),
        .. Rules(rules).Select(r => r with { Name = $"Rule {r.Name}" }),
    ]) { Parent = $"Topic\n{subscription.TopicName}" };

    public static IReadOnlyList<Setting> Rules(IReadOnlyList<RuleProperties> rules) => [.. rules.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(r => new Setting(r.Name, Rule(r)))];

    internal static string Rule(RuleProperties rule)
    {
        var filter = rule.Filter switch
        {
            TrueRuleFilter => "Every message",
            FalseRuleFilter => "No message",
            SqlRuleFilter sql => sql.SqlExpression,
            CorrelationRuleFilter match => Match(match),
            _ => rule.Filter.ToString() ?? "",
        };
        return rule.Action is SqlRuleAction { SqlExpression: { Length: > 0 } change } ? $"{filter}, then {change}" : filter;
    }

    private static string Match(CorrelationRuleFilter match) => string.Join(" and ", new (string Name, string? Value)[]
        {
            ("Subject", match.Subject), ("Message ID", match.MessageId), ("Correlation ID", match.CorrelationId), ("Session ID", match.SessionId), ("Content type", match.ContentType),
            ("To", match.To), ("Reply to", match.ReplyTo), ("Reply to session", match.ReplyToSessionId),
        }.Where(p => p.Value is { Length: > 0 })
        .Concat(match.ApplicationProperties.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, Convert.ToString(p.Value, CultureInfo.InvariantCulture)))).Select(p => $"{p.Item1} = {p.Item2}"));

    private static string Target(string? target) => AzureBus.EntityName(target) is { Length: > 0 } name ? name : Nowhere;
    private static string YesNo(bool value) => value ? "Yes" : "No";
    private static string Expired(bool isKept) => isKept ? "Go to dead letters" : "Are dropped";
    private static string Duplicates(bool drops, TimeSpan window) => drops ? $"Within {Spell(window)}" : "No";
    private static string Number(long number) => number.ToString("N0", CultureInfo.InvariantCulture);

    internal static string Spell(TimeSpan time)
    {
        if (time.TotalDays > 36_500) return "Never";
        var parts = new (int Count, string Name)[] { (time.Days, "day"), (time.Hours, "hour"), (time.Minutes, "minute"), (time.Seconds, "second"), (time.Milliseconds, "ms") }
            .Where(p => p.Count > 0).Select(p => $"{Number(p.Count)} {p.Name}{(p.Count == 1 || p.Name == "ms" ? "" : "s")}").ToList();
        return parts.Count == 0 ? "0 seconds" : string.Join(" ", parts);
    }
}

using Peekbus.Features.Bus;

namespace Peekbus.Features.Flow;

public enum FlowColumn { Topics, Subscriptions, Targets }

public sealed class FlowNode(string key, string label, FlowColumn column, BusEntity? entity)
{
    public string Key => key;
    public string Label => label;
    public FlowColumn Column => column;
    public BusEntity? Entity => entity;
    public double Y { get; internal set; }
    public int Line { get; internal set; } = -1;
    public int Track { get; internal set; }
    public string Note { get; internal set; } = "";
    public List<FlowNode> Before { get; } = [];
    public List<FlowNode> After { get; } = [];
}

public sealed record FlowPlan(IReadOnlyList<FlowNode> Nodes, double Height, double LooseQueuesAt)
{
    public static FlowPlan Empty { get; } = new([], 0, -1);
}

public static class FlowLayout
{
    public const double RowHeight = 34;
    private const double Top = 28;
    private const double BetweenTopics = 14;
    private const double BetweenGroups = 26;
    private const double Heading = 44;

    public static FlowPlan Arrange(IReadOnlyList<BusEntity> entities, string filter, bool onlyDead, Dictionary<string, int> order)
    {
        var places = new Dictionary<string, BusEntity>(StringComparer.OrdinalIgnoreCase);
        foreach (var entity in entities)
            if (entity.Kind != EntityKind.Subscription) places.TryAdd(PlaceOf(entity), entity);
        var subscriptions = entities.Where(e => e.Kind == EntityKind.Subscription).ToLookup(e => e.Topic, StringComparer.OrdinalIgnoreCase);
        var topics = new List<FlowNode>();
        var targets = new Dictionary<string, FlowNode>(StringComparer.OrdinalIgnoreCase);
        var nodes = new List<FlowNode>();
        bool Matches(string name) => filter.Length == 0 || name.Contains(filter, StringComparison.OrdinalIgnoreCase);

        foreach (var topic in places.Values.Where(p => p.Kind == EntityKind.Topic))
        {
            var isNamed = Matches(topic.Name);
            var shown = subscriptions[topic.Name].Where(s => (isNamed || Matches(s.Name) || Matches(s.ForwardsTo) || Matches(s.Route))
                && (!onlyDead || s.DeadLetters > 0 || (places.GetValueOrDefault(TargetOf(s))?.DeadLetters ?? 0) > 0)).ToList();
            if (shown.Count == 0 && (onlyDead || !isNamed)) continue;
            var node = new FlowNode(topic.Key, topic.ShortName, FlowColumn.Topics, topic);
            if (!subscriptions[topic.Name].Any()) node.Note = topic.IsRabbit ? "Nothing is bound, so messages are dropped" : "Nothing subscribes, so messages are dropped";
            topics.Add(node);
            foreach (var subscription in shown.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            {
                var stop = new FlowNode(subscription.Key, subscription.IsBinding ? subscription.Route : subscription.ShortName, FlowColumn.Subscriptions, subscription);
                Link(node, stop);
                if (!subscription.Forwards) continue;
                if (!targets.TryGetValue(TargetOf(subscription), out var target))
                {
                    var place = places.GetValueOrDefault(TargetOf(subscription));
                    target = targets[TargetOf(subscription)] = new FlowNode($"to {TargetOf(subscription)}", subscription.ShortTarget, FlowColumn.Targets, place)
                    {
                        Note = place switch { null => "Not found in this connection", { Kind: EntityKind.Topic, IsRabbit: true } => "exchange", { Kind: EntityKind.Topic } => "topic", { Forwards: true } => $"forwards to {place.ShortTarget}", _ => "" },
                    };
                }
                Link(stop, target);
            }
        }

        var groups = Groups(topics, targets.Values).Select(group => (Topics: group, Name: group.Select(t => t.Entity!.Name).Min(StringComparer.OrdinalIgnoreCase)!, Dead: group.Sum(Dead)))
            .OrderBy(g => order.GetValueOrDefault(g.Name, int.MaxValue)).ThenByDescending(g => g.Dead).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var (y, line) = (Top, 0);
        foreach (var (group, name, _) in groups)
        {
            order.TryAdd(name, order.Count);
            var start = y;
            foreach (var topic in group.OrderBy(t => t.Entity!.Name, StringComparer.OrdinalIgnoreCase))
            {
                topic.Y = y;
                topic.Line = line++;
                nodes.Add(topic);
                foreach (var stop in topic.After)
                {
                    (stop.Y, stop.Line) = (y, topic.Line);
                    nodes.Add(stop);
                    y += RowHeight;
                }
                if (topic.After.Count == 0) y += RowHeight;
                y += BetweenTopics;
            }
            var next = start;
            var track = 0;
            foreach (var target in group.SelectMany(t => t.After).SelectMany(s => s.After).Distinct().OrderBy(t => t.Before.Average(b => b.Y)).ToList())
            {
                var wanted = target.Before.Average(b => b.Y);
                var nearest = target.Before.MinBy(b => Math.Abs(b.Y - wanted))!.Y;
                target.Y = Math.Max(next, nearest);
                target.Track = track++;
                next = target.Y + RowHeight;
                nodes.Add(target);
            }
            y = Math.Max(y, next) + BetweenGroups - BetweenTopics;
        }

        var loose = places.Values.Where(p => p.Kind == EntityKind.Queue && !targets.ContainsKey(PlaceOf(p)) && Matches(p.Name) && (!onlyDead || p.DeadLetters > 0))
            .OrderBy(q => q.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var looseAt = -1.0;
        if (loose.Count > 0)
        {
            looseAt = y;
            y += Heading;
            for (var i = 0; i < loose.Count; i++)
                nodes.Add(new FlowNode(loose[i].Key, loose[i].ShortName, (FlowColumn)(i % 3), loose[i])
                {
                    Y = y + i / 3 * RowHeight, Note = loose[i].Forwards ? $"forwards to {loose[i].ShortTarget}" : "",
                });
            y += (loose.Count + 2) / 3 * RowHeight;
        }
        return new FlowPlan(nodes, nodes.Count == 0 ? 0 : y + Top, looseAt);
    }

    private static string PlaceOf(BusEntity entity) => entity is { IsRabbit: true, Kind: EntityKind.Topic } ? entity.Key : entity.Name;
    private static string TargetOf(BusEntity from) => from.ToExchange ? new BusEntity(EntityKind.Topic, from.ForwardsTo) { Broker = Broker.RabbitMq }.Key : from.ForwardsTo;

    private static long Dead(FlowNode topic) => topic.After.Sum(s => (s.Entity?.DeadLetters ?? 0) + s.After.Sum(t => t.Entity is { HoldsMessages: true } queue ? queue.DeadLetters : 0));

    private static void Link(FlowNode from, FlowNode to)
    {
        from.After.Add(to);
        to.Before.Add(from);
    }

    private static List<List<FlowNode>> Groups(IReadOnlyList<FlowNode> topics, IEnumerable<FlowNode> targets)
    {
        var parent = topics.ToDictionary(t => t, t => t);
        FlowNode Root(FlowNode node)
        {
            while (parent[node] != node) node = parent[node] = parent[parent[node]];
            return node;
        }
        foreach (var target in targets)
        {
            var first = Root(target.Before[0].Before[0]);
            foreach (var stop in target.Before) parent[Root(stop.Before[0])] = first;
        }
        return [.. topics.GroupBy(Root).Select(g => g.ToList())];
    }
}

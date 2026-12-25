using Peekbus.Features.Bus;

namespace Peekbus.Features.Plans;

public enum PlanAction { Resend, Delete, Purge, SendAgain }

public sealed record PlanStep(string Title, string Detail, string Change, bool IsWarning = false)
{
    public string Title { get; } = Plain.Show(Title);
    public string Detail { get; } = Plain.Show(Detail);
}

public sealed record ActionPlan(PlanAction Action, BusEntity Entity, Shelf Shelf, long Count, IReadOnlyList<PlanStep> Steps, string Caution)
{
    public bool Removes => Action is PlanAction.Delete or PlanAction.Purge;
    public bool MayKeepCopy => Removes && Count > 0 && Entity.ReadCost != ReadCost.UsesDelivery;
    public bool NeedsTypedCount => Action == PlanAction.Purge;
    public bool CanKeepIds => Action == PlanAction.Resend && !(Target ?? Entity).DetectsDuplicates && !Entity.IsRabbit;
    public BusEntity? Target { get; init; }
    public string Destination { get; init; } = Plain.Show(Entity.Kind == EntityKind.Queue && Entity.Forwards ? Entity.ForwardsTo : Entity.SendTarget);
    public string CautionWithCopy => Caution.Replace(" They can’t be recovered.", "").Replace("Deleted messages can’t be recovered.", "").Trim();
    public string Verb => Action switch { PlanAction.Resend => "Resend", PlanAction.Delete => "Delete", PlanAction.SendAgain => "Send", _ => "Purge" };
    public string Title => Count == 0 ? $"Nothing to {Verb.ToLowerInvariant()}"
        : Action == PlanAction.SendAgain ? $"Send {Messages(Count)} again"
        : $"{Verb} {(Action == PlanAction.Purge && Entity.MayHoldMore(Shelf) ? $"{Entity.CountText(Shelf)} messages" : Messages(Count))}";

    public static ActionPlan Resend(BusEntity entity, long count, IReadOnlyList<BusEntity> all)
    {
        var steps = new List<PlanStep> { From(entity, Shelf.DeadLetters, count) };
        if (entity.Kind == EntityKind.Queue)
        {
            steps.AddRange(Arriving(entity, count));
            return new ActionPlan(PlanAction.Resend, entity, Shelf.DeadLetters, count, steps, "");
        }
        steps.Add(new PlanStep(entity.Topic, "topic, copies each message to its subscriptions", ""));
        if (entity.Forwards) steps.AddRange([new PlanStep(entity.Name, "subscription, forwards everything it gets", ""), new PlanStep(entity.ForwardsTo, "receives the messages", $"up to {count:N0} more")]);
        else steps.Add(new PlanStep(entity.Name, "active messages", entity.MayHoldMore(Shelf.Active) ? $"up to {count:N0} more" : $"up to {entity.Active + count:N0}"));
        var others = all.Where(e => e.Kind == EntityKind.Subscription && e.Topic == entity.Topic && e.Name != entity.Name).Select(e => e.Forwards ? $"{e.Name} (forwards to {e.ForwardsTo})" : e.Name).ToList();
        if (others.Count == 0) return new ActionPlan(PlanAction.Resend, entity, Shelf.DeadLetters, count, steps, "");
        steps.Add(new PlanStep(string.Join(", ", others), "also receive a copy if their rules match", $"up to {count:N0}{(others.Count > 1 ? " each" : "")}", true));
        return new ActionPlan(PlanAction.Resend, entity, Shelf.DeadLetters, count, steps,
            $"Service Bus can’t send to one subscription. Check that {Join(others)} can safely handle the same message twice.");
    }

    private static IReadOnlyList<PlanStep> Arriving(BusEntity queue, long count) => queue.Forwards
        ? [new PlanStep(queue.Name, "queue, forwards everything it gets", Messages(count)), new PlanStep(queue.ForwardsTo, "receives the messages", $"{count:N0} more")]
        : [new PlanStep(queue.Name, "active messages", queue.MayHoldMore(Shelf.Active) ? $"{count:N0} more" : $"{queue.Active:N0} to {queue.Active + count:N0}")];

    public static IReadOnlyList<BusEntity> OtherTargets(BusEntity entity, IReadOnlyList<BusEntity> all)
    {
        var subscriptions = all.Where(e => e.Kind == EntityKind.Subscription && !e.IsBinding).ToLookup(e => e.Topic);
        return [.. all.Where(e => e.MaySend && e.Kind != EntityKind.Subscription && e.Name != entity.SendTarget)
            .Where(e => e.IsRabbit ? e is { Kind: EntityKind.Queue, IsDeadLetterQueue: false } : e.Kind == EntityKind.Queue || subscriptions[e.Name].Any())
            .Select(e => e.Kind == EntityKind.Queue ? e : e with { IsPartitioned = subscriptions[e.Name].Any(s => s.IsPartitioned), DetectsDuplicates = subscriptions[e.Name].Any(s => s.DetectsDuplicates) })];
    }

    public static bool MayArrive(BusMessage message, BusEntity target) => !target.RequiresSession || message.SessionId.Length > 0;

    public static ActionPlan ResendTo(BusEntity entity, IReadOnlyList<BusMessage> messages, BusEntity target, IReadOnlyList<BusEntity> all)
    {
        var count = messages.Count(m => MayArrive(m, target));
        List<PlanStep> steps = [From(entity, Shelf.DeadLetters, count)];
        if (target.Kind == EntityKind.Queue) steps.AddRange(Arriving(target, count));
        else
        {
            var receivers = all.Where(e => e.Kind == EntityKind.Subscription && e.Topic == target.Name).Select(e => e.Forwards ? $"{e.Name} (forwards to {e.ForwardsTo})" : e.Name).ToList();
            steps.Add(new PlanStep(target.Name, "topic, copies each message to its subscriptions", ""));
            steps.Add(new PlanStep(string.Join(", ", receivers), "receive a copy if their rules match", $"up to {count:N0}{(receivers.Count > 1 ? " each" : "")}"));
        }
        if (messages.Count - count is var refused and > 0) steps.Add(new PlanStep($"{Messages(refused)} can’t go there", $"{target.Name} needs a session ID, and {(refused == 1 ? "it has" : "they have")} none", $"{(refused == 1 ? "stays" : "stay")} here", true));
        var origin = entity.IsRabbit ? "another queue" : entity.SendTarget;
        var caution = $"{(entity.IsRabbit ? Held(entity, count) : "")}These messages were written for {origin}. Check that {(target.Kind == EntityKind.Queue ? $"the app reading {(target.Forwards ? target.ForwardsTo : target.Name)} understands" : $"the apps reading {target.Name} understand")} them."
            + (target.Kind == EntityKind.Topic ? " A message that matches no subscription’s rules is lost." : "");
        return new ActionPlan(PlanAction.Resend, entity, Shelf.DeadLetters, count, steps, count == 0 ? "" : Plain.Show(caution))
        {
            Target = target,
            Destination = Plain.Show(target.Forwards ? target.ForwardsTo : target.Name),
        };
    }

    public static ActionPlan SendAgain(BusEntity entity, long count, int unsure, IReadOnlyList<BusEntity> all)
    {
        var sent = entity.OnlyShelf == Shelf.DeadLetters
            ? new ActionPlan(PlanAction.Resend, entity, Shelf.DeadLetters, count, [new PlanStep(entity.Name, "dead letters", $"{entity.DeadLetters:N0} to {entity.DeadLetters + count:N0}")], "")
            : WithoutSource(Resend(entity, count, all));
        var again = entity.OnlyShelf == Shelf.DeadLetters ? "" : "They arrive as new messages, so your apps process them again. ";
        return sent with { Action = PlanAction.SendAgain, Caution = $"{again}{(unsure > 0 ? $"Up to {Messages(unsure)} may never have been removed, so check for duplicates first. " : "")}{sent.Caution}".Trim() };
    }

    private static ActionPlan WithoutSource(ActionPlan plan) => plan with { Steps = [.. plan.Steps.Skip(1)] };

    public static IReadOnlyList<long> MayGoBack(IReadOnlyList<BusMessage> messages, IReadOnlyList<BusEntity> all)
    {
        var queues = Queues(all);
        return [.. messages.Where(m => queues.ContainsKey(m.Origin)).Select(m => m.Key)];
    }

    private static Dictionary<string, BusEntity> Queues(IReadOnlyList<BusEntity> all) => all.Where(e => e.Kind == EntityKind.Queue).ToDictionary(e => e.Name);

    public static ActionPlan SendBack(BusEntity entity, IReadOnlyList<BusMessage> messages, IReadOnlyList<BusEntity> all)
    {
        var queues = Queues(all);
        var back = messages.Where(m => queues.ContainsKey(m.Origin)).CountBy(m => m.Origin).OrderByDescending(g => g.Value).ToList();
        var count = back.Sum(g => g.Value);
        List<PlanStep> steps = [From(entity, Shelf.DeadLetters, count)];
        steps.AddRange(back.Select(g => new PlanStep(g.Key, "where they came from", $"{g.Value:N0} more")));
        if (messages.Count > count) steps.Add(new PlanStep($"{Messages(messages.Count - count)} can’t go back", $"The queue {(messages.Count - count == 1 ? "it" : "they")} came from is gone or unknown", $"{(messages.Count - count == 1 ? "stays" : "stay")} here", true));
        return new ActionPlan(PlanAction.Resend, entity, Shelf.DeadLetters, count, steps, count == 0 ? "" : $"{Held(entity, count)}Your apps get each message with the queue’s name as its routing key.")
        {
            Destination = Plain.Show(Join([.. back.Select(g => g.Key)])),
        };
    }

    private static string Held(BusEntity entity, long count) => entity.DeadLetters - count is var others and > 0
        ? $"While this runs, your apps can’t get the other {(others == 1 ? "message" : $"{others:N0} messages")} here. RabbitMQ then marks {(others == 1 ? "it" : "them")} as redelivered. " : "";

    public static ActionPlan Delete(BusEntity entity, long count) => new(
        PlanAction.Delete, entity, Shelf.DeadLetters, count, [From(entity, Shelf.DeadLetters, count)],
        $"{(entity.IsRabbit ? Held(entity, count) : "")}Deleted messages can’t be recovered.");

    public static ActionPlan Purge(BusEntity entity, Shelf shelf) => new(
        PlanAction.Purge, entity, shelf, entity.Count(shelf),
        [new PlanStep(Path(entity), ShelfName(shelf), $"{entity.CountText(shelf)} to 0")],
        (entity.MayHoldMore(shelf) ? $"The emulator doesn’t report counts, so Peekbus stopped counting at {BusEntity.PeekedCountLimit:N0}. There may be more. " : "")
        + "Purge deletes everything here, including messages that arrive while it runs. They can’t be recovered."
        + (entity.IsRabbit ? " Messages an app is working on right now stay." : ""));

    public bool IsEditedTogether { get; private init; }
    public ActionPlan Editing(int count, string detail) => count == 0 || Count == 0 ? this : this with { IsEditedTogether = true, Steps = [new PlanStep($"{Messages(count)} edited", detail, ""), .. Steps] };

    public ActionPlan Including(string note) => note.Length == 0 ? this : this with { Caution = Caution.Length == 0 ? note : $"{note} {Caution}" };

    private static PlanStep From(BusEntity entity, Shelf shelf, long count) =>
        new(Path(entity), ShelfName(shelf), entity.MayHoldMore(shelf) ? $"{count:N0} fewer" : $"{entity.Count(shelf):N0} to {Math.Max(0, entity.Count(shelf) - count):N0}");

    private static string Path(BusEntity entity) => entity.Key.Replace("/", " / ");
    private static string ShelfName(Shelf shelf) => shelf == Shelf.Active ? "active messages" : "dead letters";
    public static string Messages(long count) => count == 1 ? "1 message" : $"{count:N0} messages";

    internal static string Join(List<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        <= 3 => $"{string.Join(", ", names[..^1])} and {names[^1]}",
        _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
    };
}

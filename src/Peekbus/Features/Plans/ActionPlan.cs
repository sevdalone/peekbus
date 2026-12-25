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
    public bool CanKeepIds => Action == PlanAction.Resend && !Entity.DetectsDuplicates && !Entity.IsRabbit;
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
            if (entity.Forwards) steps.AddRange([new PlanStep(entity.Name, "queue, forwards everything it gets", Messages(count)), new PlanStep(entity.ForwardsTo, "receives the messages", $"{count:N0} more")]);
            else steps.Add(new PlanStep(entity.Name, "active messages", entity.MayHoldMore(Shelf.Active) ? $"{count:N0} more" : $"{entity.Active:N0} to {entity.Active + count:N0}"));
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

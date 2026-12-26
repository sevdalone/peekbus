using Peekbus.Features.Bus;
using Peekbus.Features.Import;

namespace Peekbus.Features.Plans;

public enum PlanAction { Resend, Delete, Purge, SendAgain, Import }

public sealed record PlanStep(string Title, string Detail, string Change, bool IsWarning = false)
{
    public string Title { get; } = Plain.Show(Title);
    public string Detail { get; } = Plain.Show(Detail);
}

public sealed record ActionPlan(PlanAction Action, BusEntity Entity, Shelf Shelf, long Count, IReadOnlyList<PlanStep> Steps, string Caution)
{
    public bool Removes => Action is PlanAction.Delete or PlanAction.Purge;
    public bool MayKeepCopy => Removes && Count > 0 && Shelf != Shelf.NotDelivered && Entity.ReadCost != ReadCost.UsesDelivery;
    public bool NeedsTypedCount => Action == PlanAction.Purge;
    public bool CanKeepIds => Action is PlanAction.Resend or PlanAction.Import && !(Target ?? Entity).DetectsDuplicates && !Entity.IsRabbit;
    public BusEntity? Target { get; init; }
    public BusEntity? Home { get; init; }
    public string GoingTo { get; init; } = "";
    public string HoldReason { get; init; } = "";
    public bool IsWhereTheyWereGoing => Home is not null && Target?.Key == Home.Key;
    public string Destination { get; init; } = Plain.Show(Entity.Kind == EntityKind.Queue && Entity.Forwards ? Entity.ForwardsTo : Entity.SendTarget);
    public string CautionWithCopy => Caution.Replace(" They can’t be recovered.", "").Replace("Deleted messages can’t be recovered.", "").Trim();
    public string Verb => Action switch { PlanAction.Resend => "Resend", PlanAction.Delete => "Delete", PlanAction.SendAgain => "Send", PlanAction.Import => "Import", _ => "Purge" };
    public string Title => Count == 0 ? $"Nothing to {Verb.ToLowerInvariant()}"
        : Action == PlanAction.SendAgain ? $"Send {Messages(Count)} again"
        : $"{Verb} {(Action == PlanAction.Purge && Entity.MayHoldMore(Shelf) ? $"{Entity.CountText(Shelf)} messages" : Messages(Count))}";

    public static ActionPlan Resend(BusEntity entity, long count, IReadOnlyList<BusEntity> all, Shelf shelf = Shelf.DeadLetters)
    {
        var steps = new List<PlanStep> { From(entity, shelf, count) };
        if (entity.Kind == EntityKind.Queue)
        {
            steps.AddRange(Arriving(entity, count, shelf != Shelf.Active));
            return new ActionPlan(PlanAction.Resend, entity, shelf, count, steps, "");
        }
        steps.Add(new PlanStep(entity.Topic, "topic, copies each message to its subscriptions", ""));
        if (entity.Forwards) steps.AddRange([new PlanStep(entity.Name, "subscription, forwards everything it gets", ""), new PlanStep(entity.ForwardsTo, "receives the messages", $"up to {count:N0} more")]);
        else steps.Add(new PlanStep(entity.Name, "active messages", shelf == Shelf.Active || entity.MayHoldMore(Shelf.Active) ? $"up to {count:N0} more" : $"up to {entity.Active + count:N0}"));
        var others = all.Where(e => e.Kind == EntityKind.Subscription && e.Topic == entity.Topic && e.Name != entity.Name).Select(e => e.Forwards ? $"{e.Name} (forwards to {e.ForwardsTo})" : e.Name).ToList();
        if (others.Count == 0) return new ActionPlan(PlanAction.Resend, entity, shelf, count, steps, "");
        steps.Add(new PlanStep(string.Join(", ", others), "also receive a copy if their rules match", $"up to {count:N0}{(others.Count > 1 ? " each" : "")}", true));
        return new ActionPlan(PlanAction.Resend, entity, shelf, count, steps,
            $"Service Bus can’t send to one subscription. Check that {Join(others)} can safely handle the same message twice.");
    }

    private static IReadOnlyList<PlanStep> Arriving(BusEntity queue, long count, bool isExact = true) => queue.Forwards
        ? [new PlanStep(queue.Name, "queue, forwards everything it gets", Messages(count)), new PlanStep(queue.ForwardsTo, "receives the messages", $"{count:N0} more")]
        : [new PlanStep(queue.Name, "active messages", !isExact || queue.MayHoldMore(Shelf.Active) ? $"{count:N0} more" : $"{queue.Active:N0} to {queue.Active + count:N0}")];

    public BusEntity? Arrival(IReadOnlyList<BusEntity> all)
    {
        var place = Target ?? Entity;
        if (place.Forwards) place = all.FirstOrDefault(e => e.Kind != EntityKind.Subscription && e.Name.Equals(place.ForwardsTo, StringComparison.OrdinalIgnoreCase));
        return place is null or { IsRabbit: true } or { Kind: EntityKind.Topic } or { Forwards: true } or { IsPartitioned: true } ? null : place;
    }

    public static IReadOnlyList<BusEntity> OtherTargets(BusEntity entity, IReadOnlyList<BusEntity> all) => [.. Targets(all).Where(t => t.Name != entity.SendTarget)];

    public static IReadOnlyList<BusEntity> Targets(IReadOnlyList<BusEntity> all)
    {
        var subscriptions = all.Where(e => e.Kind == EntityKind.Subscription && !e.IsBinding).ToLookup(e => e.Topic);
        return [.. all.Where(e => e.MaySend && e.Kind != EntityKind.Subscription)
            .Where(e => e.IsRabbit ? e is { Kind: EntityKind.Queue, IsDeadLetterQueue: false } : e.Kind == EntityKind.Queue || subscriptions[e.Name].Any())
            .Select(e => e.Kind == EntityKind.Queue ? e : e with { IsPartitioned = subscriptions[e.Name].Any(s => s.IsPartitioned), DetectsDuplicates = subscriptions[e.Name].Any(s => s.DetectsDuplicates) })];
    }

    public static bool MayArrive(BusMessage message, BusEntity target) => !target.RequiresSession || message.SessionId.Length > 0;
    public static bool MayArrive(Outgoing message, BusEntity target) => !target.RequiresSession || message.SessionId.Length > 0;

    private static IReadOnlyList<PlanStep> ArrivingAt(BusEntity target, long count, IReadOnlyList<BusEntity> all)
    {
        if (target.Kind == EntityKind.Queue) return target.OnlyShelf == Shelf.DeadLetters ? [new PlanStep(target.Name, "dead letters", $"{target.DeadLetters:N0} to {target.DeadLetters + count:N0}")] : Arriving(target, count);
        var receivers = all.Where(e => e.Kind == EntityKind.Subscription && e.Topic == target.Name).Select(e => e.Forwards ? $"{e.Name} (forwards to {e.ForwardsTo})" : e.Name).ToList();
        var topic = new PlanStep(target.Name, "topic, copies each message to its subscriptions", "");
        return receivers.Count == 0 ? [topic] : [topic, new PlanStep(string.Join(", ", receivers), "receive a copy if their rules match", $"up to {count:N0}{(receivers.Count > 1 ? " each" : "")}")];
    }

    public static ActionPlan ResendTo(BusEntity entity, IReadOnlyList<BusMessage> messages, BusEntity target, IReadOnlyList<BusEntity> all, Shelf shelf = Shelf.DeadLetters)
    {
        var count = messages.Count(m => MayArrive(m, target));
        List<PlanStep> steps = [From(entity, shelf, count)];
        steps.AddRange(ArrivingAt(target, count, all));
        if (messages.Count - count is var refused and > 0) steps.Add(new PlanStep($"{Messages(refused)} can’t go there", $"{target.Name} needs a session ID, and {(refused == 1 ? "it has" : "they have")} none", $"{(refused == 1 ? "stays" : "stay")} here", true));
        var origin = entity.IsRabbit ? "another queue" : shelf == Shelf.NotDelivered ? GoingToOf(messages) is { Length: > 0 } going ? going : "another queue or topic" : entity.SendTarget;
        var written = shelf == Shelf.NotDelivered && origin.Equals(target.Name, StringComparison.OrdinalIgnoreCase) ? "" : $"{(entity.IsRabbit ? Held(entity, count) : "")}These messages were written for {origin}. Check that {(target.Kind == EntityKind.Queue ? $"the app reading {(target.Forwards ? target.ForwardsTo : target.Name)} understands" : $"the apps reading {target.Name} understand")} them.";
        var caution = written + (target.Kind == EntityKind.Topic ? " A message that matches no subscription’s rules is lost." : "");
        return new ActionPlan(PlanAction.Resend, entity, shelf, count, steps, count == 0 ? "" : Plain.Show(caution.Trim()))
        {
            Target = target,
            Destination = Plain.Show(target.Forwards ? target.ForwardsTo : target.Name),
        };
    }

    public static ActionPlan Import(MessageFile file, BusEntity target, IReadOnlyList<BusEntity> all)
    {
        var count = file.Messages.Count(m => MayArrive(m, target));
        List<PlanStep> steps = [new PlanStep(file.Name, "the file you chose", Messages(count)), .. ArrivingAt(target, count, all)];
        void Leave(int left, string why)
        {
            if (left > 0) steps.Add(new PlanStep($"{Messages(left)} can’t be imported", why, "", true));
        }
        Leave(file.Messages.Count - count, $"{target.Name} needs a session ID, and {(file.Messages.Count - count == 1 ? "it has" : "they have")} none");
        Leave(file.Cut, "The file holds only the beginning of the body");
        Leave(file.Unreadable, "The file doesn’t hold a body Peekbus can read");
        var isLost = target.Kind == EntityKind.Topic && !all.Any(e => e.Kind == EntityKind.Subscription && e.Topic == target.Name);
        var cautions = new[]
        {
            file.Unsure > 0 ? $"Up to {Messages(file.Unsure)} may have arrived already, so check for duplicates first." : "",
            isLost ? $"{target.Name} has no subscriptions, so the messages are lost." : $"They arrive as new messages, so {(target.Kind == EntityKind.Queue ? $"the app reading {(target.Forwards ? target.ForwardsTo : target.Name)} processes" : $"the apps reading {target.Name} process")} them.",
            target.Kind == EntityKind.Topic && !isLost ? "A message that matches no subscription’s rules is lost." : "",
            file.Scheduled > 0 ? $"{(file.Scheduled == 1 ? "1 message was" : $"{file.Scheduled:N0} messages were")} scheduled for later. The import sends {(file.Scheduled == 1 ? "it" : "them")} now." : "",
        };
        return new ActionPlan(PlanAction.Import, target, Shelf.Active, count, steps, count == 0 ? "" : Plain.Show(string.Join(' ', cautions.Where(c => c.Length > 0))))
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

    private static List<string> Destinations(IReadOnlyList<BusMessage> messages) => [.. messages.Select(m => m.GoingTo).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static string GoingToOf(IReadOnlyList<BusMessage> messages) => Destinations(messages) is var places && places.Contains("") ? "" : places.Count > 3 ? $"{places.Count} different places" : Join(places);

    public static ActionPlan ResendUndelivered(BusEntity entity, IReadOnlyList<BusMessage> messages, BusEntity? chosen, IReadOnlyList<BusEntity> all)
    {
        var places = Destinations(messages);
        var going = GoingToOf(messages);
        var home = places is [{ Length: > 0 } only] ? Targets(all).FirstOrDefault(t => t.Name.Equals(only, StringComparison.OrdinalIgnoreCase)) : null;
        var plan = (chosen ?? home) is { } target ? ResendTo(entity, messages, target, all, Shelf.NotDelivered)
            : new ActionPlan(PlanAction.Resend, entity, Shelf.NotDelivered, messages.Count, [From(entity, Shelf.NotDelivered, messages.Count)], "")
            {
                HoldReason = Plain.Show(going.Length == 0 ? "Peekbus can’t tell where these messages were going, so choose a destination"
                    : places.Count > 1 ? $"These messages were going to {going}. Select those for one destination, or choose one for all"
                    : $"{going}, where these messages were going, isn’t here any more. Choose another destination"),
            };
        return plan with { Home = home, GoingTo = Plain.Show(going) };
    }

    public const string DeferredNote = "An app set these aside to come back to later. It won’t find them after this.";

    public static ActionPlan Delete(BusEntity entity, long count, Shelf shelf = Shelf.DeadLetters) => new(
        PlanAction.Delete, entity, shelf, count, [From(entity, shelf, count)],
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

    private static PlanStep From(BusEntity entity, Shelf shelf, long count) => shelf == Shelf.Active ? new(Path(entity), "deferred messages", $"{count:N0} fewer")
        : new(Path(entity), ShelfName(shelf), entity.MayHoldMore(shelf) ? $"{count:N0} fewer" : $"{entity.Count(shelf):N0} to {Math.Max(0, entity.Count(shelf) - count):N0}");

    private static string Path(BusEntity entity) => entity.Key.Replace("/", " / ");
    internal static string ShelfName(Shelf shelf) => shelf switch { Shelf.Active => "active messages", Shelf.NotDelivered => "messages that weren’t delivered", _ => "dead letters" };
    public static string Messages(long count) => count == 1 ? "1 message" : $"{count:N0} messages";

    internal static string Join(List<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        <= 3 => $"{string.Join(", ", names[..^1])} and {names[^1]}",
        _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
    };
}

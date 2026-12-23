using Peekbus.Features.Bus;

namespace Peekbus.Features.Plans;

public enum PlanAction { Resend, Delete, Purge }

public sealed record PlanStep(string Title, string Detail, string Change, bool IsWarning = false);

public sealed record ActionPlan(PlanAction Action, BusEntity Entity, Shelf Shelf, long Count, IReadOnlyList<PlanStep> Steps, string Caution)
{
    public bool NeedsTypedName => Action == PlanAction.Purge;
    public bool CanKeepIds => Action == PlanAction.Resend && !Entity.DetectsDuplicates;
    public string Verb => Action switch { PlanAction.Resend => "Resend", PlanAction.Delete => "Delete", _ => "Purge" };
    public string Title => $"{Verb} {(Action == PlanAction.Purge && Entity.MayHoldMore(Shelf) ? $"{Entity.CountText(Shelf)} messages" : Messages(Count))}";

    public static ActionPlan Resend(BusEntity entity, long count, IReadOnlyList<BusEntity> all)
    {
        var steps = new List<PlanStep> { From(entity, Shelf.DeadLetters, count) };
        if (entity.Kind == EntityKind.Queue)
        {
            steps.Add(new PlanStep(entity.Name, "active messages", entity.MayHoldMore(Shelf.Active) ? $"{count:N0} more" : $"{entity.Active:N0} to {entity.Active + count:N0}"));
            return new ActionPlan(PlanAction.Resend, entity, Shelf.DeadLetters, count, steps, "");
        }
        steps.Add(new PlanStep(entity.Topic, "topic, copies each message to its subscriptions", ""));
        steps.Add(new PlanStep(entity.Name, "active messages", entity.MayHoldMore(Shelf.Active) ? $"up to {count:N0} more" : $"up to {entity.Active + count:N0}"));
        var others = all.Where(e => e.Kind == EntityKind.Subscription && e.Topic == entity.Topic && e.Name != entity.Name).Select(e => e.Name).ToList();
        if (others.Count == 0) return new ActionPlan(PlanAction.Resend, entity, Shelf.DeadLetters, count, steps, "");
        steps.Add(new PlanStep(Join(others), "also receive a copy if their rules match", $"up to {count:N0}{(others.Count > 1 ? " each" : "")}", true));
        return new ActionPlan(PlanAction.Resend, entity, Shelf.DeadLetters, count, steps,
            $"Service Bus can’t send to one subscription. Check that {Join(others)} can safely handle the same message twice.");
    }

    public static ActionPlan Delete(BusEntity entity, long count) => new(
        PlanAction.Delete, entity, Shelf.DeadLetters, count, [From(entity, Shelf.DeadLetters, count)],
        "Deleted messages can’t be recovered.");

    public static ActionPlan Purge(BusEntity entity, Shelf shelf) => new(
        PlanAction.Purge, entity, shelf, entity.Count(shelf),
        [new PlanStep(Path(entity), ShelfName(shelf), $"{entity.CountText(shelf)} to 0")],
        (entity.MayHoldMore(shelf) ? $"The emulator doesn’t report counts, so Peekbus stopped counting at {BusEntity.PeekedCountLimit:N0}. There may be more. " : "")
        + "Purge deletes everything here, including messages that arrive while it runs. They can’t be recovered.");

    public ActionPlan Including(string note) => note.Length == 0 ? this : this with { Caution = Caution.Length == 0 ? note : $"{note} {Caution}" };

    private static PlanStep From(BusEntity entity, Shelf shelf, long count) =>
        new(Path(entity), ShelfName(shelf), entity.MayHoldMore(shelf) ? $"{count:N0} fewer" : $"{entity.Count(shelf):N0} to {Math.Max(0, entity.Count(shelf) - count):N0}");

    private static string Path(BusEntity entity) => entity.Key.Replace("/", " / ");
    private static string ShelfName(Shelf shelf) => shelf == Shelf.Active ? "active messages" : "dead letters";
    public static string Messages(long count) => count == 1 ? "1 message" : $"{count:N0} messages";

    internal static string Join(List<string> names) => names.Count switch
    {
        1 => names[0],
        <= 3 => $"{string.Join(", ", names[..^1])} and {names[^1]}",
        _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
    };
}

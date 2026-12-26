using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Plans;

namespace Peekbus.Features.Removed;

public sealed record RemovedBatch(KeptBatch Batch, BusEntity? Target, string Place, string What, string When, string Kept, string Effect)
{
    public bool MaySend => Target is not null && Batch.Left > 0;
    public string SendName => $"Send again, {What} from {Place}";
    public string DeleteName => $"Delete the copy of {What} from {Place}";

    public static RemovedBatch From(KeptBatch batch, IReadOnlyList<BusEntity> entities, DateTimeOffset now)
    {
        var kept = $"Kept until {batch.Until.ToLocalTime().ToString("d MMMM", CultureInfo.InvariantCulture)}";
        var when = Day(batch.When, now);
        if (batch.Header is not { } header) return new RemovedBatch(batch, null, "", "A copy that can’t be opened", when, kept, batch.Problem);
        var entity = header.Entity;
        var target = entities.Count == 0 ? entity : entities.FirstOrDefault(e => e.Kind == entity.Kind && e.Key == entity.Key);
        var kind = header.Shelf switch { Shelf.Active when header.Action == PlanAction.Delete => "deferred message", Shelf.Active => "active message", Shelf.NotDelivered => "undelivered message", _ => "dead letter" };
        var what = $"{batch.Saved:N0} {kind}{(batch.Saved == 1 ? "" : "s")} {(header.Action == PlanAction.Purge ? "purged" : "deleted")}";
        return new RemovedBatch(batch, target, entity.Key.Replace("/", " / "), what, when, kept, Effects(batch, entity, target, entities, now));
    }

    private static string Effects(KeptBatch batch, BusEntity entity, BusEntity? target, IReadOnlyList<BusEntity> entities, DateTimeOffset now)
    {
        var sent = batch.SentAt is { } time ? $"{(batch.Left == 0 ? "Sent" : $"{batch.Sent.Count:N0} sent")} again {Lower(Day(time, now))}." : "";
        if (batch.Left == 0) return sent;
        var place = target is null ? $"{(entity.Kind == EntityKind.Subscription ? "The subscription" : "The queue")} {entity.Name} is gone, so Peekbus can’t send {(batch.Left == 1 ? "this" : "these")}."
            : target.OnlyShelf == Shelf.DeadLetters ? $"Goes back to the queue {target.Name}."
            : target.Kind == EntityKind.Queue ? $"Goes to the queue {target.Name}, where your app gets {(batch.Left == 1 ? "it" : "them")}."
            : entities.Count(e => e.Kind == EntityKind.Subscription && e.Topic == target.Topic) is > 1 and var count ? $"Goes to the topic {target.Topic}. Its {count} subscriptions get a copy if their rules match."
            : $"Goes to the topic {target.Topic}, for every subscription whose rules match.";
        var unsure = batch.Unsure == 0 ? "" : batch.Unsure == batch.Saved ? $"Peekbus didn’t finish removing {(batch.Saved == 1 ? "it" : "them")}, so check for duplicates first." : $"Up to {batch.Unsure:N0} may still be there, so check for duplicates first.";
        return string.Join(" ", new[] { sent, place, unsure }.Where(t => t.Length > 0));
    }

    private static string Lower(string day) => day.StartsWith("Today", StringComparison.Ordinal) || day.StartsWith("Yesterday", StringComparison.Ordinal) ? char.ToLowerInvariant(day[0]) + day[1..] : $"on {day}";

    private static string Day(DateTimeOffset time, DateTimeOffset now)
    {
        var (then, today) = (time.ToLocalTime(), now.ToLocalTime());
        var day = (today.Date - then.Date).Days switch { 0 => "Today", 1 => "Yesterday", _ => then.ToString("dddd", CultureInfo.InvariantCulture) };
        return $"{day}, {then:HH:mm}";
    }
}

public sealed partial class RemovedViewModel(Copies copies, Func<IReadOnlyList<BusEntity>> entities, TimeProvider clock, Action<RemovedBatch> send, Action<RemovedBatch> delete, Action close) : ObservableObject
{
    private int _reads;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty), nameof(HasBatches))]
    private IReadOnlyList<RemovedBatch>? _batches;

    [ObservableProperty]
    private string _problem = "";

    public bool IsEmpty => Batches is { Count: 0 };
    public bool HasBatches => Batches is { Count: > 0 };

    public async Task Read()
    {
        var turn = ++_reads;
        try
        {
            var kept = await Task.Run(copies.List);
            if (turn != _reads) return;
            Problem = "";
            Batches = [.. kept.Select(b => RemovedBatch.From(b, entities(), clock.GetUtcNow()))];
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            if (turn == _reads) Problem = $"Peekbus couldn’t read the copies. {failure.Message}";
        }
    }

    [RelayCommand]
    private void Send(RemovedBatch batch) => send(batch);

    [RelayCommand]
    private void Delete(RemovedBatch batch) => delete(batch);

    [RelayCommand]
    public void Close() => close();
}

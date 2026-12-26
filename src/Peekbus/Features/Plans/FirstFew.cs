using Peekbus.Features.Bus;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Plans;

public sealed class FirstFew(IBus bus, BusEntity? place, IReadOnlyCollection<string> ids)
{
    public const int Count = 5;
    private const int MostRead = 2_000;
    private const string Unseen = "Peekbus can’t follow these messages. Check that your app handled them before you send the rest.";

    private readonly HashSet<string> _back = [];
    private readonly Dictionary<Shelf, long> _ends = [];
    private BusEntity? _place = ids.Distinct().Count() < ids.Count || ids.Contains("") ? null : place;
    private int _waiting = ids.Count;
    private bool _isPartial;

    public bool HasProblem => _back.Count > 0;
    public bool IsOver => _place is null || _waiting == 0 && !_isPartial;
    public bool IsFine => _place is not null && IsOver && !HasProblem;
    public string Text { get; private set; } = "";

    public async Task Prepare(CancellationToken cancel)
    {
        try
        {
            foreach (var shelf in new[] { Shelf.Active, Shelf.DeadLetters })
            {
                if (_place is null) break;
                if (await bus.PeekBack(_place, shelf, long.MaxValue, 1, cancel) is { } last) _ends[shelf] = last.Count > 0 ? last[^1].Sequence : 0;
                else _place = null;
            }
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            _place = null;
        }
        Text = _place is null ? Unseen : $"Looking for the {ids.Count} messages in {Plain.Show(_place.Name)}.";
    }

    public async Task Look(CancellationToken cancel)
    {
        if (_place is null) return;
        var name = Plain.Show(_place.Name);
        try
        {
            _isPartial = false;
            var waiting = await Find(_place, Shelf.Active, cancel);
            _back.UnionWith(await Find(_place, Shelf.DeadLetters, cancel));
            _waiting = waiting.Count(id => !_back.Contains(id));
            Text = string.Join(" ", new[]
            {
                _back.Count == 0 ? "" : _back.Count == ids.Count ? $"All {ids.Count} came back as dead letters." : $"{_back.Count} of {ids.Count} came back as dead letters.",
                _waiting > 0 ? $"{_waiting} of {ids.Count} {(_waiting == 1 ? "is" : "are")} still waiting in {name}." : "",
                _isPartial ? $"So many new messages arrived in {name} that Peekbus didn’t read them all." : "",
                _back.Count > 0 || _isPartial ? "" : _waiting > 0 ? "None came back so far." : $"None of the {ids.Count} is waiting in {name}, and none came back as a dead letter.",
            }.Where(t => t.Length > 0));
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            Text = $"Peekbus can’t read {name} right now. It tries again.";
        }
    }

    private async Task<HashSet<string>> Find(BusEntity entity, Shelf shelf, CancellationToken cancel)
    {
        var found = new HashSet<string>();
        var from = _ends[shelf] + 1;
        for (var read = 0; found.Count < ids.Count;)
        {
            if (read >= MostRead)
            {
                _isPartial = true;
                break;
            }
            var page = await bus.Peek(entity, shelf, from, IBus.QuickRead, cancel);
            if (page.Count == 0) break;
            found.UnionWith(page.Select(m => m.MessageId).Where(ids.Contains));
            read += page.Count;
            from = page[^1].Sequence + 1;
        }
        return found;
    }
}

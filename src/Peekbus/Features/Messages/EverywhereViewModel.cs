using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Messages;

public sealed record Hit(BusEntity Entity, Shelf Shelf, MessageRow Row)
{
    public string Place => Entity.Key.Replace("/", " / ");
    public bool IsDead => Shelf != Shelf.Active;
    public string ShelfText => Shelf switch { Shelf.Active => "Active", Shelf.NotDelivered => "Not delivered", _ => "Dead letters" };
    public string Spoken => $"{Place}, {ShelfText}, {Row.Spoken}";
}

public sealed partial class EverywhereViewModel(string text, IBus bus, Action<Hit> open, Action close) : ObservableObject
{
    private const int PageSize = 500;
    private const int LimitPerShelf = 20_000;
    private const int HitLimit = 1_000;

    private readonly CancellationTokenSource _searching = new();
    private int _scanned;
    private int _failed;
    private bool _wasCut;
    private int _skipped;
    private bool _isRabbit;

    [ObservableProperty]
    private string _status = "Searching";

    [ObservableProperty]
    private bool _isSearching = true;

    [ObservableProperty]
    private bool _foundNothing;

    [ObservableProperty]
    private Hit? _selected;

    public string Title => $"“{text}” everywhere";
    public string NothingText => _failed > 0 || _wasCut || _skipped > 0
        ? "Some places weren’t searched to the end, so it may still be there."
        : "No waiting or dead-lettered message has this text. Service Bus doesn’t keep messages that were already processed.".Replace("Service Bus", _isRabbit ? "RabbitMQ" : "Service Bus");
    public ObservableCollection<Hit> Hits { get; } = [];

    public async Task Search(IReadOnlyList<BusEntity> entities)
    {
        var shelves = entities.Where(e => e is { HoldsMessages: true, MayRead: true })
            .SelectMany(e => new[] { (Entity: e, Shelf: Shelf.DeadLetters), (Entity: e, Shelf: Shelf.NotDelivered), (Entity: e, Shelf: Shelf.Active) })
            .Where(p => p.Entity.Count(p.Shelf) > 0).OrderByDescending(p => p.Shelf).ToList();
        _skipped = entities.Count(e => e is { HoldsMessages: true, MayRead: false });
        _isRabbit = entities.Any(e => e.IsRabbit);
        var matches = new MessageFilter("", text).Compile();
        using var slots = new SemaphoreSlim(8);
        await Task.WhenAll(shelves.Select(p => Scan(p.Entity, p.Shelf, matches, slots)));
        IsSearching = false;
        OnPropertyChanged(nameof(NothingText));
        FoundNothing = Hits.Count == 0 && !_searching.IsCancellationRequested;
        ShowStatus();
    }

    private async Task Scan(BusEntity entity, Shelf shelf, Func<BusMessage, bool> matches, SemaphoreSlim slots)
    {
        try
        {
            await slots.WaitAsync(_searching.Token);
            try
            {
                long from = 0;
                for (var read = 0; Hits.Count < HitLimit;)
                {
                    var (page, found) = await Task.Run(async () =>
                    {
                        var messages = await bus.Peek(entity, shelf, from, PageSize, _searching.Token);
                        return (messages, messages.Where(matches).ToList());
                    }, _searching.Token);
                    foreach (var message in found) Hits.Add(new Hit(entity, shelf, new MessageRow(message)));
                    Selected ??= Hits.FirstOrDefault();
                    _scanned += page.Count;
                    read += page.Count;
                    ShowStatus();
                    if (page.Count < PageSize)
                    {
                        if (entity.IsRabbit && read < entity.Count(shelf)) break;
                        return;
                    }
                    from = page[^1].Sequence + 1;
                    if (read >= LimitPerShelf) break;
                }
                _wasCut = true;
            }
            finally
            {
                slots.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            _failed++;
        }
    }

    private void ShowStatus()
    {
        var found = Hits.Count == 1 ? "1 match" : $"{Hits.Count:N0} matches";
        Status = $"{found} in {_scanned:N0} messages{(IsSearching ? " so far" : "")}"
            + (_failed > 0 ? $". {_failed} {(_failed == 1 ? "place" : "places")} couldn’t be read." : "")
            + (_skipped > 0 ? $". Skipped {_skipped} {(_skipped == 1 ? "queue" : "queues")} that can’t be read safely." : "")
            + (_wasCut ? ". Stopped at the search limit, so there may be more." : "");
    }

    public void OpenSelected()
    {
        if (Selected is { } hit) open(hit);
    }

    [RelayCommand]
    public void Close()
    {
        _searching.Cancel();
        close();
    }
}

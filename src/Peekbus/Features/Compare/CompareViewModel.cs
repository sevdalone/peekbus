using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Compare;

public sealed partial class CompareViewModel(Connection left, IBus bus, IReadOnlyList<Connection> others, Func<Connection, IBus> open, Action close) : ObservableObject
{
    private CancellationTokenSource _reading = new();
    private Comparison? _found;

    [ObservableProperty]
    private string _filter = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasChosen), nameof(IsChoosing), nameof(OtherName))]
    private Connection? _other;

    [ObservableProperty]
    private IReadOnlyList<Difference> _rows = [];

    [ObservableProperty]
    private string _summary = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAnswer), nameof(IsSame), nameof(FiltersAll))]
    private bool _isReading;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAnswer), nameof(IsSame), nameof(FiltersAll))]
    private string _problem = "";

    public string Left => left.Name;
    public string OtherName => Other?.Name ?? "";
    public IReadOnlyList<Connection> Others => others;
    public bool HasOthers => others.Count > 0;
    public bool HasNoOthers => !HasOthers;
    public bool HasChosen => Other is not null;
    public bool IsChoosing => !HasChosen && HasOthers;
    public string NoOthersText => $"Add another {(left.IsRabbit ? "RabbitMQ" : "Service Bus")} connection first. Then you can compare it with {left.Name}.";
    public bool HasAnswer => !IsReading && Problem.Length == 0 && _found is not null;
    public bool IsSame => HasAnswer && _found!.Count == 0;
    public bool FiltersAll => HasAnswer && _found!.Count > 0 && Rows.Count == 0;
    public string SameText => _found is not { } found ? "" : $"{(found.Same == 1 ? "The only one has" : $"All {found.Same:N0} {(left.IsRabbit ? "queues, exchanges and bindings" : "queues, topics and subscriptions")} have")} the same settings in both.";

    partial void OnFilterChanged(string value) => Show();
    partial void OnOtherChanged(Connection? value) => _ = Read();

    private void Show()
    {
        Rows = _found?.Rows(Filter) ?? [];
        Summary = _found?.Summary ?? "";
        OnPropertyChanged(nameof(HasAnswer));
        OnPropertyChanged(nameof(IsSame));
        OnPropertyChanged(nameof(FiltersAll));
        OnPropertyChanged(nameof(SameText));
    }

    [RelayCommand]
    public async Task Read()
    {
        _reading.Cancel();
        if (Other is not { } other) return;
        var turn = _reading = new CancellationTokenSource();
        (_found, Problem, IsReading) = (null, "", true);
        Show();
        try
        {
            var found = await Task.Run(() => Compare(other, turn.Token), turn.Token);
            if (turn != _reading || turn.IsCancellationRequested) return;
            _found = found;
        }
        catch (Exception) when (turn.IsCancellationRequested)
        {
        }
        catch (Exception failure) when (Friendly.Expected(failure) || failure is OperationCanceledException or HttpRequestException)
        {
            Problem = Friendly.Explain(failure);
        }
        finally
        {
            if (turn == _reading)
            {
                IsReading = false;
                Show();
            }
        }
    }

    private async Task<Comparison> Compare(Connection other, CancellationToken cancel)
    {
        await using var second = open(other);
        var ours = Named(left.Name, bus.Describe(cancel));
        var theirs = Named(other.Name, second.Describe(cancel));
        await Task.WhenAll(ours, theirs);
        return Comparison.Between(await ours, await theirs, left.IsRabbit ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<IReadOnlyList<Described>> Named(string name, Task<IReadOnlyList<Described>> reading)
    {
        try
        {
            return await reading;
        }
        catch (Exception failure) when (Friendly.Expected(failure))
        {
            throw new InvalidOperationException($"{name}: {Friendly.Explain(failure)}");
        }
    }

    [RelayCommand]
    public void Close()
    {
        _reading.Cancel();
        close();
    }
}

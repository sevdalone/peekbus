using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Shell;

namespace Peekbus.Features.EntitySettings;

public sealed partial class EntitySettingsViewModel(IBus bus, Action close) : ObservableObject
{
    private CancellationTokenSource _reading = new();
    private BusEntity? _entity;

    [ObservableProperty]
    private string _title = "";

    [ObservableProperty]
    private string _place = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAnswer), nameof(HasRules), nameof(HasNoRules))]
    private OneDescribed? _found;

    [ObservableProperty]
    private bool _isReading;

    [ObservableProperty]
    private string _problem = "";

    public bool HasAnswer => Found is not null;
    public bool HasRules => Found is { Rules.Count: > 0 };
    public bool HasNoRules => Found is { RulesTitle.Length: > 0, Rules.Count: 0 };

    public Task Follow(BusEntity entity)
    {
        if (_entity?.Key == entity.Key && _entity.Kind == entity.Kind && Problem.Length == 0) return Task.CompletedTask;
        _entity = entity;
        return Read();
    }

    [RelayCommand]
    public async Task Read()
    {
        _reading.Cancel();
        if (_entity is not { } entity) return;
        var turn = _reading = new CancellationTokenSource();
        Title = Plain.Show(entity.ShortName);
        Place = Plain.Show(entity.Kind == EntityKind.Subscription ? $"subscription of {entity.Topic}" : entity.Kind == EntityKind.Queue ? "queue" : entity.IsRabbit ? "exchange" : "topic");
        (Found, Problem, IsReading) = (null, "", true);
        try
        {
            var found = await Task.Run(() => bus.DescribeOne(entity, turn.Token), turn.Token);
            if (turn == _reading && !turn.IsCancellationRequested) Found = found;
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
            if (turn == _reading) IsReading = false;
        }
    }

    [RelayCommand]
    public void Close()
    {
        _reading.Cancel();
        close();
    }
}

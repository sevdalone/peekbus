using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Peekbus.Features.Removed;

public sealed record RemovedBatch(string Place, string What, string When, string Kept, string Effect, bool IsSentAgain = false)
{
    public bool MaySend => !IsSentAgain;
    public string SendName => $"Send again, {What} from {Place}";
    public string DeleteName => $"Delete the copy of {What} from {Place}";
}

public sealed partial class RemovedViewModel(IReadOnlyList<RemovedBatch> batches, Action close) : ObservableObject
{
    public IReadOnlyList<RemovedBatch> Batches => batches;
    public bool IsEmpty => batches.Count == 0;
    public bool HasBatches => !IsEmpty;

    [ObservableProperty]
    private RemovedBatch? _selected = batches.Count > 0 ? batches[0] : null;

    [RelayCommand]
    private void Close() => close();
}

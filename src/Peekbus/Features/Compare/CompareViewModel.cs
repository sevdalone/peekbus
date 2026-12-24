using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Peekbus.Features.Compare;

public sealed record Difference(string Name, string Icon, string What, string Left, string Right, bool IsHeading = false, bool IsMissingLeft = false, bool IsMissingRight = false)
{
    public static Difference Heading(string name, int count) => new(name, "inbox", count.ToString("N0"), "", "", true);
    public bool IsRow => !IsHeading;
    public string Spoken => IsHeading ? $"{Name}, {What}" : $"{Name}, {What}: {Left}, {Right}";
}

public sealed partial class CompareViewModel(string left, IReadOnlyList<string> others, IReadOnlyList<Difference> rows, string summary, Action close) : ObservableObject
{
    [ObservableProperty]
    private string _filter = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasChosen), nameof(IsChoosing))]
    private string? _other = rows.Count > 0 ? others[0] : null;

    public string Left => left;
    public IReadOnlyList<string> Others => others;
    public IReadOnlyList<Difference> Rows => rows;
    public string Summary => summary;
    public bool HasChosen => Other is not null;
    public bool IsChoosing => !HasChosen;

    [RelayCommand]
    private void Close() => close();
}

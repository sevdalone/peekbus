using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;

namespace Peekbus.Features.Messages;

public sealed record SavedSearch(string Text, MessageField? Field, string Value, bool IsExact)
{
    private const int Longest = 2_000;

    public static SavedSearch Of(MessageFilter filter) => new(filter.Text.Trim(), filter.Error.Length > 0 || filter.IsBlank ? filter.Field : null, filter.Error, filter.IsBlank || filter.IsExactError);

    [JsonIgnore] public bool IsEmpty => Text.Length == 0 && Field is null;
    [JsonIgnore] public bool IsUsable => Text is { Length: <= Longest } && Value is { Length: <= Longest } && Field is null or { IsKnown: true } && (Value.Length > 0 || Field is not { IsError: true }) && !IsEmpty;
    [JsonIgnore] public MessageFilter Filter => new(Value, Text, IsExact) { Field = Field ?? MessageField.Error, IsBlank = Field is not null && Value.Length == 0 };
    [JsonIgnore] public string Label => string.Join(" and ", new[] { Text.Length > 0 ? $"“{Plain.Show(Text)}”" : "", FieldLabel }.Where(part => part.Length > 0));

    private string FieldLabel => Field is null ? "" : Value.Length == 0 ? $"no {Field.Label}" : $"{Field.Label} {(IsExact ? "is" : "has")} {Plain.Show(Value)}";
}

public sealed class SavedSearches(ConnectionStore? store = null, Connection? connection = null)
{
    public const int Most = 30;
    private List<SavedSearch> _all = store is null || connection is null ? [] : store.Searches(connection);

    public IReadOnlyList<SavedSearch> All => _all;
    public bool IsFull => _all.Count >= Most;

    public bool Add(SavedSearch search) => _all.Contains(search) || !IsFull && Keep([search, .. _all]);

    public bool Remove(SavedSearch search) => Keep([.. _all.Where(s => s != search)]);

    private bool Keep(List<SavedSearch> all)
    {
        if (store is not null && connection is not null && !store.KeepSearches(connection, all)) return false;
        _all = all;
        return true;
    }
}

public sealed partial class SavedSearchPicker(SavedSearches saved, SavedSearch current, Func<SavedSearch, Task> use) : ObservableObject
{
    [ObservableProperty]
    private string _problem = "";

    public IReadOnlyList<SavedSearch> Items => saved.All;
    public bool HasItems => Items.Count > 0;
    public bool MaySave => current.IsUsable && !saved.IsFull && !Items.Contains(current);
    public string CurrentLabel => current.Label;
    public string Hint => MaySave ? "" : current.IsEmpty ? "Type a search or choose a group. Then you can save it here."
        : Items.Contains(current) ? "The search you see now is saved." : saved.IsFull ? $"You can save up to {SavedSearches.Most} searches. Remove one to save another." : "This search is too long to save.";

    [RelayCommand]
    private void Save() => Show(saved.Add(current));

    [RelayCommand]
    private void Remove(SavedSearch search) => Show(saved.Remove(search));

    [RelayCommand]
    private Task Use(SavedSearch search) => use(search);

    private void Show(bool isKept)
    {
        Problem = isKept ? "" : "Peekbus couldn’t write to its folder, so nothing changed.";
        OnPropertyChanged(nameof(Items));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(MaySave));
        OnPropertyChanged(nameof(Hint));
    }
}

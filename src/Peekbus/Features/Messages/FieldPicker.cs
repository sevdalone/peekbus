using CommunityToolkit.Mvvm.ComponentModel;

namespace Peekbus.Features.Messages;

public sealed partial class FieldChoice(MessageField source, string label) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Spoken))]
    private bool _isOn;

    [ObservableProperty]
    private bool _mayPick = true;

    public MessageField Field => source;
    public string Label => label;
    public string Note => source.Note;
    public string Spoken => $"{label}{(Note.Length > 0 ? $", {Note}" : "")}{(IsOn ? ", chosen" : "")}";
}

public sealed partial class FieldPicker(string title, string hint, bool picksOne, Action<FieldChoice> pick) : ObservableObject
{
    private IReadOnlyList<FieldChoice> _all = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsMissing))]
    private IReadOnlyList<FieldChoice> _choices = [];

    [ObservableProperty]
    private FieldChoice? _selected;

    [ObservableProperty]
    private string _search = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsMissing))]
    private bool _isReading = true;

    [ObservableProperty]
    private string _hint = hint;

    [ObservableProperty]
    private bool _isTight;

    public string Title => title;
    public bool PicksOne => picksOne;
    public bool IsMissing => !IsReading && Choices.Count == 0;

    public void Offer(IReadOnlyList<FieldChoice> choices)
    {
        _all = choices;
        IsReading = false;
        Filter();
    }

    partial void OnSearchChanged(string value) => Filter();

    private void Filter()
    {
        var text = Search.Trim();
        Choices = [.. _all.Where(c => c.Label.Contains(text, StringComparison.OrdinalIgnoreCase))];
        Selected = Choices.FirstOrDefault(c => c.IsOn && text.Length == 0) ?? Choices.FirstOrDefault();
    }

    public void Move(int by)
    {
        if (Choices.Count == 0) return;
        var at = Selected is { } now ? Choices.ToList().IndexOf(now) : -1;
        Selected = Choices[Math.Clamp(at + by, 0, Choices.Count - 1)];
    }

    public void Pick(FieldChoice? choice)
    {
        if (choice is { MayPick: true }) pick(choice);
    }

    public void Mark(Func<FieldChoice, bool> isOn, Func<FieldChoice, bool> mayPick)
    {
        foreach (var choice in _all) (choice.IsOn, choice.MayPick) = (isOn(choice), mayPick(choice));
    }
}

using CommunityToolkit.Mvvm.ComponentModel;

namespace Peekbus.Features.Commands;

public sealed partial class CommandBarViewModel(Func<CommandContext> context, Action<Intent> run) : ObservableObject
{
    [ObservableProperty]
    private string _text = "";

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private IReadOnlyList<Suggestion> _suggestions = [];

    [ObservableProperty]
    private Suggestion? _selected;

    [ObservableProperty]
    private bool _foundNothing;

    partial void OnTextChanged(string value)
    {
        if (IsOpen) Update();
    }

    public void Open()
    {
        IsOpen = true;
        Update();
    }

    public void Close()
    {
        IsOpen = false;
        Text = "";
    }

    public void Move(int step)
    {
        if (Suggestions.Count == 0) return;
        var index = Selected is null ? -1 : Suggestions.ToList().IndexOf(Selected);
        Selected = Suggestions[(index + step + Suggestions.Count) % Suggestions.Count];
    }

    public void RunSelected()
    {
        if (Selected is { } suggestion) Run(suggestion);
    }

    public void Run(Suggestion suggestion)
    {
        Close();
        run(suggestion.Intent);
    }

    private void Update()
    {
        Suggestions = IntentParser.Suggest(Text, context());
        Selected = Suggestions.FirstOrDefault();
        FoundNothing = Suggestions.Count == 0;
    }
}

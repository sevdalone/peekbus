using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Messages;

namespace Peekbus.Features.Export;

public sealed record ExportResult(string Text, string File = "", bool IsProblem = false)
{
    public bool IsDone => File.Length > 0;
    public bool IsOver => IsDone || IsProblem;
}

public sealed partial class ExportViewModel : ObservableObject
{
    private readonly MessagesViewModel _messages;
    private readonly TimeProvider _clock;

    public ExportViewModel(MessagesViewModel messages, TimeProvider clock)
    {
        _messages = messages;
        _clock = clock;
        messages.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is not (nameof(MessagesViewModel.CheckedCount) or nameof(MessagesViewModel.ShownText) or nameof(MessagesViewModel.HasMore) or nameof(MessagesViewModel.IsLoadingRest))) return;
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Limits));
        };
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasResult))]
    private ExportResult? _result;

    public bool HasResult => Result is not null;
    public string Title => _messages.HasChecked ? $"Export {Count(_messages.CheckedCount, "selected message")}" : $"Export {Count(_messages.Rows.Count, "message")}";
    public string Limits
    {
        get
        {
            var rows = Rows();
            var cut = rows.Count(r => r.Message.IsCut);
            return string.Join(' ', new[]
            {
                _messages.NotLoaded(rows.Count == _messages.Rows.Count),
                rows.Any(r => r.IsEdited) ? "Your edits aren’t included, only the original messages." : "",
                cut == 0 ? "" : $"{(cut == 1 ? "1 body is" : $"{cut:N0} bodies are")} too long for Peekbus to read whole, so the file holds only the beginning.",
            }.Where(t => t.Length > 0));
        }
    }

    private IReadOnlyList<MessageRow> Rows() => _messages.HasChecked ? [.. _messages.Rows.Where(r => r.IsChecked)] : _messages.Rows;

    public IReadOnlyList<BusMessage> Chosen() => [.. Rows().Select(r => r.Message)];

    public string SuggestName()
    {
        var name = string.Concat((_messages.Entity?.Key ?? "messages").Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-')).Trim('.', '-');
        return $"{(name.Length == 0 ? "messages" : name[..Math.Min(name.Length, 80)])}-{(_messages.Shelf switch { Shelf.Active => "active", Shelf.NotDelivered => "not-delivered", _ => "dead-letters" })}-{_clock.GetLocalNow():yyyy-MM-dd-HHmm}";
    }

    public async Task Save(string path, ExportFormat format, IReadOnlyList<BusMessage> messages)
    {
        if (Result is { IsOver: false }) return;
        Result = new ExportResult($"Exporting {Count(messages.Count, "message")}");
        try
        {
            await Task.Run(() => MessageExport.Save(path, format, messages));
            Result = new ExportResult($"Exported {Count(messages.Count, "message")} to {Path.GetFileName(path)}", path);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Refuse($"Peekbus couldn’t write {Path.GetFileName(path)}. {(failure is UnauthorizedAccessException ? "You may not write to that folder, so choose another one." : "Check that the folder still exists and the disk has room, then export again.")}");
        }
    }

    public void Refuse(string problem) => Result = new ExportResult(problem, "", true);

    [RelayCommand]
    public void Dismiss()
    {
        if (Result is { IsOver: true }) Result = null;
    }

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";
}

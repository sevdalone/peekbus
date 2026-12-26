using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Messages;

public sealed record Fact(string Name, string Value, bool IsData, bool IsError);

public sealed partial class InspectorViewModel : ObservableObject
{
    private const int FormattingLimit = 1024 * 1024;

    private readonly MessagesViewModel _messages;
    private string _original = "";
    private bool _isShowing;
    private bool _isPreview;

    public InspectorViewModel(MessagesViewModel messages)
    {
        _messages = messages;
        Document = new TextDocument();
        Document.TextChanged += (_, _) => OnEdited();
        messages.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MessagesViewModel.Selected) && !_isPreview) Show(messages.Selected?.Message);
            if (change.PropertyName is nameof(MessagesViewModel.CanChange) or nameof(MessagesViewModel.Bulk)) UpdateEditable();
        };
        messages.BulkApplied += ShowAgain;
    }

    public TextDocument Document { get; }
    public HashSet<int> ChangedLines { get; } = [];
    public event Action? ChangesShown;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMessage), nameof(Title), nameof(SequenceText), nameof(PropertiesText), nameof(CanCopy))]
    private BusMessage? _message;

    [ObservableProperty]
    private IReadOnlyList<Fact> _facts = [];

    [ObservableProperty]
    private IReadOnlyList<MessageProperty> _properties = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsShowingProperties))]
    private bool _isShowingBody = true;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(MayDiscard))]
    private bool _isEditable;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasEdits), nameof(MayDiscard))]
    private string _editText = "";

    [ObservableProperty]
    private bool _isBroken;

    public bool HasMessage => Message is not null;
    public bool HasEdits => EditText.Length > 0;
    public bool MayDiscard => HasEdits && (IsEditable || Properties.Any(p => p.IsEdited) && _messages.Bulk is null);
    public bool IsShowingProperties => !IsShowingBody;
    public string Title => Message is null ? "" : Message.Subject.Length > 0 ? Message.Subject : "(no subject)";
    public string SequenceText => Message?.Sequence.ToString() ?? "";
    public bool CanCopy => Message is { IsEditable: true };
    public string PropertiesText => (Message?.Properties.Count ?? 0).ToString();

    [RelayCommand]
    private void ShowBody() => IsShowingBody = true;

    [RelayCommand]
    private void ShowProperties() => IsShowingBody = false;

    [RelayCommand]
    private void DiscardEdits()
    {
        if (Message is null) return;
        _messages.ForgetProperties(Message.Key);
        Document.Text = _original;
        CompareLines();
    }

    private void UpdateEditable() => IsEditable = !_isPreview && Message is { IsEditable: true } message && _messages.Bulk is null && _messages.MayChange(message);

    public void Preview(BusMessage message, string entity)
    {
        _isPreview = true;
        Message = null;
        Show(message);
        Facts = [new Fact("Found in", entity.Replace("/", " / "), false, false), .. Facts];
    }

    public void EndPreview()
    {
        if (!_isPreview) return;
        _isPreview = false;
        Message = null;
        Show(_messages.Selected?.Message);
    }

    private void ShowAgain()
    {
        if (_isPreview || Message is not { } message) return;
        CompareLines();
        if (Document.Text == (_messages.EditOf(message.Key) ?? _original)) return;
        Message = null;
        Show(message);
    }

    private void Show(BusMessage? message)
    {
        if (message is not null && Message?.Key == message.Key && _messages.EditOf(message.Key) is not null) return;
        _isShowing = true;
        Message = message;
        _original = message is null ? "" : Format(message);
        Document.Text = message is not null && !_isPreview ? _messages.EditOf(message.Key) ?? _original : _original;
        Document.UndoStack.ClearAll();
        _isShowing = false;
        Facts = message is null ? [] : [.. Describe(message).Where(f => f.Value.Length > 0)];
        UpdateEditable();
        CompareLines();
    }

    private void OnEdited()
    {
        if (_isShowing || Message is null) return;
        var text = Document.Text;
        _messages.Edit(Message.Key, text == _original ? null : text);
        CompareLines();
    }

    private void CompareLines()
    {
        ChangedLines.Clear();
        Properties = Message is null ? [] : _isPreview ? Message.Properties : _messages.PropertiesOf(Message);
        var changed = Properties.Count(p => p.IsEdited);
        if (Message is not null && !_isPreview && _messages.EditOf(Message.Key) is not null)
            foreach (var line in LineChanges.Between(_original, Document.Text)) ChangedLines.Add(line);
        EditText = Message is null || _isPreview || _messages.WholeEditOf(Message.Key) is null ? ""
            : _messages.EditOf(Message.Key) is null ? changed == 1 ? "1 property changed" : $"{changed} properties changed"
            : BrokeJson(_original, Document.Text) ? "Not valid JSON"
            : (ChangedLines.Count, changed) switch
            {
                (0, 0) => "Lines removed", (1, 0) => "1 line changed", (var lines, 0) => $"{lines} lines changed",
                var (lines, properties) => $"{Math.Max(1, lines)} {(lines > 1 ? "lines" : "line")}, {properties} {(properties == 1 ? "property" : "properties")} changed",
            };
        IsBroken = EditText == "Not valid JSON";
        ChangesShown?.Invoke();
    }

    internal static IEnumerable<Fact> Describe(BusMessage message)
    {
        yield return new Fact("Error", message.DeadLetterReason.Length > 0 ? message.Error : "", false, true);
        yield return new Fact("Reason", message.DeadLetterReason != message.Error ? message.DeadLetterReason : "", false, false);
        yield return new Fact("Description", message.DeadLetterDescription, false, false);
        yield return new Fact("Was going to", message.GoingTo, true, false);
        if (message.IsDeferred) yield return new Fact("State", "Deferred. An app set it aside to pick up later by its sequence number", false, false);
        if (message.ScheduledFor is { } time) yield return new Fact("Scheduled", $"{time.ToLocalTime():MMM d, HH:mm:ss}, not delivered yet", false, false);
        else if (message.IsTimed) yield return new Fact(message.RoutingKey.Length + message.Exchange.Length == 0 ? "Enqueued" : message.DeadLetterReason.Length > 0 ? "Failed" : "Sent", $"{message.Enqueued.ToLocalTime():MMM d, HH:mm:ss}, {Ago(DateTimeOffset.Now - message.Enqueued)}", false, false);
        if (message.IsCut) yield return new Fact("Body", $"Only the first {message.Body.Length / 1024} KB of {message.FullSize / 1024:N0} KB is shown", false, false);
        else if (message.IsPacked) yield return new Fact("Body", $"Compressed with gzip, {Bytes(message.PackedSize)} for {Bytes(message.Body.Length)}", false, false);
        else if (Packed.Is(message.Body.Span)) yield return new Fact("Body", "Compressed with gzip. Peekbus can’t show it, because it is too large or not text", false, false);
        yield return new Fact("Exchange", message.Exchange, true, false);
        yield return new Fact("Routing key", message.RoutingKey, true, false);
        yield return new Fact("Message ID", message.MessageId, true, false);
        yield return new Fact("Correlation", message.CorrelationId, true, false);
        yield return new Fact("Session", message.SessionId, true, false);
        yield return new Fact("Type", message.ContentType, true, false);
        yield return new Fact("Reply to", message.ReplyToSessionId.Length > 0 ? $"{message.ReplyTo}, session {message.ReplyToSessionId}" : message.ReplyTo, true, false);
        yield return new Fact("To", message.To, true, false);
    }

    private static string Bytes(long size) => size < 1024 ? $"{size} bytes" : $"{size / 1024.0:N1} KB";

    internal static string Ago(TimeSpan age) => age switch
    {
        { TotalMinutes: < 1 } => "just now",
        { TotalMinutes: < 60 } => Unit((int)age.TotalMinutes, "minute"),
        { TotalHours: < 48 } => Unit((int)age.TotalHours, "hour"),
        _ => Unit((int)age.TotalDays, "day"),
    };

    private static string Unit(int count, string unit) => $"{count} {unit}{(count == 1 ? "" : "s")} ago";

    internal static bool BrokeJson(string original, string edited) => IsJson(original) && !IsJson(edited);

    private static bool IsJson(string text)
    {
        if (text.AsSpan().TrimStart() is not ['{' or '[', ..]) return false;
        try
        {
            using var json = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string Format(BusMessage message)
    {
        return message.IsEditable || message.FullSize > 0 && !message.IsCut ? Indent(message.Body) ?? message.Text : message.Text;
    }

    internal static string? Indent(ReadOnlyMemory<byte> body)
    {
        if (body.Length is 0 or > FormattingLimit) return null;
        try
        {
            using var json = JsonDocument.Parse(body);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                json.WriteTo(writer);
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).ReplaceLineEndings("\n");
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

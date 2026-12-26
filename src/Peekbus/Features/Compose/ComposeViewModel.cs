using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Messages;
using Peekbus.Features.Plans;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Compose;

public sealed record Departure(string Number, string Time, string Day)
{
    public bool IsGap => Number.Length == 0;
    public bool IsSlot => !IsGap;
}

public sealed record PendingRun(ScheduledRun Run, string Title, string Detail);

public sealed partial class ComposeViewModel : ObservableObject
{
    private const int CheckedSize = 1024 * 1024;
    private const int LongestId = 128;
    private const int LongestRabbitId = 255;
    private static readonly HashSet<string> Carried = ["app_id", "priority"];
    private const int MostDepartures = 6;
    private const int RepeatGuard = 400;

    private static readonly HashSet<string> Written =
    [
        nameof(RoutingKey), nameof(Subject), nameof(MessageId), nameof(SessionId), nameof(CorrelationId), nameof(ContentType), nameof(ReplyTo), nameof(ReplyToSessionId), nameof(To),
        nameof(IsLater), nameof(When), nameof(Repeats), nameof(StepText), nameof(UnitIndex), nameof(CountText),
    ];

    private readonly IBus _bus;
    private readonly WriteLock _writeLock;
    private readonly ScheduledRuns _runs;
    private readonly TimeProvider _clock;
    private readonly string _place;
    private CancellationTokenSource _running = new();
    private IReadOnlyList<BusEntity> _entities = [];
    private BusMessage? _original;
    private string _originalText = "";
    private DateTimeOffset? _start;
    private Timetable? _timetable;
    private bool _isFilling;
    private long _ignoreUntil;

    [ObservableProperty]
    private bool _isProduction;

    public ComposeViewModel(string place, BusEntity target, IBus bus, WriteLock writeLock, ScheduledRuns runs, TimeProvider clock)
    {
        (_place, Target, _bus, _writeLock, _runs, _clock) = (place, target, bus, writeLock, runs, clock);
        Document.TextChanged += (_, _) => Changed();
        PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(When)) ReadWhen();
            if (change.PropertyName is { } name && Written.Contains(name)) Changed();
        };
        Fill(null, "");
    }

    [ObservableProperty]
    private BusEntity _target;

    [ObservableProperty]
    private string _subject = "";

    [ObservableProperty]
    private string _routingKey = "";

    [ObservableProperty]
    private string _messageId = "";

    [ObservableProperty]
    private string _sessionId = "";

    [ObservableProperty]
    private string _correlationId = "";

    [ObservableProperty]
    private string _contentType = "";

    [ObservableProperty]
    private string _replyTo = "";

    [ObservableProperty]
    private string _replyToSessionId = "";

    [ObservableProperty]
    private string _to = "";

    [ObservableProperty]
    private bool _showsMore;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsNow))]
    private bool _isLater;

    [ObservableProperty]
    private string _when = "";

    [ObservableProperty]
    private string _whenResult = "";

    [ObservableProperty]
    private string _whenError = "";

    [ObservableProperty]
    private bool _repeats;

    [ObservableProperty]
    private string _stepText = "5";

    [ObservableProperty]
    private int _unitIndex = (int)Interval.Minutes;

    [ObservableProperty]
    private string _countText = "10";

    [ObservableProperty]
    private string _repeatError = "";

    [ObservableProperty]
    private string _sessionError = "";

    [ObservableProperty]
    private string _idError = "";

    [ObservableProperty]
    private string _bodyNote = "";

    [ObservableProperty]
    private bool _isBroken;

    [ObservableProperty]
    private IReadOnlyList<Departure> _departures = [];

    [ObservableProperty]
    private IReadOnlyList<PlanStep> _steps = [];

    [ObservableProperty]
    private string _caution = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPending))]
    private IReadOnlyList<PendingRun> _pending = [];

    [ObservableProperty]
    private string _pendingProblem = "";

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsReviewing), nameof(IsWritable), nameof(IsBodyWritable)), NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(StartOverCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _progressText = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDone), nameof(IsReviewing), nameof(Title)), NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private string _resultTitle = "";

    [ObservableProperty]
    private string _resultText = "";

    [ObservableProperty]
    private bool _isClean;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBodyWritable))]
    private bool _isBinary;

    public TextDocument Document { get; } = new();
    public ObservableCollection<PropertyRow> Properties { get; } = [];
    public bool IsRabbit => Target.IsRabbit;
    public bool IsServiceBus => !IsRabbit;
    public bool NeedsRoutingKey => IsRabbit && Target.Kind == EntityKind.Topic;
    public string SubjectLabel => IsRabbit ? "Type" : "Subject";
    public string PropertiesLabel => IsRabbit ? "Headers" : "Properties";
    public string AddPropertyLabel => IsRabbit ? "Add header" : "Add property";
    public string KeyHint => !NeedsRoutingKey ? "" : Target.QueueType == "fanout" ? "This exchange ignores the routing key." : Target.QueueType == "headers" ? "This exchange looks at the headers, not at the routing key."
        : Bindings.Select(b => b.BindingKey).Where(k => k.Length > 0).Distinct().ToList() is { Count: > 0 } keys ? $"Bound here: {ActionPlan.Join(keys)}" : "";
    private IEnumerable<BusEntity> Bindings => _entities.Where(e => e.Kind == EntityKind.Subscription && e.Topic == Target.Name);
    private int IdLimit => IsRabbit ? LongestRabbitId : LongestId;
    public string Heading => $"Message to {Target.ShortName}";
    public bool NeedsFixing => SessionError.Length > 0 || IdError.Length > 0 || Properties.Any(p => p.Error.Length > 0);
    public string Place => $"in {_place}";
    public bool IsNow => !IsLater;
    public bool IsDone => ResultTitle.Length > 0;
    public bool IsReviewing => !IsRunning && !IsDone;
    public bool IsWritable => !IsRunning;
    public bool IsBodyWritable => !IsRunning && !IsBinary;
    public bool IsLocked => !_writeLock.IsOpen;
    public bool ShowsOff => _writeLock.IsBarred;
    public bool HasPending => Pending.Count > 0;
    public int Count => Repeats && RepeatError.Length == 0 ? Whole(CountText) : 1;
    public string Title => IsDone ? ResultTitle : SendLabel;
    public string SendLabel => IsLater || Repeats ? $"Schedule {ActionPlan.Messages(Count)}" : "Send 1 message";
    public string RunLabel => IsLocked ? _writeLock.UnlockLabel : SendLabel;
    public string RunIcon => IsLocked ? _writeLock.UnlockIcon : "send";
    public string CancelLabel => _writeLock.IsBarred ? _writeLock.UnlockLabel : IsLocked ? "Unlock to cancel" : "Cancel these";
    public bool NumbersIds => Repeats && MessageId.Trim().Length > 0;

    public event Action? Closed;
    public event Action? Unlocked;
    public event Action? SettingsAsked;
    public event Action? Sent;

    public void Show(IReadOnlyList<BusEntity> entities)
    {
        _entities = entities;
        if (entities.FirstOrDefault(e => e.Kind == Target.Kind && e.Name == Target.Name) is { } updated) Target = updated;
        OnPropertyChanged(nameof(KeyHint));
        Check();
    }

    public void Copy(BusMessage message, string? edited)
    {
        Fill(message, edited ?? InspectorViewModel.Format(message));
        _originalText = InspectorViewModel.Format(message);
        Check();
    }

    private void Fill(BusMessage? message, string text)
    {
        _isFilling = true;
        (_original, _originalText) = (message, text);
        IsBinary = message is not null && !IsText(message.Body);
        Document.Text = text;
        Document.UndoStack.ClearAll();
        Subject = message is { IsSubjectOwn: true } ? message.Subject : "";
        RoutingKey = "";
        MessageId = "";
        SessionId = message?.SessionId ?? "";
        CorrelationId = message?.CorrelationId ?? "";
        ContentType = message?.ContentType ?? "application/json";
        ReplyTo = message?.ReplyTo ?? "";
        ReplyToSessionId = message?.ReplyToSessionId ?? "";
        To = message?.To ?? "";
        ShowsMore = ReplyTo.Length + ReplyToSessionId.Length + To.Length > 0;
        foreach (var row in Properties) row.PropertyChanged -= OnPropertyEdited;
        Properties.Clear();
        foreach (var property in message?.Properties.Where(p => p.IsOwn) ?? []) Add(new PropertyRow(property));
        (IsLater, When, Repeats) = (false, "", false);
        ResultTitle = "";
        IsDirty = false;
        _isFilling = false;
        Check();
    }

    private static bool IsText(ReadOnlyMemory<byte> body)
    {
        try
        {
            _ = new UTF8Encoding(false, true).GetCharCount(body.Span);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private void Add(PropertyRow row)
    {
        row.PropertyChanged += OnPropertyEdited;
        Properties.Add(row);
    }

    private void OnPropertyEdited(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName != nameof(PropertyRow.Error)) Changed();
    }

    [RelayCommand]
    private void AddProperty() => Add(new PropertyRow());

    [RelayCommand]
    private void RemoveProperty(PropertyRow row)
    {
        row.PropertyChanged -= OnPropertyEdited;
        Properties.Remove(row);
        Changed();
    }

    [RelayCommand]
    private void ToggleMore() => ShowsMore = !ShowsMore;

    [RelayCommand]
    private void Suggest(string when) => When = when;

    [RelayCommand]
    private void Format()
    {
        if (IsBodyWritable && InspectorViewModel.Indent(Encoding.UTF8.GetBytes(Document.Text)) is { } formatted && formatted != Document.Text) Document.Text = formatted;
    }

    [RelayCommand(CanExecute = nameof(IsWritable))]
    private void StartOver() => Fill(null, "");

    private void Changed()
    {
        if (_isFilling) return;
        IsDirty = true;
        ResultTitle = "";
        Check();
    }

    private void ReadWhen() => _start = WhenText.Read(When, _clock.GetUtcNow(), _clock.LocalTimeZone);

    private void Check()
    {
        CheckBody();
        CheckFields();
        CheckTimes();
        ShowSteps();
        ShowPending();
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SendLabel));
        OnPropertyChanged(nameof(RunLabel));
        OnPropertyChanged(nameof(NumbersIds));
        OnPropertyChanged(nameof(NeedsFixing));
        RunCommand.NotifyCanExecuteChanged();
    }

    private void CheckBody()
    {
        IsBroken = false;
        BodyNote = IsBinary ? "Not text, so it goes out unchanged" : _original is { IsPacked: true } ? "Goes out compressed, like the original" : "";
        if (IsBinary || Document.TextLength is 0 or > CheckedSize) return;
        var text = Document.Text;
        if (!ContentType.Contains("json", StringComparison.OrdinalIgnoreCase) && text.AsSpan().TrimStart() is not ['{' or '[', ..]) return;
        try
        {
            using var json = JsonDocument.Parse(text);
            BodyNote = _original is { IsPacked: true } ? "Valid JSON, goes out compressed like the original" : "Valid JSON";
        }
        catch (JsonException broken)
        {
            (BodyNote, IsBroken) = ($"Not valid JSON, line {(broken.LineNumber ?? 0) + 1}", true);
        }
    }

    private void CheckFields()
    {
        SessionError = SessionId.Trim().Length > LongestId ? $"Use up to {LongestId} characters"
            : Target.RequiresSession && SessionId.Trim().Length == 0 ? $"{Target.ShortName} only takes messages with a session ID" : "";
        IdError = MessageId.Trim().Length > IdLimit - (Repeats ? 5 : 0) ? $"Use up to {IdLimit - (Repeats ? 5 : 0)} characters" : "";
        foreach (var row in Properties)
        {
            row.Error = row.Check(Properties);
            if (IsRabbit && row.Error.Length == 0 && Rabbit.RabbitMessages.IsAdded(row.Name.Trim())) row.Error = "RabbitMQ uses this name itself";
        }
    }

    private void CheckTimes()
    {
        var now = _clock.GetUtcNow();
        var start = IsLater ? _start : null;
        WhenError = !IsLater || When.Trim().Length == 0 ? ""
            : start is null ? "Try “14:30”, “tomorrow 09:00” or “in 20 minutes”"
            : start <= now ? "That time has passed" : "";
        WhenResult = start is { } time && WhenError.Length == 0 ? $"{Day(time, now)} at {Clock(time, time.Second != 0)}, {In(time - now)}" : "";
        var (step, count) = (Whole(StepText), Whole(CountText));
        RepeatError = !Repeats ? ""
            : step is < 1 or > Timetable.LongestStep ? $"Use an interval from 1 to {Timetable.LongestStep:N0}"
            : count is < 2 or > Timetable.MostMessages ? $"Send 2 to {Timetable.MostMessages:N0} messages in total"
            : new Timetable(start, step, (Interval)UnitIndex, count).IsTooLong ? "The last one would be over a year away" : "";
        var isKnown = RepeatError.Length == 0 && (!IsLater || start > now);
        _timetable = !isKnown ? null : Repeats ? new Timetable(start, step, (Interval)UnitIndex, count) : Timetable.Once(start);
        Departures = _timetable is { Count: > 1 } table ? Shorten(table.Times(now, _clock.LocalTimeZone), now, table.Unit == Interval.Seconds) : [];
    }

    private static int Whole(string text) => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private IReadOnlyList<Departure> Shorten(IReadOnlyList<DateTimeOffset?> times, DateTimeOffset now, bool withSeconds)
    {
        Departure Slot(int i) => times[i] is { } time
            ? new Departure($"{i + 1}", Clock(time, withSeconds || time.Second != 0 && IsLater), Day(time, now))
            : new Departure($"{i + 1}", "Now", "");
        if (times.Count <= MostDepartures) return [.. Enumerable.Range(0, times.Count).Select(Slot)];
        return [.. Enumerable.Range(0, MostDepartures - 2).Select(Slot), new Departure("", $"{times.Count - MostDepartures + 1:N0} more", ""), Slot(times.Count - 1)];
    }

    private string Clock(DateTimeOffset time, bool withSeconds) =>
        TimeZoneInfo.ConvertTime(time, _clock.LocalTimeZone).ToString(withSeconds ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture);

    private string Day(DateTimeOffset time, DateTimeOffset now)
    {
        var (day, today) = (TimeZoneInfo.ConvertTime(time, _clock.LocalTimeZone).Date, TimeZoneInfo.ConvertTime(now, _clock.LocalTimeZone).Date);
        return day == today ? "Today" : day == today.AddDays(1) ? "Tomorrow" : day.ToString(day.Year == today.Year ? "ddd, MMM d" : "ddd, MMM d yyyy", CultureInfo.InvariantCulture);
    }

    internal static string In(TimeSpan wait)
    {
        static string Unit(long count, string unit) => $"{count} {unit}{(count == 1 ? "" : "s")}";
        var minutes = (long)Math.Round(wait.TotalMinutes);
        return wait.TotalSeconds < 60 ? "in under a minute"
            : minutes < 60 ? $"in {Unit(minutes, "minute")}"
            : minutes < 48 * 60 ? $"in {Unit(minutes / 60, "hour")}{(minutes % 60 > 0 ? $" {Unit(minutes % 60, "minute")}" : "")}"
            : $"in {Unit((long)wait.TotalDays, "day")}";
    }

    private void ShowSteps()
    {
        var each = ActionPlan.Messages(Count);
        if (Target.Kind == EntityKind.Queue)
        {
            Steps = Target.Forwards
                ? [new PlanStep(Target.Name, "queue, forwards everything it gets", each), new PlanStep(Target.ForwardsTo, "receives the messages", "")]
                : [new PlanStep(Target.Name, "queue", each)];
        }
        else if (IsRabbit)
        {
            var exchange = new PlanStep(Target.Name, $"{Target.QueueType} exchange, passes it on".TrimStart(), each);
            var takers = Takers(true);
            var maybe = Takers(null);
            Steps = [exchange,
                .. takers.Count == 0 ? Array.Empty<PlanStep>() : [new PlanStep(ActionPlan.Join(takers), takers.Count == 1 ? "gets a copy" : "each get a copy", "")],
                .. maybe.Count == 0 ? Array.Empty<PlanStep>() : [new PlanStep(ActionPlan.Join(maybe), $"{(maybe.Count == 1 ? "gets" : "get")} a copy if the headers match", "")]];
        }
        else
        {
            var receivers = _entities.Where(e => e.Kind == EntityKind.Subscription && e.Topic == Target.Name).Select(e => e.Name).ToList();
            var topic = new PlanStep(Target.Name, "topic, copies each message to its subscriptions", each);
            Steps = receivers.Count == 0 ? [topic]
                : [topic, new PlanStep(ActionPlan.Join(receivers), receivers.Count == 1 ? "gets a copy if its rules match" : "get a copy if their rules match", $"up to {Count:N0}{(receivers.Count > 1 ? " each" : "")}")];
        }
        Caution = string.Join(" ", Cautions());
    }

    private List<string> Takers(bool? answer) => [.. Bindings.Where(b => Rabbit.RabbitRoutes.Takes(Target.QueueType, b, RoutingKey.Trim()) == answer).Select(b => b.Name).Distinct()];

    private IEnumerable<string> Cautions()
    {
        if (NeedsRoutingKey && Takers(true).Count + Takers(null).Count == 0)
            yield return Bindings.Any() ? $"Nothing bound here takes {(RoutingKey.Trim().Length == 0 ? "a message without a routing key" : "this routing key")}, so RabbitMQ would drop it." : "Nothing is bound to this exchange, so RabbitMQ would drop it.";
        if (!IsRabbit && Target.Kind == EntityKind.Topic)
        {
            var subscriptions = _entities.Where(e => e.Kind == EntityKind.Subscription && e.Topic == Target.Name).ToList();
            if (subscriptions.Count == 0) yield return "Peekbus knows no subscriptions on this topic. Without one, Service Bus drops what you send.";
            var strict = subscriptions.Where(s => s.RequiresSession).Select(s => s.Name).ToList();
            if (strict.Count > 0 && SessionId.Trim().Length == 0) yield return $"{ActionPlan.Join(strict)} only {(strict.Count == 1 ? "takes" : "take")} messages with a session ID.";
        }
        if (Target.DetectsDuplicates && MessageId.Trim().Length > 0) yield return $"{Target.ShortName} silently drops a message ID it has seen recently.";
        if (!IsBinary && Document.TextLength == 0) yield return "The body is empty.";
        if (IsBroken) yield return "The body isn’t valid JSON. Its receiver may fail.";
    }

    private void ShowPending()
    {
        var now = _clock.GetUtcNow();
        Pending = [.. _runs.For(Target.Name).Select(run =>
        {
            var (next, last) = (run.Messages.Min(m => m.Time), run.Messages.Max(m => m.Time));
            var first = $"{Day(next, now)} at {Clock(next, next.Second != 0)}";
            return new PendingRun(run, $"{ActionPlan.Messages(run.Messages.Count)} still to go", run.Messages.Count == 1 ? first : $"Next: {first}. Last: {Day(last, now)} at {Clock(last, last.Second != 0)}.");
        })];
    }

    public void Tick()
    {
        if (IsReviewing) CheckTimes();
        ShowPending();
        RunCommand.NotifyCanExecuteChanged();
    }

    public void LockChanged()
    {
        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(ShowsOff));
        OnPropertyChanged(nameof(RunLabel));
        OnPropertyChanged(nameof(RunIcon));
        OnPropertyChanged(nameof(CancelLabel));
    }

    private bool Unlock()
    {
        if (!IsLocked) return false;
        _ignoreUntil = Environment.TickCount64 + RepeatGuard;
        _writeLock.Open();
        LockChanged();
        if (_writeLock.IsBarred) SettingsAsked?.Invoke();
        else Unlocked?.Invoke();
        return true;
    }

    private bool IsRepeatedPress()
    {
        if (Environment.TickCount64 >= _ignoreUntil) return false;
        _ignoreUntil = Environment.TickCount64 + RepeatGuard;
        return true;
    }

    private bool CanRun => IsReviewing && _timetable is not null && !NeedsFixing;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task Run()
    {
        if (!CanRun || IsRepeatedPress()) return;
        CheckTimes();
        if (_timetable is not { } timetable || Unlock()) return;
        var times = timetable.Times(_clock.GetUtcNow(), _clock.LocalTimeZone);
        IsRunning = true;
        _running = new CancellationTokenSource();
        (Progress, ProgressText) = (0, $"0 of {times.Count:N0}");
        var progress = new Progress<int>(done =>
        {
            if (done < Progress * times.Count / 100) return;
            Progress = 100.0 * done / times.Count;
            ProgressText = $"{done:N0} of {times.Count:N0}";
        });
        try
        {
            var outcome = await _bus.Send(Target, Write(), times, progress, _running.Token);
            if (outcome.Scheduled.Count > 0) _runs.Add(new ScheduledRun(Target.Name, outcome.Scheduled));
            Finish(outcome, times.Count);
        }
        catch (Exception failure) when (Friendly.Expected(failure) || failure is OperationCanceledException)
        {
            Finish(new SendOutcome(0, [], Friendly.Explain(failure)), times.Count);
        }
        finally
        {
            IsRunning = false;
        }
        ShowPending();
        Sent?.Invoke();
    }

    private Outgoing Write()
    {
        var body = _original is { } original && Document.Text == _originalText ? original.Body : Encoding.UTF8.GetBytes(Document.Text);
        if (_original is { IsPacked: true }) body = Packed.Pack(body.Span);
        return new Outgoing(body)
        {
            Subject = Subject.Trim(), MessageId = MessageId.Trim(), SessionId = SessionId.Trim(), CorrelationId = CorrelationId.Trim(), ContentType = ContentType.Trim(),
            ReplyTo = ReplyTo.Trim(), ReplyToSessionId = ReplyToSessionId.Trim(), To = To.Trim(), RoutingKey = RoutingKey.Trim(),
            Carried = _original?.Properties.Where(p => IsRabbit && !p.IsOwn && (Carried.Contains(p.Name) || _original.IsPacked && p.Name == "content_encoding")).ToDictionary(p => p.Name, p => p.Value) ?? [],
            Properties = Properties.Where(p => !p.IsBlank).ToDictionary(p => p.Name.Trim(), p => p.Value()!),
        };
    }

    private void Finish(SendOutcome outcome, int wanted)
    {
        IsClean = outcome.Problem.Length == 0;
        if (IsClean) IsDirty = false;
        ResultText = !IsClean ? IsRabbit ? outcome.Problem : $"{outcome.Problem} Service Bus confirmed {outcome.Done:N0} of {wanted:N0}."
            : outcome.Scheduled.Count == 0 ? $"It went to {Target.Name}."
            : outcome.Sent > 0 ? "The first one is out. Service Bus delivers the rest on time, even when Peekbus is closed."
            : $"Service Bus delivers {(outcome.Done == 1 ? "it" : "them")} on time, even when Peekbus is closed.";
        ResultTitle = outcome.Done == 0 ? "Nothing was sent"
            : outcome.Scheduled.Count == 0 ? $"{ActionPlan.Messages(outcome.Sent)} sent"
            : $"{ActionPlan.Messages(outcome.Done)} {(outcome.Sent > 0 ? "sent and scheduled" : "scheduled")}";
    }

    [RelayCommand]
    private void Stop() => _running.Cancel();

    [RelayCommand]
    private void Again()
    {
        ResultTitle = "";
        Check();
    }

    public event Action<Shell.Question>? Asked;

    [RelayCommand]
    private async Task CancelRun(PendingRun pending)
    {
        PendingProblem = "";
        if (IsRepeatedPress() || Unlock()) return;
        var count = pending.Run.Messages.Count;
        if (Asked is not { } ask) await CancelNow(pending);
        else ask(new Shell.Question($"Cancel {(count == 1 ? "1 scheduled message" : $"{count:N0} scheduled messages")}? {(count == 1 ? "It" : "They")} won’t be sent, and Peekbus can’t bring {(count == 1 ? "it" : "them")} back.", count == 1 ? "Cancel it" : "Cancel them", () => _ = CancelNow(pending)) { No = count == 1 ? "Keep it" : "Keep them" });
    }

    private async Task CancelNow(PendingRun pending)
    {
        try
        {
            var outcome = await _bus.CancelScheduled(Target, [.. pending.Run.Messages.Select(m => m.Sequence)], CancellationToken.None);
            if (outcome.Problem.Length > 0) PendingProblem = $"{outcome.Problem} Some are still scheduled. Try again.";
            else _runs.Forget(pending.Run);
            if (outcome.Problem.Length == 0 && outcome.NotFound > 0) PendingProblem = $"{ActionPlan.Messages(outcome.NotFound)} had already gone out or been cancelled.";
        }
        catch (Exception failure) when (Friendly.Expected(failure) || failure is OperationCanceledException)
        {
            PendingProblem = Friendly.Explain(failure);
        }
        ShowPending();
        Sent?.Invoke();
    }

    [RelayCommand]
    public void Close() => Closed?.Invoke();
}

using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Import;
using Peekbus.Features.Messages;
using Peekbus.Features.Removed;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Plans;

public sealed record Edit(long Sequence, string Before, string? After)
{
    public IReadOnlyDictionary<string, string> Properties { get; init; } = MessageEdit.None;
    public IReadOnlyList<EditedLine> PropertyLines { get; init; } = [];
    public bool IsBroken => After is not null && Before.Length > 0 && InspectorViewModel.BrokeJson(Before, After);
}

public sealed record EditedLine(string Text, bool IsAdded)
{
    public bool IsRemoved => !IsAdded;
}

public sealed record ResendTarget(string Key, string Name, string Note, string Icon)
{
    public bool HasNote => Note.Length > 0;
}

public sealed partial class PlanViewModel(string place, ActionPlan plan, IReadOnlyList<long> sequences, IReadOnlyList<Edit> edits, IBus bus, WriteLock writeLock) : ObservableObject
{
    private const int PreviewLines = 8;
    private const int RepeatGuard = 400;

    private CancellationTokenSource _running = new();
    private long _ignoreUntil;
    private TaskCompletionSource<bool> _answer = new();

    [ObservableProperty]
    private bool _keepIds;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSpeedNote))]
    private ResendSpeed? _speed = plan.Action == PlanAction.Resend ? ResendSpeed.For(plan.Count).FirstOrDefault() : null;

    [ObservableProperty]
    private bool _startsWithFew;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsMoving)), NotifyCanExecuteChangedFor(nameof(ContinueCommand))]
    private bool _isPaused;

    [ObservableProperty]
    private string _fewText = "";

    [ObservableProperty]
    private bool _fewCameBack;

    [ObservableProperty]
    private bool _fewAreFine;

    [ObservableProperty]
    private bool _isProduction;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShownCaution))]
    private bool _keepsCopy;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private string _typedCount = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsReviewing), nameof(IsMoving)), NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private bool _isRunning;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunCommand)), NotifyPropertyChangedFor(nameof(IsHeld), nameof(ShownHold))]
    private string _holdReason = "";

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _progressText = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDone), nameof(IsReviewing), nameof(ShownCaution), nameof(ShowsOff), nameof(Title), nameof(MaySendAgain), nameof(HasRest), nameof(OffersTargets), nameof(HasTargetNote))]
    private string _resultTitle = "";

    [ObservableProperty]
    private string _resultText = "";

    [ObservableProperty]
    private bool _isClean;

    public ActionPlan Plan => plan;
    public IReadOnlyList<ResendTarget> Targets { get; init; } = [];
    public bool OffersTargets => Targets.Count > 1 && !IsDone;
    public bool HasTargetNote => plan is { Target: not null, IsWhereTheyWereGoing: false, Action: PlanAction.Resend } && TargetNote.Length > 0 && !IsDone;
    public string TargetNote => plan.Target is null ? "" : plan.Entity.IsRabbit ? "Not back to where they came from" : plan.Shelf == Shelf.NotDelivered ? plan.GoingTo.Length == 0 ? "" : $"Not to {plan.GoingTo}, where they were going" : $"Not to {Plain.Show(plan.Entity.SendTarget)}, where they came from";
    public ResendTarget? Target
    {
        get => Targets.FirstOrDefault(t => t.Key == (plan.Target?.Key ?? ""));
        set
        {
            if (value is null || value.Key == (plan.Target?.Key ?? "") || !IsReviewing) return;
            TargetChosen?.Invoke(value.Key);
        }
    }
    public event Action<string>? TargetChosen;
    public IReadOnlyList<ResendSpeed> Speeds { get; } = plan.Action == PlanAction.Resend ? ResendSpeed.For(plan.Count) : [];
    public bool OffersSpeeds => Speeds.Count > 0;
    public bool HasSpeedNote => PerSecond > 0;
    public int PerSecond { get => Speed?.PerSecond ?? 0; init => Speed = Speeds.FirstOrDefault(s => s.PerSecond == value) ?? Speeds.FirstOrDefault(); }
    public BusEntity? Arrival { get; init; }
    public Func<long, string> IdOf { get; init; } = _ => "";
    public TimeSpan LooksEvery { get; init; } = TimeSpan.FromSeconds(5);
    public bool IsMoving => IsRunning && !IsPaused;
    public string FewLabel => $"Resend {FirstFew.Count} first, then wait for me";
    public string ContinueLabel => IsLocked ? writeLock.UnlockLabel : $"Resend the other {plan.Count - FirstFew.Count:N0}";
    public string ContinueIcon => IsLocked ? writeLock.UnlockIcon : "send";
    public bool IsHeld => ShownHold.Length > 0;
    public string ShownHold => plan.HoldReason.Length > 0 ? plan.HoldReason : HoldReason;
    public int DoneCount { get; private set; }
    public IReadOnlyList<long> Sequences => sequences;
    public bool TakesFocus { get; init; } = true;
    public Copies? Copies { get; init; }
    public KeptBatch? Batch { get; init; }
    public MessageFile? File { get; init; }
    public MessageFile? Rest { get; private set; }
    public bool HasRest => IsDone && Rest is not null;
    public string KeptId { get; private set; } = "";
    public string Title => IsDone ? ResultTitle : plan.Title;
    public string Place => $"in {place}";
    public bool IsPurge => plan.Action == PlanAction.Purge;
    public string CountPrompt => $"Type {plan.Count:N0} to confirm";
    private bool IsCountTyped => new string([.. TypedCount.Where(c => !char.IsWhiteSpace(c) && c is not (',' or '.' or '’' or '\''))]) == plan.Count.ToString(CultureInfo.InvariantCulture);
    public bool IsReviewing => !IsRunning && !IsDone;
    public bool IsDone => ResultTitle.Length > 0;
    public bool IsLocked => !writeLock.IsOpen;
    public bool ShowsOff => writeLock.IsBarred && !IsDone && plan.Count > 0;
    public bool IsDangerous => plan.Removes && !IsLocked;
    public bool IsSafe => !IsDangerous;
    public bool OffersCopy => plan.MayKeepCopy && Copies is not null;
    public bool RefusesCopy => plan.Removes && plan.Count > 0 && plan.Entity.ReadCost == ReadCost.UsesDelivery;
    public string ShownCaution => IsDone ? "" : KeepsCopy ? plan.CautionWithCopy : plan.Caution;
    public bool MaySendAgain => IsDone && KeptId.Length > 0;
    public int EditedCount => edits.Count;
    public bool HasEdits => edits.Count > 0 && (!plan.IsEditedTogether || edits.Count == 1 || HasBrokenEdits);
    public string EditedText => edits.Count == 1 ? $"1 message goes out with your edit{(_changedLines > PreviewLines ? $". {PreviewLines} of {_changedLines:N0} changed lines are shown" : "")}" : $"{edits.Count:N0} messages go out with your edits";
    public bool HasBrokenEdits => edits.Any(e => e.IsBroken);
    public IReadOnlyList<EditedLine> EditedLines { get; } = edits.Count == 1 ? Preview(Compare(edits[0])) : [];
    private readonly int _changedLines = edits.Count == 1 ? Compare(edits[0]).Count : 0;
    public string RunLabel => IsLocked && plan.Count > 0 ? writeLock.UnlockLabel : plan.Title;
    public string RunIcon => IsLocked && plan.Count > 0 ? writeLock.UnlockIcon : plan.Removes ? "trash-2" : plan.Action == PlanAction.Import ? "upload" : "send";

    public event Action<bool>? Closed;

    private bool CanRun => plan.Count > 0 && !IsRunning && !IsDone && !IsHeld && (IsLocked || !plan.NeedsTypedCount || IsCountTyped);

    private static IReadOnlyList<EditedLine> Compare(Edit edit)
    {
        if (edit.After is null) return edit.PropertyLines;
        var (before, after) = (edit.Before.Split('\n'), edit.After.ReplaceLineEndings("\n").Split('\n'));
        return [.. LineChanges.Between(edit.After, edit.Before).Select(n => new EditedLine(before[n - 1].Trim(), false))
            .Concat(LineChanges.Between(edit.Before, edit.After).Select(n => new EditedLine(after[n - 1].Trim(), true))), .. edit.PropertyLines];
    }

    private static IReadOnlyList<EditedLine> Preview(IReadOnlyList<EditedLine> lines)
    {
        if (lines.Count <= PreviewLines) return lines;
        var (removed, added) = (lines.Where(l => l.IsRemoved).ToList(), lines.Where(l => l.IsAdded).ToList());
        var shownAdded = Math.Min(added.Count, Math.Max(PreviewLines / 2, PreviewLines - removed.Count));
        return [.. removed.Take(PreviewLines - shownAdded), .. added.Take(shownAdded)];
    }

    public void LockChanged()
    {
        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(ShowsOff));
        OnPropertyChanged(nameof(IsDangerous));
        OnPropertyChanged(nameof(IsSafe));
        OnPropertyChanged(nameof(RunLabel));
        OnPropertyChanged(nameof(RunIcon));
        OnPropertyChanged(nameof(ContinueLabel));
        OnPropertyChanged(nameof(ContinueIcon));
        RunCommand.NotifyCanExecuteChanged();
    }

    public event Action? Unlocked;
    public event Action? SettingsAsked;
    public event Action<string>? SendAgainAsked;
    public event Action<MessageFile>? RestAsked;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task Run()
    {
        if (Environment.TickCount64 < _ignoreUntil)
        {
            _ignoreUntil = Environment.TickCount64 + RepeatGuard;
            return;
        }
        if (IsLocked)
        {
            Unlock();
            return;
        }
        IsRunning = true;
        _running = new CancellationTokenSource();
        var progress = new Progress<int>(done =>
        {
            Progress = plan.Count == 0 ? 0 : Math.Min(100, 100.0 * done / plan.Count);
            ProgressText = $"{done:N0} of {plan.Count:N0}{(PerSecond > 0 && done < plan.Count ? $", {ResendSpeed.About((double)(plan.Count - done) / PerSecond)} left" : "")}";
        });
        try
        {
            Finish(await (plan.Action switch
            {
                PlanAction.Resend => Resend(progress),
                PlanAction.SendAgain => Copies!.SendAgain(bus, Batch!, plan.Entity, progress, _running.Token),
                PlanAction.Import => ImportFile(progress),
                _ when KeepsCopy && OffersCopy => RemoveKeepingCopy(progress),
                PlanAction.Delete => bus.Delete(plan.Entity, plan.Shelf, sequences, progress, _running.Token),
                _ => bus.Purge(plan.Entity, plan.Shelf, progress, _running.Token),
            }));
        }
        catch (Exception failure) when (Friendly.Expected(failure) || failure is OperationCanceledException)
        {
            Finish(new BatchOutcome(0, 0, 0, Friendly.Explain(failure)));
        }
        finally
        {
            IsRunning = false;
        }
    }

    private void Unlock()
    {
        _ignoreUntil = Environment.TickCount64 + RepeatGuard;
        writeLock.Open();
        LockChanged();
        if (writeLock.IsBarred) SettingsAsked?.Invoke();
        else Unlocked?.Invoke();
    }

    private Task<BatchOutcome> Send(IReadOnlyList<long> chosen, ResendOptions options, IProgress<int> progress) => bus.Resend(plan.Entity, plan.Shelf, chosen, options, progress, _running.Token);

    private async Task<BatchOutcome> Resend(IProgress<int> progress)
    {
        var options = new ResendOptions(KeepIds, edits.Where(e => e.After is not null).ToDictionary(e => e.Sequence, e => e.After!)) { Target = plan.Target, PerSecond = PerSecond, EditedProperties = edits.Where(e => e.Properties.Count > 0).ToDictionary(e => e.Sequence, e => e.Properties) };
        if (!StartsWithFew || !OffersSpeeds) return await Send(sequences, options, progress);
        List<long> few = [.. sequences.Order().Take(FirstFew.Count)];
        var ids = few.ToDictionary(s => s, s => KeepIds ? IdOf(s) : Guid.NewGuid().ToString("N"));
        var watch = new FirstFew(bus, Arrival, ids.Values);
        await watch.Prepare(_running.Token);
        var first = await Send(few, options with { PerSecond = 0, NewIds = ids }, progress);
        if (!first.IsClean) return first.Problem.Length > 0 ? first : first with { Problem = $"Peekbus stopped after the first {few.Count}, because not all of them went out as planned." };
        if (!await MayGoOn(watch)) return first with { Problem = $"Stopped after the first {few.Count}." };
        BatchOutcome rest;
        try
        {
            rest = await Send([.. sequences.Except(few)], options, new Progress<int>(done => progress.Report(first.Done + done)));
        }
        catch (Exception failure) when (Friendly.Expected(failure) || failure is OperationCanceledException)
        {
            rest = new BatchOutcome(0, 0, 0, Friendly.Explain(failure));
        }
        return rest with { Done = first.Done + rest.Done };
    }

    private async Task<bool> MayGoOn(FirstFew few)
    {
        var answer = _answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = _running.Token.Register(() => answer.TrySetResult(false));
        (FewText, FewCameBack, FewAreFine) = (few.Text, false, false);
        IsPaused = true;
        try
        {
            while (!answer.Task.IsCompleted)
            {
                await few.Look(_running.Token);
                (FewText, FewCameBack, FewAreFine) = (few.Text, few.HasProblem, few.IsFine);
                if (few.IsOver) break;
                await Task.WhenAny(answer.Task, Task.Delay(LooksEvery));
            }
        }
        catch (OperationCanceledException)
        {
        }
        var goesOn = await answer.Task;
        IsPaused = false;
        return goesOn;
    }

    [RelayCommand(CanExecute = nameof(IsPaused))]
    private void Continue()
    {
        if (Environment.TickCount64 < _ignoreUntil) return;
        if (IsLocked) Unlock();
        else _answer.TrySetResult(true);
    }

    private async Task<BatchOutcome> ImportFile(IProgress<int> progress)
    {
        List<Outgoing> messages = [.. File!.Messages.Where(m => ActionPlan.MayArrive(m, plan.Entity))];
        var answer = await Task.Run(() => bus.SendAll(plan.Entity, messages, KeepIds || plan.Entity.IsRabbit, progress, _running.Token));
        if (answer.Sent.Count < messages.Count) Rest = File.Without(answer.Sent.Select(i => messages[i]).ToHashSet<Outgoing>(ReferenceEqualityComparer.Instance), answer.Unsure);
        return new BatchOutcome(answer.Sent.Count, 0, 0, answer.Problem) { Unsure = answer.Unsure };
    }

    private async Task<BatchOutcome> RemoveKeepingCopy(IProgress<int> progress)
    {
        using var batch = await Task.Run(() => Copies!.Begin(new CopyHeader(plan.Entity, plan.Shelf, plan.Action)));
        var done = 0;
        try
        {
            var outcome = await (plan.Action == PlanAction.Delete
                ? bus.Delete(plan.Entity, plan.Shelf, sequences, batch.Keep, progress, _running.Token)
                : bus.Purge(plan.Entity, plan.Shelf, batch.Keep, progress, _running.Token));
            done = outcome.Done;
            return outcome;
        }
        finally
        {
            batch.Finish(done);
            if (batch.Saved > 0) KeptId = batch.Id;
        }
    }

    [RelayCommand]
    private void SendAgain() => SendAgainAsked?.Invoke(KeptId);

    [RelayCommand]
    private void SendRest()
    {
        if (Rest is { } rest) RestAsked?.Invoke(rest);
    }

    private void Finish(BatchOutcome outcome)
    {
        var past = plan.Action switch { PlanAction.Resend => "resent", PlanAction.Delete => "deleted", PlanAction.SendAgain => "sent again", PlanAction.Import => "imported", _ => "purged" };
        DoneCount = outcome.Done + outcome.SentButNotRemoved + outcome.Unsure;
        IsClean = outcome.IsClean;
        var notes = new List<string>();
        if (outcome.Problem.Length > 0 && plan.Action == PlanAction.SendAgain) notes.Add($"{outcome.Problem} The copy still has {(outcome.Done > 0 ? "the rest" : plan.Count == 1 ? "it" : "them")}.");
        else if (outcome.Unsure > 0 || outcome.Problem.Length > 0 && plan.Action == PlanAction.Import) notes.Add(outcome.Problem);
        else if (outcome.Problem.Length > 0) notes.Add($"{outcome.Problem} {(outcome.Done > 0 ? "The rest are" : plan.Count == 1 ? "It is" : "They are")} still in {(plan.Shelf == Shelf.Active ? "this queue" : plan.Entity.IsRabbit ? plan.Entity.Name : plan.Shelf == Shelf.NotDelivered ? "Not delivered" : "dead letters")}.");
        if (outcome.NotFound > 0) notes.Add($"{ActionPlan.Messages(outcome.NotFound)} had already gone{(plan.Entity.IsRabbit ? " or changed" : "")}.");
        if (outcome.SentButNotRemoved > 0) notes.Add($"{ActionPlan.Messages(outcome.SentButNotRemoved)} went out but stayed in {(plan.Shelf switch { Shelf.Active => "this queue", Shelf.NotDelivered => "Not delivered", _ => "dead letters" })}. Delete them so they aren’t sent twice.");
        if (notes.Count == 0) notes.Add(!plan.Removes ? $"{(outcome.Done == 1 ? "It" : "They")} went {(plan is { Action: PlanAction.Resend, Entity.IsRabbit: true, Target: null } ? "back " : "")}to {plan.Destination}." : $"{(outcome.Done == 1 ? "It is" : "They are")} gone from {plan.Entity.Name}.");
        if (KeptId.Length > 0) notes.Add("The copy is kept for 7 days.");
        ResultText = string.Join(" ", notes);
        ResultTitle = outcome is { Done: 0, SentButNotRemoved: 0, Unsure: > 0 } ? $"Some may have been {past}" : outcome is { Done: 0, SentButNotRemoved: 0 } ? $"Nothing was {past}" : $"{ActionPlan.Messages(outcome.Done + outcome.SentButNotRemoved)} {past}";
    }

    [RelayCommand]
    private void Stop() => _running.Cancel();

    [RelayCommand]
    public void Close()
    {
        if (!IsRunning) Closed?.Invoke(IsDone);
    }
}

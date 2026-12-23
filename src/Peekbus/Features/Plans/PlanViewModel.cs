using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Plans;

public sealed partial class PlanViewModel(ActionPlan plan, IReadOnlyList<long> sequences, IReadOnlyDictionary<long, string> edits, IBus bus, WriteLock writeLock, Action unlocked) : ObservableObject
{
    private CancellationTokenSource _running = new();

    [ObservableProperty]
    private bool _keepIds;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private string _typedName = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsReviewing)), NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _progressText = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDone), nameof(IsReviewing), nameof(ShowsCaution))]
    private string _resultTitle = "";

    [ObservableProperty]
    private string _resultText = "";

    [ObservableProperty]
    private bool _isClean;

    public ActionPlan Plan => plan;
    public bool IsReviewing => !IsRunning && !IsDone;
    public bool IsDone => ResultTitle.Length > 0;
    public bool IsDangerous => plan.Action != PlanAction.Resend;
    public bool IsSafe => !IsDangerous;
    public bool ShowsCaution => plan.Caution.Length > 0 && !IsDone;
    public string NamePrompt => $"Type {plan.Entity.Name} to confirm";
    public int EditedCount => sequences.Count(edits.ContainsKey);
    public bool HasEdits => plan.Action == PlanAction.Resend && EditedCount > 0;
    public string EditedText => $"{ActionPlan.Messages(EditedCount)} will go out with your edits.";
    public string RunLabel => writeLock.IsOpen ? plan.Title : $"Unlock and {char.ToLowerInvariant(plan.Verb[0])}{plan.Title[1..]}";
    public string RunIcon => writeLock.IsOpen ? plan.Action == PlanAction.Resend ? "send" : "trash-2" : "lock-open";

    public event Action<bool>? Closed;

    private bool CanRun => !IsRunning && (!plan.NeedsTypedName || TypedName.Trim() == plan.Entity.Name);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task Run()
    {
        if (!writeLock.IsOpen)
        {
            writeLock.Open();
            unlocked();
        }
        IsRunning = true;
        _running = new CancellationTokenSource();
        var progress = new Progress<int>(done =>
        {
            Progress = plan.Count == 0 ? 0 : Math.Min(100, 100.0 * done / plan.Count);
            ProgressText = $"{done:N0} of {plan.Count:N0}";
        });
        try
        {
            var chosen = edits.Where(e => sequences.Contains(e.Key)).ToDictionary();
            Finish(await (plan.Action switch
            {
                PlanAction.Resend => bus.ResendDeadLetters(plan.Entity, sequences, new ResendOptions(KeepIds, chosen), progress, _running.Token),
                PlanAction.Delete => bus.DeleteDeadLetters(plan.Entity, sequences, progress, _running.Token),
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

    private void Finish(BatchOutcome outcome)
    {
        var past = plan.Action switch { PlanAction.Resend => "resent", PlanAction.Delete => "deleted", _ => "purged" };
        IsClean = outcome.IsClean;
        var notes = new List<string>();
        if (outcome.Problem.Length > 0) notes.Add($"{outcome.Problem} The rest are still in dead letters.");
        if (outcome.NotFound > 0) notes.Add($"{ActionPlan.Messages(outcome.NotFound)} had already gone.");
        if (outcome.SentButNotRemoved > 0) notes.Add($"{ActionPlan.Messages(outcome.SentButNotRemoved)} went out but stayed in dead letters. Delete them so they aren’t sent twice.");
        if (notes.Count == 0) notes.Add("Counts and messages are up to date.");
        ResultText = string.Join(" ", notes);
        ResultTitle = $"{ActionPlan.Messages(outcome.Done)} {past}";
    }

    [RelayCommand]
    private void Stop() => _running.Cancel();

    [RelayCommand]
    public void Close()
    {
        if (!IsRunning) Closed?.Invoke(IsDone);
    }
}

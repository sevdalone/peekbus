using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Platform;

namespace Peekbus.Features.Updates;

public sealed record LastCheck(DateTimeOffset At, string Newest, string Dismissed);

[JsonSerializable(typeof(LastCheck))]
internal sealed partial class LastCheckJson : JsonSerializerContext;

public sealed partial class UpdatesViewModel(IReleases releases, AppFolder folder, Version current, TimeProvider clock) : ObservableObject
{
    private const string FileName = "updates.json";
    private static readonly TimeSpan Between = TimeSpan.FromDays(1);
    private static readonly TimeSpan Look = TimeSpan.FromHours(1);

    private CancellationTokenSource? _watching;
    private LastCheck? _last;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsNews), nameof(HasNewer), nameof(News), nameof(CheckLabel))]
    private Version? _newer;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsNews))]
    private bool _isDismissed;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsNews))]
    private bool _isWatching;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CheckLabel))]
    private bool _isChecking;

    [ObservableProperty]
    private string _answer = "";

    public bool HasNewer => Newer is not null;
    public bool ShowsNews => IsWatching && HasNewer && !IsDismissed;
    public string News => Newer is null ? "" : $"Peekbus {Newer.ToString(3)} is out. You have {current.ToString(3)}.";
    public string CheckLabel => IsChecking ? "Asking GitHub" : HasNewer ? $"Get Peekbus {Newer!.ToString(3)}" : "Check for a new version";
    public Uri? Page => Newer is null ? null : GitHubReleases.PageOf(Newer);

    public void Watch(bool isWanted)
    {
        if (isWanted == IsWatching) return;
        IsWatching = isWanted;
        if (!isWanted)
        {
            _watching?.Cancel();
            _watching = null;
            return;
        }
        Remember();
        _watching = new CancellationTokenSource();
        _ = KeepWatching(_watching.Token);
    }

    private void Remember()
    {
        if (_last is null) Show(Version.TryParse(Last.Newest, out var newest) && newest.Build >= 0 ? newest : null);
    }

    private LastCheck Last => _last ??= folder.Read(FileName, LastCheckJson.Default.LastCheck) is { Newest: not null, Dismissed: not null } saved ? saved : new LastCheck(default, "", "");

    private async Task KeepWatching(CancellationToken cancel)
    {
        try
        {
            while (true)
            {
                if (clock.GetUtcNow() - Last.At is var age && (age >= Between || age < TimeSpan.Zero)) await Ask(cancel);
                await Task.Delay(Look, clock, cancel);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> Ask(CancellationToken cancel)
    {
        try
        {
            var newest = await Task.Run(() => releases.Newest(cancel), cancel);
            cancel.ThrowIfCancellationRequested();
            Keep(Last with { At = clock.GetUtcNow(), Newest = newest.ToString(3) });
            Show(newest);
            return true;
        }
        catch (Exception failure) when (!cancel.IsCancellationRequested && (failure is HttpRequestException or OperationCanceledException))
        {
            return false;
        }
    }

    private void Show(Version? newest)
    {
        IsDismissed = newest is not null && Last.Dismissed == newest.ToString(3);
        Newer = newest > current ? newest : null;
    }

    private void Keep(LastCheck check)
    {
        _last = check;
        try
        {
            folder.Write(FileName, check, LastCheckJson.Default.LastCheck);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
        }
    }

    [RelayCommand]
    public async Task Check()
    {
        if (IsChecking) return;
        (IsChecking, Answer) = (true, "");
        var hasAnswer = await Ask(CancellationToken.None);
        IsChecking = false;
        Answer = !hasAnswer ? "GitHub didn’t answer. Check your internet connection and try again." : HasNewer ? News : "You have the newest version.";
    }

    [RelayCommand]
    public void Dismiss()
    {
        if (Newer is null) return;
        IsDismissed = true;
        Keep(Last with { Dismissed = Newer.ToString(3) });
    }
}

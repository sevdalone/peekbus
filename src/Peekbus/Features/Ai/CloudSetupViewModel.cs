using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Platform;

namespace Peekbus.Features.Ai;

public sealed partial class CloudChoice(CloudService service, Action<CloudChoice> choose) : ObservableObject
{
    [ObservableProperty]
    private bool _isChosen;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label))]
    private bool _isSaved;

    public CloudService Service => service;
    public string Label => IsSaved ? $"{service.Name}, set up" : service.Name;

    partial void OnIsChosenChanged(bool value)
    {
        if (value) choose(this);
    }
}

public sealed partial class CloudSetupViewModel : ObservableObject
{
    private static readonly TimeSpan CheckFor = TimeSpan.FromSeconds(10);
    private readonly IAiModels _models;
    private readonly Func<AiProvider, bool, Task> _changed;

    public CloudSetupViewModel(IAiModels models, AiProvider? current, Func<AiProvider, bool, Task> changed)
    {
        (_models, _changed) = (models, changed);
        Choices = [.. CloudService.All.Select(s => new CloudChoice(s, Choose))];
        _chosen = Choices[0];
        Refresh();
        (Choices.FirstOrDefault(c => c.Service.Provider == current) ?? Choices.FirstOrDefault(c => c.IsSaved) ?? Choices[0]).IsChosen = true;
    }

    public IReadOnlyList<CloudChoice> Choices { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Service), nameof(IsSaved), nameof(IsMissing), nameof(SavedText)), NotifyCanExecuteChangedFor(nameof(SaveKeyCommand))]
    private CloudChoice _chosen;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveKeyCommand))]
    private string _key = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveKeyCommand))]
    private string _address = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveKeyCommand))]
    private string _modelNames = "";

    [ObservableProperty]
    private string _keyProblem = "";

    [ObservableProperty]
    private string _addressProblem = "";

    [ObservableProperty]
    private string _status = "";

    public CloudService Service => Chosen.Service;
    public bool IsSaved => Chosen.IsSaved;
    public bool IsMissing => !IsSaved;
    public string SavedText => _models.Saved(Service.Provider) is not { } saved ? ""
        : saved.Address.Length == 0 ? "Your key is saved in this computer’s keychain."
        : $"{string.Join(", ", saved.Models)} at {new Uri(saved.Address).Authority}";

    private void Choose(CloudChoice choice)
    {
        foreach (var other in Choices.Where(c => c != choice)) other.IsChosen = false;
        Chosen = choice;
        (Key, Address, ModelNames, KeyProblem, AddressProblem) = ("", "", "", "", "");
    }

    public void Show(AiProvider provider)
    {
        if (Choices.FirstOrDefault(c => c.Service.Provider == provider) is { } choice) choice.IsChosen = true;
    }

    public void Refresh()
    {
        foreach (var choice in Choices) choice.IsSaved = _models.Saved(choice.Service.Provider) is not null;
        OnPropertyChanged(nameof(IsSaved));
        OnPropertyChanged(nameof(IsMissing));
        OnPropertyChanged(nameof(SavedText));
    }

    private bool CanSave() => (!Service.NeedsKey || !string.IsNullOrWhiteSpace(Key)) && (!Service.HasAddress || (!string.IsNullOrWhiteSpace(Address) && Names().Count > 0));

    private List<string> Names() => [.. ModelNames.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct()];

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveKey()
    {
        if (!CanSave()) return;
        var choice = Chosen;
        var service = choice.Service;
        var key = Key.Trim();
        var address = service.HasAddress ? CloudService.ReadAddress(service.Provider, Address) : null;
        AddressProblem = service.HasAddress && address is null ? $"Use an address that starts with https://, such as {service.AddressExample}" : "";
        KeyProblem = key.Any(c => c is <= ' ' or > '~') ? "This key has spaces or characters that keys don’t have. Copy it again." : "";
        if (AddressProblem.Length > 0 || KeyProblem.Length > 0) return;
        Status = $"Checking with {address?.Authority ?? service.Company}";
        try
        {
            using var limit = new CancellationTokenSource(CheckFor);
            var saved = new AiService(service.Provider, address?.AbsoluteUri ?? "", service.HasAddress ? Names() : []);
            await Task.Run(() => _models.Save(saved, key, limit.Token));
        }
        catch (Exception failure) when (failure is AiException or SecretStoreException)
        {
            if (Chosen == choice) KeyProblem = failure.Message;
            return;
        }
        catch (OperationCanceledException)
        {
            if (Chosen == choice) KeyProblem = $"{address?.Authority ?? service.Company} didn’t answer in time. Save again to retry.";
            return;
        }
        finally
        {
            Status = "";
        }
        if (Chosen == choice) (Key, Address, ModelNames) = ("", "", "");
        Refresh();
        await _changed(service.Provider, true);
    }

    [RelayCommand]
    private async Task ForgetKey()
    {
        KeyProblem = "";
        var provider = Service.Provider;
        try
        {
            _models.Forget(provider);
        }
        catch (SecretStoreException failure)
        {
            KeyProblem = failure.Message;
            return;
        }
        Refresh();
        await _changed(provider, false);
    }
}

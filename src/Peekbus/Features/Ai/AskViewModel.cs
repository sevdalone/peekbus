using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Platform;

namespace Peekbus.Features.Ai;

public sealed partial class Lookup(ToolCall call, string recipient) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Size), nameof(IsDone), nameof(HasFailed))]
    private ToolAnswer? _answer;

    [ObservableProperty]
    private bool _isOpen;

    public string Entity { get; } = Text(call.Arguments, "entity");
    public bool HasEntity => Entity.Length > 0 && Answer is { Failed: false };
    public bool IsDone => Answer is not null;
    public bool HasFailed => Answer is { Failed: true };
    public string Size => Answer is null ? "Reading" : $"{Answer.Text.Length:N0} characters";
    public string SentTo => $"Exactly what {recipient} got";

    public string Title { get; } = call.Name switch
    {
        "list_entities" => Text(call.Arguments, "filter") is { Length: > 0 } filter ? $"Queues and topics named “{filter}”" : "Queues and topics with their counts",
        "summarize_dead_letters" => $"Errors in {Text(call.Arguments, "entity")}",
        "find_messages" => $"Messages in {Text(call.Arguments, "entity")}{(Text(call.Arguments, "text") is { Length: > 0 } text ? $" with “{text}”" : "")}",
        "read_message" => $"One message in {Text(call.Arguments, "entity")}",
        _ => call.Name,
    };

    partial void OnAnswerChanged(ToolAnswer? value) => OnPropertyChanged(nameof(HasEntity));

    [RelayCommand]
    private void Toggle() => IsOpen = !IsOpen && IsDone;

    private static string Text(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
}

public sealed partial class Exchange(string question, string context) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAnswer))]
    private string _answer = "";

    [ObservableProperty]
    private string _problem = "";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _isWorking = true;

    public string Question => question;
    public string Context => context;
    public bool HasAnswer => Answer.Length > 0;
    public ObservableCollection<Lookup> Lookups { get; } = [];
}

public sealed partial class AskViewModel : ObservableObject
{
    private const int MostRounds = 12;
    private const int LocalAnswerLength = 16_000;

    private static readonly IReadOnlyList<BusTool> Tools = [.. BusTools.All.Where(t => t.Name != "list_namespaces").Select(WithoutNamespace)];

    private readonly Connection _connection;
    private readonly BusTools _lookups;
    private readonly IAiModels _models;
    private readonly AiSettings _settings;
    private readonly Func<BusEntity?> _current;
    private readonly Action<string> _open;
    private readonly Action _showAiApps;
    private readonly Action _close;
    private readonly string _instructions;
    private readonly List<Turn> _turns = [];
    private CancellationTokenSource _asking = new();
    private Task? _looking;
    private AiModel? _answering;
    private bool _isAbandoned;

    public AskViewModel(Connection connection, IBus bus, IReadOnlyList<BusEntity> entities, IAiModels models, AiSettings settings, TimeProvider clock,
        Func<BusEntity?> current, Action<string> open, Action showAiApps, Action close)
    {
        _connection = connection;
        _lookups = new BusTools(() => [connection], _ => bus, clock);
        (_models, _settings, _current, _open, _showAiApps, _close) = (models, settings, current, open, showAiApps, close);
        Cloud = new CloudSetupViewModel(models, settings.Model is { IsLocal: false } last ? last.Provider : null, ServicesChanged);
        Cloud.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(CloudSetupViewModel.Service)) OnPropertyChanged(nameof(ShowsPermission));
        };
        _instructions = $"You answer questions about {connection.Name}, one {(connection.IsRabbit ? "RabbitMQ virtual host" : "Azure Service Bus namespace")}, inside the Peekbus app. {BusTools.Guidance} "
            + "Look things up before you answer, and never guess names or counts. Give the conclusion first, then the evidence: exact queue names, errors and counts. "
            + "Keep it short. Use plain sentences or a short list, no tables. Say so when you could not check something. "
            + $"It is now {clock.GetUtcNow():yyyy-MM-dd HH:mm} UTC.";
        var worst = entities.Where(e => e.DeadLetters > 0).MaxBy(e => e.DeadLetters);
        Examples = [.. worst is null ? Array.Empty<string>() : [$"Why is {worst.Key} failing?"], "Which queues need attention first?", "What failed most recently?"];
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Chosen), nameof(IsSettingUp), nameof(NeedsPermission), nameof(CanAsk), nameof(IsEmpty), nameof(Privacy), nameof(HasPermission), nameof(ShowsPermission), nameof(PermissionTitle), nameof(PermissionText), nameof(PermissionLabel), nameof(LocalText)), NotifyCanExecuteChangedFor(nameof(AskCommand))]
    private AiModel? _model;

    [ObservableProperty]
    private IReadOnlyList<AiModel> _found = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSettingUp), nameof(IsEmpty), nameof(CanAsk))]
    private bool _isLooking = true;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSettingUp), nameof(NeedsPermission), nameof(CanAsk), nameof(IsEmpty)), NotifyCanExecuteChangedFor(nameof(AskCommand))]
    private bool _wantsSetup;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanAsk), nameof(IsIdle)), NotifyCanExecuteChangedFor(nameof(AskCommand))]
    private bool _isWorking;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(AskCommand))]
    private string _question = "";

    public string Title => "Ask AI";
    public CloudSetupViewModel Cloud { get; }
    public ObservableCollection<Exchange> Exchanges { get; } = [];
    public IReadOnlyList<string> Examples { get; }
    public bool IsSettingUp => WantsSetup || (Model is null && !IsLooking);
    public bool HasModels => Found.Count > 0;
    public bool ShowsPermission => Model is { IsLocal: false } model && (model.Provider == AiProvider.Ollama || model.Provider == Cloud.Service.Provider);
    public bool HasPermission => Model is { } model && _settings.MaySend(_connection.Id, model);
    public bool NeedsPermission => Model is not null && !HasPermission && !IsSettingUp;
    public bool IsIdle => !IsWorking;
    public bool CanAsk => HasPermission && !IsSettingUp;
    public bool IsEmpty => CanAsk && Exchanges.Count == 0;
    public string PermissionTitle => $"Let {Model?.Name} read {_connection.Name}?";
    public string PermissionText => $"This model runs at {Model?.SendsTo}, not on this computer. Your questions and everything it looks up go there, message contents included. It can’t resend, edit or delete anything.";
    public string PermissionLabel => $"Questions about {_connection.Name} may go to {Model?.SendsTo}";
    public string LocalText => Found.Any(m => m.IsLocal)
        ? $"Ready: {string.Join(", ", Found.Where(m => m.IsLocal).Select(m => m.Name))}."
        : "Install one of these apps, then download a model that can use tools. Peekbus finds it by itself.";
    public string Privacy => Model is not { } model ? ""
        : model.IsLocal ? "Runs on this computer, so nothing leaves it. Check an answer before you act on it."
        : $"Your questions and its lookups go to {model.SendsTo}. Open a lookup to see exactly what was sent. Check an answer before you act on it.";

    partial void OnFoundChanged(IReadOnlyList<AiModel> value) => OnPropertyChanged(nameof(HasModels));

    public AiModel? Chosen
    {
        get => Model;
        set
        {
            if (value is null) return;
            Model = value;
            Cloud.Show(value.Provider);
        }
    }

    partial void OnModelChanged(AiModel? value)
    {
        if (value is null || value == _answering) return;
        _answering = value;
        if (_settings.Model != value) _settings.Model = value;
        Stop();
        _turns.Clear();
        Exchanges.Clear();
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    public Task Look() => _looking is { IsCompleted: false } running ? running : _looking = LookForModels();

    private async Task LookForModels()
    {
        IsLooking = true;
        var found = await Task.Run(() => _models.Find(CancellationToken.None));
        if (!found.SequenceEqual(Found)) Found = found;
        Model = found.FirstOrDefault(m => m == (Model ?? _settings.Model)) ?? found.FirstOrDefault(m => m.IsLocal) ?? found.FirstOrDefault();
        IsLooking = false;
        OnPropertyChanged(nameof(LocalText));
        Cloud.Refresh();
        AskCommand.NotifyCanExecuteChanged();
    }

    public async Task AskNow(string question)
    {
        Question = question;
        await (_looking ?? Look());
        if (!_isAbandoned && AskCommand.CanExecute(null)) await AskCommand.ExecuteAsync(null);
    }

    private bool MayAsk() => CanAsk && !IsWorking && !string.IsNullOrWhiteSpace(Question);

    [RelayCommand(CanExecute = nameof(MayAsk))]
    private async Task Ask()
    {
        if (Model is not { } model) return;
        var asking = _asking = new CancellationTokenSource();
        var place = _current() is { } open ? $"You have {open.Key} open." : "";
        var exchange = new Exchange(Question.Trim(), place);
        var before = _turns.Count;
        Question = "";
        IsWorking = true;
        Exchanges.Add(exchange);
        OnPropertyChanged(nameof(IsEmpty));
        _turns.Add(new Turn.Asked(place.Length > 0 ? $"{exchange.Question}\n\n({place})" : exchange.Question));
        try
        {
            await Answer(exchange, model, asking.Token);
        }
        catch (OperationCanceledException)
        {
            exchange.Problem = "Stopped.";
        }
        catch (AiException failure)
        {
            exchange.Problem = failure.Message;
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            exchange.Problem = $"{model.Name} stopped answering. Ask again, or choose another model.";
        }
        if (exchange.Problem.Length > 0 && _turns.Count > before) _turns.RemoveRange(before, _turns.Count - before);
        exchange.Status = "";
        exchange.IsWorking = false;
        if (asking == _asking) IsWorking = false;
    }

    private async Task Answer(Exchange exchange, AiModel model, CancellationToken cancel)
    {
        var chat = await Task.Run(() => _models.Connect(model), cancel);
        for (var round = 0; round < MostRounds; round++)
        {
            if (!_settings.MaySend(_connection.Id, model)) throw new AiException($"{model.Name} may no longer read {_connection.Name}.");
            exchange.Status = round > 0 ? "Thinking about what it found" : model.IsLocal ? $"Thinking. {model.Name} may need a moment to load." : "Thinking";
            var isStreaming = true;
            var text = new Progress<string>(piece =>
            {
                if (isStreaming && !cancel.IsCancellationRequested) exchange.Answer += piece;
            });
            Turn.Replied reply;
            try
            {
                var turns = _turns.ToArray();
                reply = await Task.Run(() => chat.Reply(_instructions, turns, Tools, ((IProgress<string>)text).Report, cancel), cancel);
            }
            finally
            {
                isStreaming = false;
            }
            cancel.ThrowIfCancellationRequested();
            exchange.Answer = reply.Text.Trim();
            _turns.Add(reply);
            if (reply.Calls.Count == 0)
            {
                if (exchange.Answer.Length == 0) throw new AiException($"{model.Name} gave no answer. Ask again, or choose another model.");
                return;
            }
            exchange.Status = "Looking things up";
            var results = await Task.WhenAll(reply.Calls.Select(call => LookUp(exchange, model, call, cancel)));
            cancel.ThrowIfCancellationRequested();
            _turns.Add(new Turn.LookedUp(results));
            exchange.Answer = "";
        }
        throw new AiException($"Stopped after {MostRounds} rounds of lookups without an answer. Ask about one queue or one error.");
    }

    private async Task<(ToolCall, ToolAnswer)> LookUp(Exchange exchange, AiModel model, ToolCall call, CancellationToken cancel)
    {
        var lookup = new Lookup(call, model.Name);
        exchange.Lookups.Add(lookup);
        var answer = await Task.Run(() => _lookups.Run(call.Name, call.Arguments, cancel), cancel);
        if (model.IsLocal && answer.Text.Length > LocalAnswerLength)
            answer = answer with { Text = $"{answer.Text[..LocalAnswerLength]}… (cut here, ask for fewer messages or a text to see the rest)" };
        lookup.Answer = answer;
        return (call, answer);
    }

    [RelayCommand]
    public void Stop() => _asking.Cancel();

    public void Abandon()
    {
        _isAbandoned = true;
        Stop();
    }

    [RelayCommand]
    private Task AskExample(string example) => AskNow(example);

    [RelayCommand]
    private void OpenLookup(Lookup lookup) => _open(lookup.Entity);

    [RelayCommand]
    private void Allow() => SetPermission(true);

    [RelayCommand]
    private void ChangePermission() => SetPermission(!HasPermission);

    private void SetPermission(bool isAllowed)
    {
        if (Model is not { } model) return;
        _settings.LetSend(_connection.Id, model.SendsTo, isAllowed);
        PermissionChanged();
    }

    public async Task FollowSettings()
    {
        await Look();
        if (Found.FirstOrDefault(m => m == _settings.Model) is { } chosen) Chosen = chosen;
    }

    public void PermissionChanged()
    {
        if (Model is not null && !HasPermission) Stop();
        OnPropertyChanged(nameof(HasPermission));
        OnPropertyChanged(nameof(NeedsPermission));
        OnPropertyChanged(nameof(CanAsk));
        OnPropertyChanged(nameof(IsEmpty));
        AskCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ToggleSetup() => WantsSetup = !WantsSetup;

    private async Task ServicesChanged(AiProvider provider, bool isSaved)
    {
        if (_looking is { IsCompleted: false } running) await running;
        await Look();
        if (isSaved && Exchanges.Count == 0 && Found.FirstOrDefault(m => m.Provider == provider) is { } added) Model = added;
    }

    [RelayCommand]
    private void ShowAiApps() => _showAiApps();

    [RelayCommand]
    public void Close() => _close();

    private static BusTool WithoutNamespace(BusTool tool)
    {
        var schema = JsonNode.Parse(tool.Schema)!;
        schema["properties"]!.AsObject().Remove("namespace");
        return tool with { Schema = schema.ToJsonString() };
    }
}

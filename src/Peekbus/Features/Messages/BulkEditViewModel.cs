using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Messages;

public enum BulkState { Waiting, Changes, Matches, NoField, NoFit, NoJson, NotSelected }

public sealed record BulkRow(BulkState State, string Now = "", string After = "")
{
    public static readonly BulkRow NotSelected = new(BulkState.NotSelected, "", "Not selected");
    public static readonly BulkRow Waiting = new(BulkState.Waiting);
    public static readonly BulkRow NoField = new(BulkState.NoField, "", "Doesn’t have this field");
    public static readonly BulkRow NoFit = new(BulkState.NoFit, "", "Can’t hold this value");
    public static readonly BulkRow NoJson = new(BulkState.NoJson, "", "Can’t be edited, not a JSON body");
    public bool IsChange => State == BulkState.Changes;
    public bool IsSame => !IsChange;
}

public sealed record BulkSource(long Key, BusMessage Message, MessageEdit? EditedBefore);

public sealed record BulkResult(long Key, BulkRow Row, string? Body)
{
    public IReadOnlyDictionary<string, string> Properties { get; init; } = MessageEdit.None;
}

public sealed partial class FieldChange(BulkEditViewModel owner) : ObservableObject
{
    public BulkEditViewModel Owner => owner;

    [ObservableProperty]
    private JsonField? _field;

    [ObservableProperty]
    private string? _value;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProblem))]
    private string _problem = "";

    [ObservableProperty]
    private bool _isFirst;

    [ObservableProperty]
    private bool _mayRemove;

    public bool HasProblem => Problem.Length > 0;
    public bool IsEmpty => Field is null || Value is null;
    public string? Literal => Field is { } chosen && Value is { } value ? JsonFields.Literal(chosen.Kind, value) : null;

    partial void OnFieldChanged(JsonField? value) => Check();
    partial void OnValueChanged(string? value) => Check();

    private void Check()
    {
        Problem = IsEmpty || Literal is not null ? "" : Field!.Kind == FieldKind.Number ? $"{Field.Label} is a number, so type a number" : $"{Field.Label} is true or false, so type one of them";
        owner.Touched();
    }

    [RelayCommand]
    private void Remove() => owner.Remove(this);
}

public sealed partial class BulkEditViewModel : ObservableObject
{
    private const long MostBytes = 64L * 1024 * 1024;
    private const long AtOnceBytes = 512 * 1024;
    private const int MostFields = 500;
    private const int LongestValue = 120;
    private const int MostItems = 5;
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(150);

    private readonly MessagesViewModel _messages;
    private IReadOnlyList<MessageRow> _rows = [];
    private List<(BulkSource Source, byte[]? Json)> _read = [];
    private int _version;
    private bool _isSettling;
    private bool _isOver;

    public BulkEditViewModel(MessagesViewModel messages)
    {
        _messages = messages;
        AddField();
    }

    public ObservableCollection<FieldChange> Changes { get; } = [];

    [ObservableProperty]
    private IReadOnlyList<JsonField> _fields = [];

    [ObservableProperty]
    private string _title = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))]
    private string _summary = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status)), NotifyCanExecuteChangedFor(nameof(ReviewCommand))]
    private string _holdReason = "";

    public string Detail { get; private set; } = "";
    public Task Working { get; private set; } = Task.CompletedTask;

    public event Action? ReviewAsked;

    public bool HasInput => Changes.Any(c => c.Value is { Length: > 0 });
    public string Status => HoldReason.Length > 0 ? HoldReason : Summary;
    private bool CanReview => HoldReason.Length == 0;

    [RelayCommand(CanExecute = nameof(CanReview))]
    private void Review() => ReviewAsked?.Invoke();

    [RelayCommand]
    private void Discard() => _messages.EndBulk(false);

    [RelayCommand]
    private void AddField()
    {
        Changes.Add(new FieldChange(this));
        Arrange();
    }

    internal void Remove(FieldChange change)
    {
        if (Changes.Count == 1) return;
        Changes.Remove(change);
        Arrange();
        Touched();
    }

    private void Arrange()
    {
        for (var i = 0; i < Changes.Count; i++) (Changes[i].IsFirst, Changes[i].MayRemove) = (i == 0, Changes.Count > 1);
    }

    internal void Over()
    {
        _isOver = true;
        _version++;
    }

    internal void Touched()
    {
        if (!_isSettling && !_isOver) Working = Update(false);
    }

    internal void Follow(IReadOnlyList<MessageRow> rows)
    {
        if (_isOver || rows.SequenceEqual(_rows)) return;
        _rows = rows;
        Working = Update(true);
    }

    private async Task Update(bool reads)
    {
        var mine = ++_version;
        Title = $"Edit {Plans.ActionPlan.Messages(_rows.Count)}";
        var bytes = _rows.Sum(r => (long)r.Message.Body.Length);
        if (bytes > MostBytes)
        {
            _read = [];
            Apply([], "These messages are too large to edit at once. Select fewer.");
            return;
        }
        var sources = reads || _read.Count != _rows.Count ? _rows.Select(r => _messages.SourceOf(r.Message)).ToList() : null;
        var wanted = Changes.Where(c => c.Field is { IsProperty: false }).GroupBy(c => c.Field!.Key).ToDictionary(g => g.Key, g => (g.Last().Field!.Label, Literal: g.Last().Literal is { } literal ? Encoding.UTF8.GetBytes(literal) : null));
        var properties = Changes.Where(c => c.Field is { IsProperty: true }).GroupBy(c => c.Field!.Property).ToDictionary(g => g.Key, g => g.Last() is { Literal: not null } last ? last.Value : null);
        var known = _read;
        (List<(BulkSource, byte[]?)> Read, IReadOnlyList<JsonField>? Fields, List<BulkResult> Results) work;
        if (bytes <= AtOnceBytes) work = Work();
        else
        {
            HoldReason = "Working out the changes";
            if (!reads) await Task.Delay(TypingPause);
            if (mine != _version) return;
            work = await Task.Run(Work);
            if (mine != _version) return;
        }
        _read = work.Read;
        if (work.Fields is { } fields) Offer(fields);
        Apply(work.Results, "");

        (List<(BulkSource, byte[]?)>, IReadOnlyList<JsonField>?, List<BulkResult>) Work()
        {
            var read = sources?.Select(s => (s, JsonOf(s))).ToList() ?? known;
            return (read, sources is null ? null : [.. FieldsOf(read.Select(r => r.Item2)), .. PropertiesOf(read.Select(r => r.Item1.Message))], [.. read.Select(r => Change(r.Item1, r.Item2, wanted, properties))]);
        }
    }

    private static byte[]? JsonOf(BulkSource source) =>
        !source.Message.IsEditable || source.Message.IsCut || source.EditedBefore?.Body is null && !System.Text.Unicode.Utf8.IsValid(source.Message.Body.Span) ? null
            : Encoding.UTF8.GetBytes(source.EditedBefore?.Body ?? InspectorViewModel.Format(source.Message));

    internal static IReadOnlyList<JsonField> FieldsOf(IEnumerable<byte[]?> bodies)
    {
        var kinds = new Dictionary<string, int[]>();
        foreach (var body in bodies)
        {
            if (body is null || JsonFields.Read(body) is not { } spots) continue;
            foreach (var spot in spots)
            {
                if (!kinds.TryGetValue(spot.Key, out var seen))
                {
                    if (kinds.Count == MostFields) continue;
                    kinds[spot.Key] = seen = new int[3];
                }
                if (spot.Type != JsonTokenType.Null) seen[(int)JsonFields.KindOf(spot.Type)]++;
            }
        }
        return [.. kinds.Select(k => new JsonField(k.Key, JsonFields.Label(k.Key), (FieldKind)Array.IndexOf(k.Value, k.Value.Max())))];
    }

    private static IReadOnlyList<JsonField> PropertiesOf(IEnumerable<BusMessage> messages)
    {
        var kinds = new Dictionary<string, int[]>();
        foreach (var property in messages.SelectMany(m => m.Properties))
        {
            if (!property.IsOwn || PropertyValue.KindOf(property.Raw) is not { } kind) continue;
            if (!kinds.TryGetValue(property.Name, out var seen))
            {
                if (kinds.Count == MostFields) continue;
                kinds[property.Name] = seen = new int[3];
            }
            seen[(int)kind]++;
        }
        return [.. kinds.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(k => JsonField.Of(k.Key, (FieldKind)Array.IndexOf(k.Value, k.Value.Max())))];
    }

    private static readonly IReadOnlyDictionary<string, string?> NoProperties = new Dictionary<string, string?>();

    internal static BulkResult Change(BulkSource source, byte[]? json, IReadOnlyDictionary<string, (string Label, byte[]? Literal)> wanted, IReadOnlyDictionary<string, string?>? properties = null)
    {
        properties ??= NoProperties;
        var spots = json is null ? null : JsonFields.Read(json);
        if (spots is null && properties.Count == 0 && (wanted.Count > 0 || !source.Message.Properties.Any(MayChange))) return new BulkResult(source.Key, BulkRow.NoJson, null);
        if (wanted.Count + properties.Count == 0) return new BulkResult(source.Key, BulkRow.Waiting, null);
        var found = wanted.Count == 0 || spots is null ? [] : spots.Where(s => wanted.ContainsKey(s.Key)).ToList();
        var held = properties.Count == 0 ? [] : source.Message.Properties.Where(p => properties.ContainsKey(p.Name) && MayChange(p)).ToList();
        if (found.Count + held.Count == 0) return new BulkResult(source.Key, BulkRow.NoField, null);
        var shared = wanted.Values.CountBy(w => LastPart(w.Label)).Where(c => c.Value > 1).Select(c => c.Key).ToHashSet();
        var now = Describe(s => Encoding.UTF8.GetString(json!, s.Start, s.Length), p => ShowProperty(p, Current(p)));
        if (found.All(s => wanted[s.Key].Literal is null) && held.All(p => properties[p.Name] is null)) return new BulkResult(source.Key, new BulkRow(BulkState.Waiting, now), null);
        if (held.Any(p => properties[p.Name] is { } text && PropertyValue.Fit(p.Raw, text) is null)) return new BulkResult(source.Key, BulkRow.NoFit with { Now = now }, null);
        var changing = found.Where(s => wanted[s.Key].Literal is { } literal && !json.AsSpan(s.Start, s.Length).SequenceEqual(literal)).ToList();
        var changed = held.Where(p => properties[p.Name] is { } text && !Equals(PropertyValue.Fit(p.Raw, text), PropertyValue.Fit(p.Raw, Current(p)))).ToList();
        if (changing.Count + changed.Count == 0) return new BulkResult(source.Key, new BulkRow(BulkState.Matches, now, "Already the same"), null);
        var after = Describe(s => wanted[s.Key].Literal is { } literal ? Encoding.UTF8.GetString(literal) : Encoding.UTF8.GetString(json!, s.Start, s.Length), p => ShowProperty(p, properties[p.Name] ?? Current(p)));
        var body = changing.Count == 0 ? source.EditedBefore?.Body : Encoding.UTF8.GetString(JsonFields.Replace(json, changing.Select(s => (s, wanted[s.Key].Literal!))));
        return new BulkResult(source.Key, new BulkRow(BulkState.Changes, now, after), body) { Properties = changed.Count == 0 ? source.EditedBefore?.Properties ?? MessageEdit.None : Merge() };

        string Current(MessageProperty property) => source.EditedBefore?.Properties.GetValueOrDefault(property.Name) ?? property.Value;

        Dictionary<string, string> Merge()
        {
            var values = new Dictionary<string, string>(source.EditedBefore?.Properties ?? MessageEdit.None);
            foreach (var property in changed) values[property.Name] = PropertyValue.KindOf(property.Raw) == FieldKind.Text ? properties[property.Name]! : properties[property.Name]!.Trim();
            return values;
        }

        string ShortLabel(string key) => wanted[key].Label is var label && shared.Contains(LastPart(label)) ? label : LastPart(label);

        string Describe(Func<FieldSpot, string> text, Func<MessageProperty, string> value)
        {
            var isAlone = wanted.Count + properties.Count == 1;
            if (isAlone && found is [var only] && !JsonFields.IsInList(only.Key)) return Shorten(text(only));
            return string.Join(", ", found.GroupBy(s => s.Key).Select(g => $"{(isAlone ? "" : $"{ShortLabel(g.Key)}: ")}{(JsonFields.IsInList(g.Key) ? List([.. g]) : Shorten(text(g.Last())))}")
                .Concat(held.Select(p => $"{(isAlone ? "" : $"{Plain.Show(p.Name)}: ")}{Shorten(value(p))}")));

            string List(IReadOnlyList<FieldSpot> items) => $"[{string.Join(", ", items.Take(MostItems).Select(i => Shorten(text(i))))}{(items.Count > MostItems ? $", {items.Count - MostItems:N0} more" : "")}]";
        }
    }

    private static bool MayChange(MessageProperty property) => property.IsOwn && PropertyValue.KindOf(property.Raw) is not null;

    private static string ShowProperty(MessageProperty property, string value) => PropertyValue.KindOf(property.Raw) switch
    {
        FieldKind.Text => $"\"{value}\"",
        FieldKind.YesNo => value.Trim().ToLowerInvariant(),
        _ => value.Trim(),
    };

    private static string LastPart(string label) => label[(label.LastIndexOf('.') + 1)..];

    private static string Shorten(string value) => Plain.Show(value.Length <= LongestValue ? value : $"{value[..LongestValue]}…");

    private void Offer(IReadOnlyList<JsonField> fields)
    {
        var chosen = Changes.Select(c => c.Field).ToList();
        List<JsonField> all = [.. fields, .. chosen.OfType<JsonField>().Where(c => fields.All(f => f.Key != c.Key)).DistinctBy(c => c.Key)];
        if (all.SequenceEqual(Fields)) return;
        _isSettling = true;
        Fields = all;
        for (var i = 0; i < chosen.Count; i++) Changes[i].Field = chosen[i] is { } old ? all.First(f => f.Key == old.Key) : null;
        _isSettling = false;
        if (Changes.Any(c => c.Field is { } now && chosen.OfType<JsonField>().Any(o => o.Key == now.Key && o.Kind != now.Kind))) Touched();
    }

    private void Apply(IReadOnlyList<BulkResult> results, string problem)
    {
        var counts = results.CountBy(r => r.Row.State).ToDictionary();
        int Of(BulkState state) => counts.GetValueOrDefault(state);
        var isWaiting = Changes.All(c => c.IsEmpty);
        var isBroken = Changes.FirstOrDefault(c => c.HasProblem);
        var applied = isBroken is null ? results : [.. results.Select(r => r with { Row = r.Row.IsChange ? new BulkRow(BulkState.Waiting, r.Row.Now) : r.Row, Body = null, Properties = MessageEdit.None })];
        Summary = problem.Length > 0 || isWaiting || isBroken is not null ? "" : string.Join(", ", new[]
        {
            $"{Of(BulkState.Changes):N0} will change",
            Of(BulkState.Matches) is > 0 and var same ? $"{same:N0} already match{(same == 1 ? "es" : "")}" : "",
            Of(BulkState.NoField) is > 0 and var none ? $"{none:N0} without {(Changes.Count(c => !c.IsEmpty) > 1 ? "these fields" : "this field")}" : "",
            Of(BulkState.NoFit) is > 0 and var unfit ? $"{unfit:N0} can’t hold {(Changes.Count(c => !c.IsEmpty) > 1 ? "these values" : "this value")}" : "",
            Of(BulkState.NoJson) is > 0 and var other ? $"{other:N0} not JSON" : "",
        }.Where(t => t.Length > 0));
        Detail = string.Join(", ", Changes.Where(c => c.Literal is not null).GroupBy(c => c.Field!.Key).Select(g => $"{g.Last().Field!.Label} becomes {Shorten(g.Last().Literal!)}"));
        _messages.ApplyBulk(applied);
        HoldReason = problem.Length > 0 ? problem
            : _rows.Count == 0 ? "Select the messages to edit"
            : isBroken is not null ? isBroken.Problem
            : results.Count > 0 && Of(BulkState.NoJson) == results.Count ? "None of these messages has a JSON body or properties, so they can’t be edited together"
            : Changes.Any(c => c.IsEmpty) ? "Choose a field and type its new value"
            : Of(BulkState.Changes) == 0 ? "This changes none of the selected messages"
            : "";
    }
}

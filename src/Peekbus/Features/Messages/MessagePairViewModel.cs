using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Messages;

public sealed record PairRow(string Name, string Left, string Right, bool Differs)
{
    private const int LongestShown = 2_000;
    private const int LeadIn = 40;

    public string Heading { get; init; } = "";
    public string Gap { get; init; } = "";
    public bool IsHeading => Heading.Length > 0;
    public bool IsGap => Gap.Length > 0;
    public bool IsRow => !IsHeading && !IsGap;
    public bool HasName => Name.Length > 0;
    public bool IsMissingLeft { get; init; }
    public bool IsMissingRight { get; init; }
    public string ShownLeft => Cut(Left, Right);
    public string ShownRight => Cut(Right, Left);
    public string Spoken => IsHeading ? Heading : IsGap ? Gap
        : $"{(HasName ? $"{Name}, " : "")}{(!Differs ? $"same: {ShownLeft}" : $"different: {(IsMissingLeft ? "nothing" : ShownLeft)}, and {(IsMissingRight ? "nothing" : ShownRight)}")}";

    private static string Cut(string text, string other)
    {
        if (text.Length <= LongestShown) return text;
        var from = Math.Max(0, text.AsSpan().CommonPrefixLength(other) - LeadIn);
        if (from >= text.Length - LeadIn) from = 0;
        return $"{(from > 0 ? "…" : "")}{text.AsSpan(from, Math.Min(LongestShown, text.Length - from))}{(from + LongestShown < text.Length ? "…" : "")}";
    }
}

public sealed partial class MessagePairViewModel : ObservableObject
{
    private const int Context = 2;

    private readonly Action _close;
    private readonly IReadOnlyList<PairRow> _facts;
    private readonly IReadOnlyList<PairRow> _properties;
    private readonly IReadOnlyList<PairRow> _body;

    public MessagePairViewModel(BusMessage left, string? leftEdit, BusMessage right, string? rightEdit, Action close, Func<BusMessage, IReadOnlyList<MessageProperty>>? properties = null)
    {
        _close = close;
        (LeftTitle, RightTitle) = (Named(left, leftEdit), Named(right, rightEdit));
        _facts = Join(Facts(left), Facts(right));
        _properties = Join(Of(left), Of(right));
        _body = Lines(leftEdit ?? InspectorViewModel.Format(left), rightEdit ?? InspectorViewModel.Format(right));
        Show();

        IEnumerable<(string, string)> Of(BusMessage message) => (properties?.Invoke(message) ?? message.Properties).Select(p => (p.Name, p.Value));
    }

    public string LeftTitle { get; }
    public string RightTitle { get; }

    [ObservableProperty]
    private bool _showsAll;

    [ObservableProperty]
    private IReadOnlyList<PairRow> _rows = [];

    public string Summary => (_facts.Concat(_properties).Count(r => r.Differs), _body.Count(r => r.Differs)) switch
    {
        (0, 0) => "No differences",
        (var details, 0) => $"The bodies are the same, {Count(details, "detail")} differ{(details == 1 ? "s" : "")}",
        (0, var lines) => $"{Count(lines, "body line")} differ{(lines == 1 ? "s" : "")}, the rest is the same",
        var (details, lines) => $"{Count(lines, "body line")} and {Count(details, "detail")} differ",
    };

    partial void OnShowsAllChanged(bool value) => Show();

    [RelayCommand]
    public void Close() => _close();

    private void Show() => Rows = [.. Section("Body", _body, Context), .. Section("Properties", _properties, 0), .. Section("Details", _facts, 0)];

    private IEnumerable<PairRow> Section(string name, IReadOnlyList<PairRow> rows, int context)
    {
        if (rows.Count == 0) yield break;
        yield return new PairRow("", "", "", false) { Heading = name };
        if (context == 0 && !ShowsAll) rows = [.. rows.OrderByDescending(r => r.Differs)];
        var isShown = new bool[rows.Count];
        for (var i = 0; i < rows.Count; i++)
            if (ShowsAll || rows[i].Differs)
                for (var near = Math.Max(0, i - context); near <= Math.Min(rows.Count - 1, i + context); near++) isShown[near] = true;
        for (var i = 0; i < rows.Count;)
        {
            if (isShown[i])
            {
                yield return rows[i++];
                continue;
            }
            var from = i;
            while (i < rows.Count && !isShown[i]) i++;
            yield return new PairRow("", "", "", false) { Gap = Same(i - from, i - from == rows.Count, context > 0) };
        }
    }

    private static string Same(int count, bool isAll, bool isBody) => (isAll, count) switch
    {
        (true, _) => "All the same",
        (_, 1) => isBody ? "1 line is the same" : "1 other is the same",
        _ => isBody ? $"{count:N0} lines are the same" : $"{count:N0} others are the same",
    };

    private static string Count(int count, string what) => $"{count:N0} {what}{(count == 1 ? "" : "s")}";

    private static string Named(BusMessage message, string? edit) =>
        $"{message.Sequence.ToString(CultureInfo.InvariantCulture)}  {MessageRow.Shorten(message.Subject.Length > 0 ? message.Subject : "(no subject)")}{(edit is null ? "" : ", with your edit")}";

    private static IEnumerable<(string, string)> Facts(BusMessage message) =>
        InspectorViewModel.Describe(message).Select(f => (f.Name, f.Value)).Prepend(("Subject", message.Subject))
            .Append(("Tries", message.DeliveryCount.ToString(CultureInfo.InvariantCulture)))
            .Append(("Size", $"{message.Size:N0} bytes")).Where(f => f.Item2.Length > 0);

    private static IReadOnlyList<PairRow> Join(IEnumerable<(string Name, string Value)> left, IEnumerable<(string Name, string Value)> right)
    {
        var theirs = right.DistinctBy(r => r.Name).ToList();
        var known = theirs.ToDictionary(r => r.Name, r => r.Value);
        var mine = left.DistinctBy(l => l.Name).ToList();
        var names = mine.Select(l => l.Name).ToHashSet();
        return
        [
            .. mine.Select(l => known.TryGetValue(l.Name, out var other) ? new PairRow(l.Name, l.Value, other, l.Value != other) : new PairRow(l.Name, l.Value, "", true) { IsMissingRight = true }),
            .. theirs.Where(r => !names.Contains(r.Name)).Select(r => new PairRow(r.Name, "", r.Value, true) { IsMissingLeft = true }),
        ];
    }

    internal static IReadOnlyList<PairRow> Lines(string left, string right)
    {
        if (left.Length + right.Length == 0) return [];
        var (a, b) = (LineChanges.Lines(left), LineChanges.Lines(right));
        var rows = new List<PairRow>();
        var (onlyLeft, onlyRight) = (new List<string>(), new List<string>());
        foreach (var pair in LineChanges.Match(a, b))
        {
            if (pair.IsMatch)
            {
                Settle();
                rows.Add(new PairRow("", a[pair.Left!.Value], b[pair.Right!.Value], false));
            }
            else if (pair.Left is { } l) onlyLeft.Add(a[l]);
            else onlyRight.Add(b[pair.Right!.Value]);
        }
        Settle();
        return rows;

        void Settle()
        {
            var next = 0;
            foreach (var line in onlyLeft)
            {
                var at = onlyLeft.Count == onlyRight.Count ? next : onlyRight.FindIndex(next, r => KeyOf(r) is { Length: > 0 } key && key == KeyOf(line));
                if (at < 0)
                {
                    rows.Add(new PairRow("", line, "", true) { IsMissingRight = true });
                    continue;
                }
                while (next < at) rows.Add(new PairRow("", "", onlyRight[next++], true) { IsMissingLeft = true });
                rows.Add(new PairRow("", line, onlyRight[next++], true));
            }
            while (next < onlyRight.Count) rows.Add(new PairRow("", "", onlyRight[next++], true) { IsMissingLeft = true });
            onlyLeft.Clear();
            onlyRight.Clear();
        }
    }

    private static string KeyOf(string line) => line.IndexOf("\": ", StringComparison.Ordinal) is > 0 and var end ? line[..end] : "";
}

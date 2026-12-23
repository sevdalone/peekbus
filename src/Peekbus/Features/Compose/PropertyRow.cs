using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Peekbus.Features.Bus;

namespace Peekbus.Features.Compose;

public enum PropertyKind { Text, Number, TrueOrFalse, Date }

public sealed partial class PropertyRow : ObservableObject
{
    private readonly MessageProperty? _original;
    private readonly PropertyKind _originalKind;

    [ObservableProperty]
    private string _name = "";

    [ObservableProperty]
    private string _text = "";

    [ObservableProperty]
    private int _kindIndex;

    [ObservableProperty]
    private string _error = "";

    public PropertyRow()
    {
    }

    public PropertyRow(MessageProperty original)
    {
        _original = original;
        _originalKind = original.Raw switch
        {
            bool => PropertyKind.TrueOrFalse,
            byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => PropertyKind.Number,
            DateTime or DateTimeOffset => PropertyKind.Date,
            _ => PropertyKind.Text,
        };
        (_name, _text, _kindIndex) = (original.Name, original.Value, (int)_originalKind);
    }

    public bool IsBlank => Name.Trim().Length == 0 && Text.Length == 0;

    public object? Value()
    {
        var kind = (PropertyKind)KindIndex;
        if (_original?.Raw is { } raw && kind == _originalKind && Text == _original.Value) return raw;
        var text = Text.Trim();
        return kind switch
        {
            PropertyKind.Number when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole) => whole,
            PropertyKind.Number when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) => number,
            PropertyKind.TrueOrFalse when bool.TryParse(text, out var answer) => answer,
            PropertyKind.Date when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date) => date,
            PropertyKind.Text => Text,
            _ => null,
        };
    }

    public string Check(IEnumerable<PropertyRow> all)
    {
        if (IsBlank) return "";
        if (Name.Trim().Length == 0) return "Give it a name";
        if (all.Any(o => o != this && o.Name.Trim() == Name.Trim())) return "Another property has this name";
        return Value() is not null ? "" : (PropertyKind)KindIndex switch
        {
            PropertyKind.Number => "Use a number such as 12 or 3.5",
            PropertyKind.TrueOrFalse => "Use true or false",
            _ => "Use a date such as 2027-01-31 09:00",
        };
    }
}

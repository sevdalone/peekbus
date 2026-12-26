using System.Globalization;

namespace Peekbus.Features.Bus;

public enum FieldKind { Text, Number, YesNo }

public static class PropertyValue
{
    public static FieldKind? KindOf(object? value) => value switch
    {
        null or string => FieldKind.Text,
        bool => FieldKind.YesNo,
        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => FieldKind.Number,
        _ => null,
    };

    public static object? Fit(object? original, string text)
    {
        const NumberStyles whole = NumberStyles.AllowLeadingSign;
        var plain = CultureInfo.InvariantCulture;
        var typed = text.Trim();
        return original switch
        {
            null or string => text,
            bool => bool.TryParse(typed, out var yes) ? yes : null,
            byte => byte.TryParse(typed, whole, plain, out var number) ? number : null,
            sbyte => sbyte.TryParse(typed, whole, plain, out var number) ? number : null,
            short => short.TryParse(typed, whole, plain, out var number) ? number : null,
            ushort => ushort.TryParse(typed, whole, plain, out var number) ? number : null,
            int => int.TryParse(typed, whole, plain, out var number) ? number : null,
            uint => uint.TryParse(typed, whole, plain, out var number) ? number : null,
            long => long.TryParse(typed, whole, plain, out var number) ? number : null,
            ulong => ulong.TryParse(typed, whole, plain, out var number) ? number : null,
            float => float.TryParse(typed, NumberStyles.Float, plain, out var number) && float.IsFinite(number) ? number : null,
            double => double.TryParse(typed, NumberStyles.Float, plain, out var number) && double.IsFinite(number) ? number : null,
            decimal => decimal.TryParse(typed, NumberStyles.Float, plain, out var number) ? number : null,
            _ => null,
        };
    }

    public static object Widen(object? original, string text) =>
        Fit(original, text) ?? (KindOf(original) == FieldKind.Number ? Fit(0L, text) ?? Fit(0d, text) : null) ?? text;
}

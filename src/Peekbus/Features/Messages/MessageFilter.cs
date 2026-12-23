using Peekbus.Features.Bus;

namespace Peekbus.Features.Messages;

public sealed record MessageFilter(string Error, string Text)
{
    public static MessageFilter None { get; } = new("", "");

    public bool IsEmpty => Error.Length == 0 && Text.Length == 0;

    public Func<BusMessage, bool> Compile()
    {
        var search = new BodySearch(Text);
        return message =>
            (Error.Length == 0 || message.Error.Contains(Error, StringComparison.OrdinalIgnoreCase)) &&
            (Text.Length == 0
             || search.Matches(message.Body.Span)
             || message.Subject.Contains(Text, StringComparison.OrdinalIgnoreCase)
             || message.MessageId.Contains(Text, StringComparison.OrdinalIgnoreCase)
             || message.CorrelationId.Contains(Text, StringComparison.OrdinalIgnoreCase)
             || message.SessionId.Contains(Text, StringComparison.OrdinalIgnoreCase));
    }
}

using Peekbus.Features.Bus;

namespace Peekbus.Features.Messages;

public sealed record MessageFilter(string Error, string Text, bool IsExactError = false)
{
    public static MessageFilter None { get; } = new("", "");

    public MessageField Field { get; init; } = MessageField.Error;
    public bool IsBlank { get; init; }
    public bool IsEmpty => Error.Length == 0 && Text.Length == 0 && !IsBlank;

    public Func<BusMessage, bool> Compile()
    {
        var matches = CompileText();
        return message => MatchesError(Field.Read(message)) && matches(message);
    }

    public Func<BusMessage, bool> CompileText()
    {
        if (Text.Length == 0) return _ => true;
        var search = new BodySearch(Text);
        return message => search.Matches(message.Body.Span) || Details(message).Any(Has);
    }

    public bool MatchesError(string error) =>
        IsBlank ? error.Length == 0 : Error.Length == 0 || (IsExactError ? error == Error : error.Contains(Error, StringComparison.OrdinalIgnoreCase));

    private bool Has(string value) => value.Contains(Text, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Details(BusMessage message)
    {
        yield return message.Subject;
        yield return message.MessageId;
        yield return message.CorrelationId;
        yield return message.SessionId;
        yield return message.DeadLetterReason;
        yield return message.DeadLetterDescription;
        foreach (var property in message.Properties) yield return property.Value;
    }
}

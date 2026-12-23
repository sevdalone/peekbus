using Peekbus.Features.Bus;
using Peekbus.Features.Messages;

namespace Peekbus.Features.Commands;

public abstract record Intent
{
    public sealed record Open(BusEntity Entity, Shelf Shelf) : Intent;
    public sealed record Find(BusEntity Entity, Shelf Shelf, string Text) : Intent;
    public sealed record Resend(BusEntity Entity, MessageFilter Filter) : Intent;
    public sealed record Delete(BusEntity Entity, MessageFilter Filter) : Intent;
    public sealed record Purge(BusEntity Entity, Shelf Shelf) : Intent;
    public sealed record Unlock : Intent;
    public sealed record MakeReadOnly : Intent;
    public sealed record Refresh : Intent;
    public sealed record Connect : Intent;
}

public sealed record Suggestion(string Title, string Detail, string Icon, Intent Intent);

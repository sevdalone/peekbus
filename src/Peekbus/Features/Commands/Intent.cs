using Peekbus.Features.Bus;
using Peekbus.Features.Connections;
using Peekbus.Features.Messages;

namespace Peekbus.Features.Commands;

public abstract record Intent
{
    public sealed record Open(BusEntity Entity, Shelf Shelf) : Intent;
    public sealed record Find(BusEntity Entity, Shelf Shelf, string Text) : Intent;
    public sealed record FindEverywhere(string Text) : Intent;
    public sealed record Resend(BusEntity Entity, MessageFilter Filter) : Intent;
    public sealed record Delete(BusEntity Entity, MessageFilter Filter) : Intent;
    public sealed record Purge(BusEntity Entity, Shelf Shelf) : Intent;
    public sealed record Compose(BusEntity Entity) : Intent;
    public sealed record Unlock : Intent;
    public sealed record MakeReadOnly : Intent;
    public sealed record Refresh : Intent;
    public sealed record Export : Intent;
    public sealed record Import : Intent;
    public sealed record Connect : Intent;
    public sealed record AiApps : Intent;
    public sealed record Settings : Intent;
    public sealed record FlowMap : Intent;
    public sealed record CompareConnections : Intent;
    public sealed record RemovedMessages : Intent;
    public sealed record Ask(string Question) : Intent;
    public sealed record Switch(Connection Connection) : Intent;
}

public sealed record Suggestion(string Title, string Detail, string Icon, Intent Intent);

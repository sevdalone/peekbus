namespace Peekbus.Features.Bus;

public sealed record Listing(IReadOnlyList<BusEntity> Entities, int TopicsRead, int Topics)
{
    public double Percent => Topics == 0 ? 100 : 100.0 * TopicsRead / Topics;
    public string Text => $"Reading subscriptions, {TopicsRead:N0} of {Topics:N0} {(Topics == 1 ? "topic" : "topics")}";
}

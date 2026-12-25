using Peekbus.Features.Connections;

namespace Peekbus.Features.Messages;

public sealed class QueueViews(ConnectionStore store, Connection connection)
{
    private readonly Dictionary<string, QueueView> _views = store.Views(connection);

    public QueueView For(string queue) => _views.GetValueOrDefault(queue, QueueView.Usual);

    public void Keep(string queue, QueueView view)
    {
        if (view.Group.IsError && view.Columns.Count == 0) _views.Remove(queue);
        else _views[queue] = view;
        store.KeepViews(connection, _views);
    }
}

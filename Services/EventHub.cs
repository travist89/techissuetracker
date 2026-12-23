using System.Collections.Concurrent;
using System.Threading.Channels;

namespace TechIssueTracker.Services;

public class EventHub
{
    private readonly ConcurrentDictionary<Guid, Channel<string>> _clients = new();

    public (Guid Id, ChannelReader<string> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<string>();
        _clients[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_clients.TryRemove(id, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    public void Notify(string eventName = "refresh")
    {
        foreach (var ch in _clients.Values)
        {
            ch.Writer.TryWrite(eventName);
        }
    }
}

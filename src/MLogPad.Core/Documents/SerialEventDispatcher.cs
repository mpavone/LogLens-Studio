using System.Diagnostics;
using System.Threading.Channels;

namespace MLogPad.Core.Documents;

/// <summary>
/// Raises <see cref="ITextDocument.Changed"/> in posting order on one background task, never on
/// the poster's (indexing) thread. Each handler runs isolated: an exception is traced and never
/// stops delivery to other handlers or the poster.
/// </summary>
internal sealed class SerialEventDispatcher
{
    private readonly Channel<DocumentChangedEventArgs> _channel =
        Channel.CreateUnbounded<DocumentChangedEventArgs>(new UnboundedChannelOptions { SingleReader = true });
    private readonly object _sender;
    private readonly Func<EventHandler<DocumentChangedEventArgs>?> _handlers;
    private volatile bool _completed;

    /// <param name="sender">The event sender.</param>
    /// <param name="handlers">Returns the current subscribers, read at delivery time.</param>
    public SerialEventDispatcher(object sender, Func<EventHandler<DocumentChangedEventArgs>?> handlers)
    {
        _sender = sender;
        _handlers = handlers;
        _ = Task.Run(PumpAsync);
    }

    public void Post(DocumentChangedEventArgs args) => _channel.Writer.TryWrite(args);

    /// <summary>Stops delivery without waiting; events still queued are dropped.</summary>
    public void Complete()
    {
        _completed = true;
        _channel.Writer.TryComplete();
    }

    private async Task PumpAsync()
    {
        await foreach (var args in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var handlers = _handlers();
            if (handlers is null) continue;
            foreach (EventHandler<DocumentChangedEventArgs> handler in handlers.GetInvocationList())
            {
                if (_completed) return;
                try
                {
                    handler(_sender, args);
                }
                catch (Exception e)
                {
                    Trace.TraceError($"Document change handler failed: {e}");
                }
            }
        }
    }
}

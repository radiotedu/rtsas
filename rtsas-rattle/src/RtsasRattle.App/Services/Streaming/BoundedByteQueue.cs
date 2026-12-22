using System.Threading.Channels;

namespace RtsasRattle.Services.Streaming;

/// <summary>
/// A bounded, thread-safe byte queue for one listener. Enqueue never blocks the
/// source ingest loop, and waiting for audio is fully asynchronous so idle
/// listeners do not consume thread-pool threads. If a listener falls too far
/// behind, TryEnqueue fails and the server disconnects only that listener.
/// </summary>
public sealed class BoundedByteQueue
{
    private readonly Channel<byte[]> _queue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false
    });
    private readonly object _sync = new();
    private readonly long _maxBytes;
    private long _bytes;
    private bool _completed;

    public BoundedByteQueue(long maxBytes) => _maxBytes = maxBytes;

    public bool TryEnqueue(byte[] chunk)
    {
        if (chunk.Length == 0)
            return true;
        lock (_sync)
        {
            if (_completed || _bytes + chunk.Length > _maxBytes)
                return false;
            _bytes += chunk.Length;
            if (!_queue.Writer.TryWrite(chunk))
            {
                _bytes -= chunk.Length;
                return false;
            }
            return true;
        }
    }

    public async ValueTask<byte[]?> TakeAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_queue.Reader.TryRead(out var item))
                {
                    lock (_sync)
                        _bytes -= item.Length;
                    return item;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ChannelClosedException) { }
        return null;
    }

    public void Complete()
    {
        lock (_sync)
        {
            if (_completed)
                return;
            _completed = true;
            _queue.Writer.TryComplete();
        }
    }
}

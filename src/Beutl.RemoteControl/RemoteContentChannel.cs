using System.Buffers.Binary;
using System.Threading.Channels;

namespace Beutl.RemoteControl;

// Contents and the file on this computer that has them, or that is to get them.
public sealed record RemoteContentFile(RemoteContent Content, string Path);

// Is told about contents that are being got.
internal interface IRemoteContentTarget
{
    // False when the contents are here already. End follows for each one that begins, whatever becomes of it.
    Task<bool> BeginAsync(RemoteContentFile file, CancellationToken cancellationToken);

    // Bytes that are here now, first of all those from an earlier attempt.
    void Arrive(long bytes);

    void End(RemoteContentFile file, bool isHere);
}

// The direct connection has ended, or there is none. What has arrived stays, so another one goes on from there.
internal sealed class RemoteContentConnectionException(Exception? innerException = null)
    : IOException("There is no direct connection to the other computer.", innerException);

// What travels on a direct connection, once both computers have shown that they know its secret. Either one asks the other
// for contents, and gets them in the order in which it asked. It asks ahead, so that small files do not wait for each other.
internal sealed class RemoteContentChannel : IAsyncDisposable
{
    // How many contents one side may have asked for that have not ended yet.
    private const int MaxRequests = 64;
    private const int RequestLength = RemoteContent.HashLength + 2 * sizeof(long);
    private readonly RemoteContentStream _stream;
    private readonly Func<string, string?> _find;
    private readonly Action<string, long>? _served;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _getGate = new(1);
    private readonly SemaphoreSlim _slots = new(MaxRequests);
    private readonly Queue<Arriving> _arriving = new();
    private readonly Channel<Request> _requests = Channel.CreateBounded<Request>(new BoundedChannelOptions(MaxRequests) { SingleReader = true });
    private readonly Task _run;
    private Exception? _failure;
    private bool _closed;

    // find gives the file with the contents of a hash, or null when the other computer may not have them. served tells how
    // many bytes of the contents of a hash have been sent, counted from their start.
    internal RemoteContentChannel(RemoteContentStream stream, Func<string, string?> find, Action<string, long>? served = null)
    {
        _stream = stream;
        _find = find;
        _served = served;
        _run = Task.Run(RunAsync);
    }

    internal bool IsClosed { get { lock (_arriving) return _closed; } }

    // Gets the contents into their files, and returns those that the other computer does not have, or that are something
    // else there by now. Cancelling ends the connection, as what is on its way cannot be called back.
    internal async Task<IReadOnlyList<RemoteContent>> GetAsync(IReadOnlyList<RemoteContentFile> files, IRemoteContentTarget target,
        CancellationToken cancellationToken)
    {
        await _getGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (_stop.IsCancellationRequested)
        {
            _getGate.Release();
            throw new RemoteContentConnectionException(_failure);
        }
        var gets = new List<Task<bool>>();
        CancellationTokenRegistration cancelling = cancellationToken.UnsafeRegister(static channel => ((RemoteContentChannel)channel!).Stop(), this);
        try
        {
            foreach (RemoteContentFile file in files)
            {
                gets.Add(await StartAsync(file, target).ConfigureAwait(false));
                // The rest would only fail as well.
                if (gets.Exists(get => get.IsFaulted)) break;
            }
            bool[] isHere = await Task.WhenAll(gets).ConfigureAwait(false);
            return [.. files.Zip(isHere).Where(pair => !pair.Second).Select(pair => pair.First.Content)];
        }
        catch (Exception ex)
        {
            // Those that were asked for end with the connection.
            Stop();
            await ((Task)Task.WhenAll(gets)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
            // What went wrong on this computer, such as a full drive, says more than that the connection has ended.
            Exception cause = gets.Select(get => get.Exception?.InnerException)
                .FirstOrDefault(inner => inner is not (null or RemoteContentConnectionException or OperationCanceledException)) ?? ex;
            if (cause is OperationCanceledException) throw new RemoteContentConnectionException(cause);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(cause);
            throw;
        }
        finally
        {
            await cancelling.DisposeAsync().ConfigureAwait(false);
            _getGate.Release();
        }
    }

    // Asks for the contents. The task that it returns ends once they are in place, or are known to be missing.
    private async Task<Task<bool>> StartAsync(RemoteContentFile file, IRemoteContentTarget target)
    {
        if (!await target.BeginAsync(file, _stop.Token).ConfigureAwait(false))
        {
            target.Arrive(file.Content.Size);
            return Task.FromResult(true);
        }
        RemotePartialContent? partial = null;
        bool hasSlot = false;
        try
        {
            await _slots.WaitAsync(_stop.Token).ConfigureAwait(false);
            hasSlot = true;
            partial = await RemotePartialContent.OpenAsync(file.Content, file.Path, _stop.Token).ConfigureAwait(false);
            target.Arrive(partial.Received);
            Task<bool> arrival = Task.FromResult(true);
            if (partial.Missing > 0)
            {
                var arriving = new Arriving(partial, target);
                lock (_arriving)
                {
                    if (_closed) throw new RemoteContentConnectionException(_failure);
                    _arriving.Enqueue(arriving);
                }
                arrival = arriving.End.Task;
                await _stream.SendAsync(RemoteContentRecord.Get, new Request(file.Content.Sha256, partial.Received, file.Content.Size).Write(),
                    _stop.Token).ConfigureAwait(false);
            }
            return FinishAsync(file, partial, arrival, target);
        }
        catch
        {
            if (partial is not null) await partial.DisposeAsync().ConfigureAwait(false);
            if (hasSlot) _slots.Release();
            target.End(file, isHere: false);
            throw;
        }
    }

    private async Task<bool> FinishAsync(RemoteContentFile file, RemotePartialContent partial, Task<bool> arrival, IRemoteContentTarget target)
    {
        bool isHere = false;
        try
        {
            isHere = await arrival.ConfigureAwait(false) && await partial.CompleteAsync().ConfigureAwait(false);
            return isHere;
        }
        finally
        {
            await partial.DisposeAsync().ConfigureAwait(false);
            _slots.Release();
            target.End(file, isHere);
        }
    }

    private async Task RunAsync()
    {
        Task reading = ReadAsync();
        Task serving = ServeAsync();
        Task ended = await Task.WhenAny(reading, serving).ConfigureAwait(false);
        Stop();
        await Task.WhenAll(reading, serving).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Arriving[] arriving;
        lock (_arriving)
        {
            _closed = true;
            _failure = ended.Exception?.InnerException;
            arriving = [.. _arriving];
            _arriving.Clear();
        }
        foreach (Arriving content in arriving) content.End.TrySetException(new RemoteContentConnectionException(_failure));
        await _stream.DisposeAsync().ConfigureAwait(false);
    }

    private async Task ReadAsync()
    {
        while (await _stream.ReceiveAsync(_stop.Token).ConfigureAwait(false) is var (type, payload))
        {
            switch (type)
            {
                case RemoteContentRecord.Get:
                    if (payload.Length != RequestLength || !_requests.Writer.TryWrite(Request.Read(payload.Span)))
                        throw new RemoteProtocolException("The other computer asked for contents in a wrong way, or for too many.");
                    break;
                case RemoteContentRecord.Data:
                    await ArriveAsync(payload).ConfigureAwait(false);
                    break;
                case RemoteContentRecord.Missing:
                    lock (_arriving)
                    {
                        if (!_arriving.TryDequeue(out Arriving? missing)) throw new RemoteProtocolException("Nothing was asked for.");
                        missing.End.TrySetResult(false);
                    }
                    break;
                default:
                    throw new RemoteProtocolException($"Unknown record: {type}.");
            }
        }
    }

    private async Task ArriveAsync(ReadOnlyMemory<byte> data)
    {
        Arriving? arriving;
        lock (_arriving) _arriving.TryPeek(out arriving);
        if (arriving is null || data.IsEmpty || data.Length > arriving.Partial.Missing)
            throw new RemoteProtocolException("The other computer sent more than was asked for.");
        try { await arriving.Partial.WriteAsync(data, _stop.Token).ConfigureAwait(false); }
        catch (Exception ex)
        {
            arriving.End.TrySetException(ex);
            throw;
        }
        arriving.Target.Arrive(data.Length);
        if (arriving.Partial.Missing > 0) return;
        lock (_arriving) _arriving.Dequeue();
        arriving.End.TrySetResult(true);
    }

    private async Task ServeAsync()
    {
        byte[] buffer = new byte[RemoteContentStream.MaxPayload];
        await foreach (Request request in _requests.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
        {
            await using FileStream? file = Open(request);
            long sent = request.Offset;
            while (file is not null && sent < request.Size)
            {
                int read;
                try
                {
                    read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, request.Size - sent)), _stop.Token).ConfigureAwait(false);
                }
                catch (IOException) { break; }
                if (read == 0) break;
                await _stream.SendAsync(RemoteContentRecord.Data, buffer.AsMemory(0, read), _stop.Token).ConfigureAwait(false);
                sent += read;
                _served?.Invoke(request.Sha256, sent);
            }
            if (file is null || sent < request.Size)
                await _stream.SendAsync(RemoteContentRecord.Missing, default, _stop.Token).ConfigureAwait(false);
        }
    }

    // Null when the contents are not there. That they are the right ones shows from the hash, on the other computer.
    private FileStream? Open(Request request)
    {
        if (_find(request.Sha256) is not { } path) return null;
        FileStream? file = null;
        try
        {
            file = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                BufferSize = 0,
            });
            if (file.Length == request.Size && request.Offset < request.Size)
            {
                file.Position = request.Offset;
                return file;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        file?.Dispose();
        return null;
    }

    private void Stop()
    {
        _stop.Cancel();
        _requests.Writer.TryComplete();
    }

    // No file is written any more afterwards.
    public async ValueTask DisposeAsync()
    {
        Stop();
        await _run.ConfigureAwait(false);
        await _getGate.WaitAsync().ConfigureAwait(false);
        _getGate.Release();
    }

    private sealed record Arriving(RemotePartialContent Partial, IRemoteContentTarget Target)
    {
        // True once all of it is here, and false when the other computer does not have it.
        public TaskCompletionSource<bool> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct Request(string Sha256, long Offset, long Size)
    {
        public byte[] Write()
        {
            byte[] payload = new byte[RequestLength];
            Convert.FromHexString(Sha256, payload, out _, out _);
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(RemoteContent.HashLength), Offset);
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(RemoteContent.HashLength + sizeof(long)), Size);
            return payload;
        }

        public static Request Read(ReadOnlySpan<byte> payload)
        {
            long offset = BinaryPrimitives.ReadInt64BigEndian(payload[RemoteContent.HashLength..]);
            long size = BinaryPrimitives.ReadInt64BigEndian(payload[(RemoteContent.HashLength + sizeof(long))..]);
            if (offset < 0 || size < 0) throw new RemoteProtocolException("The other computer asked for contents that cannot be.");
            return new Request(Convert.ToHexStringLower(payload[..RemoteContent.HashLength]), offset, size);
        }
    }
}

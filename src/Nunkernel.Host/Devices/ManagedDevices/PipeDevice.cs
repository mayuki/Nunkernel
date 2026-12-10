using System.Buffers;
using System.IO.Pipelines;

namespace Nunkernel.Devices;

/// <summary><see cref="ManagedDevice.FromPipe"/>: each open file is a pair of pipes and a call of the application's.</summary>
internal sealed class PipeDevice(Func<IDuplexPipe, CancellationToken, Task> serve, PipeOptions options) : ManagedDevice
{
    public override ValueTask<ManagedDeviceFile> OpenAsync(DeviceOpenContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult<ManagedDeviceFile>(new PipeFile(serve, options));
}

/// <summary>
/// An open file whose reads take what the application wrote to its Output and whose writes go to its Input. Readable
/// while the output has bytes or has ended; writable unless the input is past its pause threshold (a write is taken
/// whole, and the next one waits, or fails with EAGAIN, until the application has read enough of it).
/// </summary>
internal sealed class PipeFile : ManagedDeviceFile
{
    private readonly Pipe _input;  // what the guest writes
    private readonly Pipe _output; // what the guest reads
    private readonly CancellationTokenSource _closed = new();
    // A pipe's reader and writer each take one call at a time
    private readonly SemaphoreSlim _reading = new(1, 1), _writing = new(1, 1);
    private readonly Task _serve;
    // The readiness's inputs, and the readiness itself, change under _gate (so that the last value set is the newest)
    private readonly Lock _gate = new();
    private int _flushes;          // of the output
    private bool _outputReady;     // the output may have bytes (or has ended)
    private bool _inputFull;       // a write's flush waits for the application
    private bool _ended;           // serve returned
    private Task<FlushResult>? _inputFlush;

    public PipeFile(Func<IDuplexPipe, CancellationToken, Task> serve, PipeOptions options)
    {
        _input = new Pipe(options);
        _output = new Pipe(options);
        Readiness = PollEvents.Out;
        var pipe = new DuplexPipe(_input.Reader, new OutputWriter(this, _output.Writer));
        _serve = Task.Run(() => serve(pipe, _closed.Token));
        _ = _serve.ContinueWith(static (t, s) => ((PipeFile)s!).Ended(t), this, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private PollEvents Compute()
        => _ended ? PollEvents.In | PollEvents.Out | PollEvents.HangUp
            : (_outputReady ? PollEvents.In : 0) | (_inputFull ? 0 : PollEvents.Out);

    private void Update()
    {
        // Under _gate
        Readiness = Compute();
    }

    /// <summary>The application flushed or completed its output.</summary>
    private void OutputFlushed()
    {
        lock (_gate)
        {
            _flushes++;
            _outputReady = true;
            Update();
        }
    }

    /// <summary>A read found the output empty: unreadable, unless the application flushed since <paramref name="flushes"/>.</summary>
    private void Drained(int flushes)
    {
        lock (_gate)
        {
            if (_flushes != flushes) return;
            _outputReady = false;
            Update();
        }
    }

    private void Ended(Task serve)
    {
        Exception? error = serve.Exception?.InnerException;
        if (error is OperationCanceledException && _closed.IsCancellationRequested) error = null;
        // Hung up before the end of the output can be read
        lock (_gate)
        {
            _ended = true;
            Update();
        }
        _output.Writer.Complete(error);
        _input.Reader.Complete();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, DeviceIoContext io, CancellationToken cancellationToken)
    {
        if (buffer.IsEmpty) return 0;
        await _reading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reader = _output.Reader;
            while (true)
            {
                int flushes;
                lock (_gate) flushes = _flushes;
                if (!reader.TryRead(out var result))
                {
                    if (io.NonBlocking)
                    {
                        Drained(flushes);
                        throw new DeviceException(LinuxErrno.EAGAIN);
                    }
                    result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                var data = result.Buffer;
                if (data.IsEmpty)
                {
                    reader.AdvanceTo(data.End);
                    if (result.IsCompleted) return 0;
                    continue;
                }
                int n = (int)Math.Min(data.Length, buffer.Length);
                data.Slice(0, n).CopyTo(buffer.Span);
                bool more = data.Length > n;
                reader.AdvanceTo(data.GetPosition(n));
                if (!more && !result.IsCompleted) Drained(flushes);
                return n;
            }
        }
        finally
        {
            _reading.Release();
        }
    }

    public override async ValueTask<int> WriteAsync(ReadOnlyMemory<byte> data, DeviceIoContext io, CancellationToken cancellationToken)
    {
        if (data.IsEmpty) return 0;
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_inputFlush is { } pending)
            {
                if (!pending.IsCompleted)
                {
                    if (io.NonBlocking) throw new DeviceException(LinuxErrno.EAGAIN);
                    await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                _inputFlush = null;
                if (pending.Result.IsCompleted) throw new DeviceException(LinuxErrno.EPIPE);
            }
            lock (_gate)
            {
                if (_ended) throw new DeviceException(LinuxErrno.EPIPE);
            }
            var writer = _input.Writer;
            writer.Write(data.Span);
            // Without the token: the bytes are taken whatever happens to the caller
            var flush = writer.FlushAsync(CancellationToken.None);
            if (flush.IsCompleted)
            {
                if (flush.Result.IsCompleted) throw new DeviceException(LinuxErrno.EPIPE);
                return data.Length;
            }
            _inputFlush = flush.AsTask();
            lock (_gate)
            {
                _inputFull = true;
                Update();
            }
            _ = _inputFlush.ContinueWith(static (_, s) => ((PipeFile)s!).InputDrained(), this, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return data.Length;
        }
        finally
        {
            _writing.Release();
        }
    }

    private void InputDrained()
    {
        lock (_gate)
        {
            _inputFull = false;
            Update();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        _closed.Cancel();
        _input.Writer.Complete();
        _output.Reader.Complete();
        try
        {
            await _serve.ConfigureAwait(false);
        }
        catch
        {
            // The guest has gone: nobody reads the error
        }
    }

    private sealed class DuplexPipe(PipeReader input, PipeWriter output) : IDuplexPipe
    {
        public PipeReader Input => input;
        public PipeWriter Output => output;
    }

    /// <summary>The application's Output: its flushes make the file readable.</summary>
    private sealed class OutputWriter(PipeFile file, PipeWriter inner) : PipeWriter
    {
        public override void Advance(int bytes) => inner.Advance(bytes);

        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);

        public override void CancelPendingFlush() => inner.CancelPendingFlush();

        public override bool CanGetUnflushedBytes => inner.CanGetUnflushedBytes;

        public override long UnflushedBytes => inner.UnflushedBytes;

        public override void Complete(Exception? exception = null)
        {
            inner.Complete(exception);
            file.OutputFlushed();
        }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            var result = inner.FlushAsync(cancellationToken);
            file.OutputFlushed();
            return result;
        }
    }
}

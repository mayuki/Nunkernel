using System.Diagnostics;
using System.Globalization;

namespace Nunkernel.Containers.Sandboxes;

/// <summary>
/// Helper processes kept ready (<see cref="ContainerEngineOptions.WarmSandboxHelpers"/>): each is started with
/// <c>--pool</c>, loads the kernel and waits. A container's start takes the one that has served the most containers
/// (its code is the warmest), or starts one at once when none is ready (without the warm-up, which would only delay
/// it); a helper whose container has stopped comes back. Once a start leaves fewer ready than kept, and none has come
/// back a moment later, another is started to take its place; past the number kept, the helper that has served the
/// fewest ends. The helpers talk to the pool on their standard input and output, so they end with it once they have
/// no container (a container goes on after the pool's process ends, and its helper ends with it).
/// </summary>
internal sealed class HelperPool(SandboxHelperCommand command, string store, ContainerEngineOptions options, int size) : IAsyncDisposable
{
    // A helper kept ready boots a machine first, which precompiles the kernel when it is not yet
    private static readonly TimeSpan WarmUpTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BindTimeout = TimeSpan.FromSeconds(60);
    // A short container's helper comes back within it, and no other needs to be started
    private static readonly TimeSpan ReplaceAfter = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private readonly List<PooledHelper> _ready = [];    // the one used last at the end
    private readonly HashSet<PooledHelper> _busy = [];
    private int _launching;
    private bool _disposed;

    /// <summary>The helpers ready for a container now.</summary>
    public int Ready
    {
        get { lock (_lock) return _ready.Count; }
    }

    /// <summary>The process IDs of the helpers ready now.</summary>
    public IReadOnlyList<int> ReadyProcessIds
    {
        get { lock (_lock) return [.. _ready.Select(h => h.ProcessId)]; }
    }

    /// <summary>After a start: the helpers missing from the number kept ready, unless some come back meanwhile.</summary>
    public void Replace() => _ = Task.Delay(ReplaceAfter).ContinueWith(_ => Fill(), TaskScheduler.Default);

    /// <summary>Starts the helpers missing from the number kept ready (in the background).</summary>
    public void Fill()
    {
        int missing;
        lock (_lock)
        {
            if (_disposed) return;
            missing = size - _ready.Count - _launching;
            if (missing <= 0) return;
            _launching += missing;
        }
        for (int i = 0; i < missing; i++) _ = LaunchReadyAsync();
    }

    private async Task LaunchReadyAsync()
    {
        PooledHelper? helper = null;
        try { helper = await PooledHelper.LaunchAsync(command, store, options, warmUp: true, progress: null, CancellationToken.None); }
        catch (Exception e) { options.Log?.Invoke($"a sandbox helper to keep ready did not start: {e.Message}"); }
        finally
        {
            lock (_lock) _launching--;
        }
        if (helper is not null) Return(helper);
    }

    /// <summary>Makes a ready helper (or a new one, when none is) the helper of the container; returns its socket.</summary>
    public async Task<string> BindAsync(string id, CancellationToken cancellationToken)
    {
        while (true)
        {
            PooledHelper? helper = null;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_ready.Count > 0)
                {
                    helper = _ready.MaxBy(h => h.Served)!;
                    _ready.Remove(helper);
                }
            }
            bool wasReady = helper is not null;
            // The one to take its place is started after the container's start (Replace), not to slow it down
            helper ??= await PooledHelper.LaunchAsync(command, store, options, warmUp: false, options.PrecompileProgress, cancellationToken);
            lock (_lock) _busy.Add(helper);
            string socket;
            try
            {
                socket = await helper.BindAsync(id, cancellationToken);
            }
            catch (ContainerException) when (helper.CanBind)
            {
                // It said no (the container has a helper already, say) and is still ready
                lock (_lock) _busy.Remove(helper);
                Return(helper);
                throw;
            }
            catch (ContainerException) when (wasReady && helper.HasEnded)
            {
                // It ended while it waited (killed): another
                lock (_lock) _busy.Remove(helper);
                helper.End();
                continue;
            }
            catch
            {
                lock (_lock) _busy.Remove(helper);
                helper.End();
                throw;
            }
            _ = ComeBackAsync(helper);
            return socket;
        }
    }

    private async Task ComeBackAsync(PooledHelper helper)
    {
        bool free = await helper.WaitUntilFreeAsync();
        lock (_lock) _busy.Remove(helper);
        if (free) Return(helper);
        else helper.End();
    }

    private void Return(PooledHelper helper)
    {
        PooledHelper? extra = null;
        lock (_lock)
        {
            if (_disposed) extra = helper;
            else
            {
                _ready.Add(helper);
                if (_ready.Count > size)
                {
                    // The coldest: the one that has served the fewest (the last of those to come)
                    extra = _ready.AsEnumerable().Reverse().MinBy(h => h.Served)!;
                    _ready.Remove(extra);
                }
            }
        }
        extra?.End();
    }

    /// <summary>Ends the ready helpers; those with a container end once it stops.</summary>
    public ValueTask DisposeAsync()
    {
        PooledHelper[] helpers;
        lock (_lock)
        {
            _disposed = true;
            helpers = [.. _ready, .. _busy];
            _ready.Clear();
            _busy.Clear();
        }
        foreach (var helper in helpers) helper.End();
        return ValueTask.CompletedTask;
    }

    /// <summary>A helper started with <c>--pool</c>: its process and the pipes the pool talks to it on.</summary>
    private sealed class PooledHelper
    {
        private readonly Process _process;
        private readonly string _store;
        private int _ended;

        private PooledHelper(Process process, string store)
        {
            _process = process;
            _store = store;
            ProcessId = process.Id;
        }

        public int ProcessId { get; }

        /// <summary>How many containers it has been given.</summary>
        public int Served { get; private set; }

        /// <summary>Whether its process has ended.</summary>
        public bool HasEnded
        {
            get
            {
                // (A write to a helper that has just ended can fail before the process is seen to have ended)
                try { return _process.HasExited || _process.WaitForExit(TimeSpan.FromMilliseconds(500)); }
                catch (InvalidOperationException) { return true; }
            }
        }

        /// <summary>Whether it is still waiting for a container (it refused the last).</summary>
        public bool CanBind { get; private set; } = true;

        /// <param name="warmUp">Whether it loads the kernel before it is ready (one kept ready), or a container's machine does.</param>
        public static async Task<PooledHelper> LaunchAsync(SandboxHelperCommand command, string store, ContainerEngineOptions options,
            bool warmUp, Action<KernelPrecompileProgress>? progress, CancellationToken cancellationToken)
        {
            var start = new ProcessStartInfo(command.FileName)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = store,
            };
            foreach (string argument in command.Arguments) start.ArgumentList.Add(argument);
            foreach (string argument in (string[])["--store", store, "--pool"]) start.ArgumentList.Add(argument);
            if (options.KernelPath is { } kernel)
            {
                start.ArgumentList.Add("--kernel");
                start.ArgumentList.Add(Path.GetFullPath(kernel));
            }
            if (!options.Precompile) start.ArgumentList.Add("--no-precompile");
            if (!options.ShareImageLayers) start.ArgumentList.Add("--no-shared-layers");
            if (!warmUp) start.ArgumentList.Add("--no-warm-up");
            var process = Process.Start(start) ?? throw new ContainerException($"the sandbox helper {command.FileName} did not start");
            var helper = new PooledHelper(process, store);
            try
            {
                var deadline = Stopwatch.StartNew();
                while (true)
                {
                    string? line;
                    try
                    {
                        line = await process.StandardOutput.ReadLineAsync(cancellationToken).AsTask()
                            .WaitAsync(WarmUpTimeout - deadline.Elapsed is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken);
                    }
                    catch (TimeoutException)
                    {
                        throw new ContainerException($"the sandbox helper did not get ready in {WarmUpTimeout.TotalMinutes} minutes");
                    }
                    if (line == "ready") break;
                    if (line?.StartsWith("progress ", StringComparison.Ordinal) == true)
                    {
                        if (progress is not null && line.Split(' ') is [_, var stage, var loaded, var total])
                            progress(new KernelPrecompileProgress(stage, long.Parse(loaded, CultureInfo.InvariantCulture),
                                total == "-" ? null : long.Parse(total, CultureInfo.InvariantCulture)));
                        continue;
                    }
                    string detail = line?.StartsWith("error: ", StringComparison.Ordinal) == true ? line["error: ".Length..] : line ?? "";
                    if (line is null)
                    {
                        try { detail = (await process.StandardError.ReadToEndAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)).Trim(); }
                        catch (TimeoutException) { }
                    }
                    throw new ContainerException($"the sandbox helper failed{(detail.Length > 0 ? ": " + detail : "")}");
                }
                // What it writes to standard error from now on is not read (nor kept)
                process.StandardError.Dispose();
                return helper;
            }
            catch
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                process.Dispose();
                throw;
            }
        }

        public async Task<string> BindAsync(string id, CancellationToken cancellationToken)
        {
            CanBind = false;
            string? line;
            try
            {
                await _process.StandardInput.WriteLineAsync($"bind {id}".AsMemory(), cancellationToken);
                await _process.StandardInput.FlushAsync(cancellationToken);
                line = await _process.StandardOutput.ReadLineAsync(cancellationToken).AsTask().WaitAsync(BindTimeout, cancellationToken);
            }
            catch (Exception e) when (e is IOException or TimeoutException)
            {
                throw new ContainerException($"the sandbox helper kept ready for container {id[..12]} went away: {e.Message}", e);
            }
            if (line == "ready")
            {
                Served++;
                return HelperPaths.Socket(_store, id);
            }
            if (line?.StartsWith("error: ", StringComparison.Ordinal) == true)
            {
                CanBind = true;
                throw new ContainerException($"the sandbox helper of container {id[..12]} failed: {line["error: ".Length..]}");
            }
            throw new ContainerException($"the sandbox helper kept ready for container {id[..12]} went away");
        }

        /// <summary>Waits until its container has stopped: true when it is ready for another, false when it has ended.</summary>
        public async Task<bool> WaitUntilFreeAsync()
        {
            try
            {
                while (await _process.StandardOutput.ReadLineAsync() is { } line)
                {
                    if (line == "free")
                    {
                        CanBind = true;
                        return true;
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            return false;
        }

        /// <summary>Tells it to end: at once without a container, or once its container stops.</summary>
        public void End()
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0) return;
            try { _process.StandardInput.Close(); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
            _process.Dispose();
        }
    }
}

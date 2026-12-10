using System.Runtime.InteropServices;

namespace Nunkernel.Containers.Cli;

/// <summary>
/// This process's terminal, for a container's or an exec's (<c>-t</c>): its size, raw mode (what is typed goes to the
/// container as it is, Ctrl-C included), and its size's changes.
/// </summary>
internal static partial class ConsoleTerminal
{
    public static bool InputIsTerminal => !Console.IsInputRedirected;

    public static bool OutputIsTerminal => !Console.IsOutputRedirected;

    /// <summary>The output terminal's size, or null when the output is not a terminal.</summary>
    public static TerminalSize? Size
    {
        get
        {
            if (!OutputIsTerminal) return null;
            try
            {
                int columns = Console.WindowWidth, rows = Console.WindowHeight;
                return columns > 0 && rows > 0 ? new TerminalSize(columns, rows) : null;
            }
            catch (Exception e) when (e is IOException or PlatformNotSupportedException)
            {
                return null;
            }
        }
    }

    /// <summary>Puts the input terminal in raw mode until the result is disposed (nothing when the input is not a terminal).</summary>
    public static IDisposable EnterRawMode()
    {
        if (!InputIsTerminal) return Nothing.Instance;
        // .NET sets the terminal up when the console is first used, and puts back at exit what it found then: that
        // must be the terminal before raw mode
        Console.Out.Flush();
        return OperatingSystem.IsWindows() ? WindowsRawMode.Enter() : UnixRawMode.Enter();
    }

    /// <summary>
    /// The input terminal's bytes as they come. Not <see cref="Console.OpenStandardInput()"/>: on Unix, that edits lines
    /// itself on a terminal (it echoes them and returns whole lines), so the descriptor is read here.
    /// </summary>
    public static Stream OpenRawInput()
        => OperatingSystem.IsWindows() ? Console.OpenStandardInput() : new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(0, ownsHandle: false), FileAccess.Read, 0);

    /// <summary>Calls <paramref name="changed"/> with the terminal's size whenever it changes, until the result is disposed.</summary>
    public static IDisposable WatchSize(Action<TerminalSize> changed)
    {
        if (!OutputIsTerminal) return Nothing.Instance;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                return PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ =>
                {
                    if (Size is { } size) changed(size);
                });
            }
            catch (PlatformNotSupportedException) { }
        }
        // Windows has no signal for it: the size is looked at a few times a second
        var last = Size;
        return new Timer(_ =>
        {
            if (Size is { } size && size != last)
            {
                last = size;
                changed(size);
            }
        }, null, 250, 250);
    }

    /// <summary>A disposable that does nothing.</summary>
    internal sealed class Nothing : IDisposable
    {
        public static readonly Nothing Instance = new();
        public void Dispose() { }
    }

    /// <summary>termios through libc: the settings saved, <c>cfmakeraw</c>, and the saved ones put back (no layout of the struct needed).</summary>
    private sealed partial class UnixRawMode : IDisposable
    {
        private const int TCSANOW = 0;
        private readonly byte[] _saved;
        private int _disposed;

        private UnixRawMode(byte[] saved) => _saved = saved;

        public static IDisposable Enter()
        {
            byte[] saved = new byte[256], raw = new byte[256];   // larger than any libc's struct termios
            if (tcgetattr(0, saved) != 0) return Nothing.Instance;
            saved.CopyTo(raw, 0);
            cfmakeraw(raw);
            if (tcsetattr(0, TCSANOW, raw) != 0) return Nothing.Instance;
            return new UnixRawMode(saved);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) tcsetattr(0, TCSANOW, _saved);
        }

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcgetattr(int fd, [Out] byte[] termios);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcsetattr(int fd, int optionalActions, byte[] termios);

        [LibraryImport("libc")]
        private static partial void cfmakeraw([In, Out] byte[] termios);
    }

    /// <summary>The console's modes: input as VT sequences without line editing, echo or Ctrl-C handling; output that interprets VT sequences.</summary>
    private sealed partial class WindowsRawMode : IDisposable
    {
        private const int StdInput = -10, StdOutput = -11;
        private const uint EnableProcessedInput = 0x1, EnableLineInput = 0x2, EnableEchoInput = 0x4, EnableVirtualTerminalInput = 0x200;
        private const uint EnableVirtualTerminalProcessing = 0x4, DisableNewlineAutoReturn = 0x8;
        private readonly nint _input, _output;
        private readonly uint _inputMode, _outputMode;
        private int _disposed;

        private WindowsRawMode(nint input, uint inputMode, nint output, uint outputMode)
        {
            (_input, _inputMode, _output, _outputMode) = (input, inputMode, output, outputMode);
        }

        public static IDisposable Enter()
        {
            nint input = GetStdHandle(StdInput), output = GetStdHandle(StdOutput);
            if (!GetConsoleMode(input, out uint inputMode)) return Nothing.Instance;
            bool hasOutput = GetConsoleMode(output, out uint outputMode);
            SetConsoleMode(input, (inputMode | EnableVirtualTerminalInput) & ~(EnableProcessedInput | EnableLineInput | EnableEchoInput));
            if (hasOutput) SetConsoleMode(output, outputMode | EnableVirtualTerminalProcessing | DisableNewlineAutoReturn);
            return new WindowsRawMode(input, inputMode, hasOutput ? output : 0, outputMode);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            SetConsoleMode(_input, _inputMode);
            if (_output != 0) SetConsoleMode(_output, _outputMode);
        }

        [LibraryImport("kernel32.dll")]
        private static partial nint GetStdHandle(int handle);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetConsoleMode(nint handle, out uint mode);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetConsoleMode(nint handle, uint mode);
    }
}

/// <summary>
/// This terminal on a container's or an exec's (<c>-t</c>): raw mode while the input goes to it, the size passed on now
/// and as it changes, and what is typed sent to it until the detach keys (which end the attachment, not the process).
/// </summary>
internal sealed class TerminalAttachment : IDisposable
{
    private readonly IDisposable _raw;
    private readonly IDisposable _watch;

    private TerminalAttachment(IDisposable raw, IDisposable watch, Task detached)
    {
        _raw = raw;
        _watch = watch;
        Detached = detached;
    }

    /// <summary>Completes when the detach keys are typed (never without input).</summary>
    public Task Detached { get; }

    /// <param name="input">The process's input, or null when it does not take this terminal's.</param>
    /// <param name="resize">Sets the process's terminal size.</param>
    public static TerminalAttachment Start(Stream? input, Func<TerminalSize, Task> resize, byte[] detachKeys)
    {
        void Resize(TerminalSize size) => _ = Task.Run(async () =>
        {
            try { await resize(size); }
            catch (Exception) { }
        });
        if (ConsoleTerminal.Size is { } now) Resize(now);
        var watch = ConsoleTerminal.WatchSize(Resize);
        if (input is null) return new TerminalAttachment(ConsoleTerminal.Nothing.Instance, watch, new TaskCompletionSource().Task);

        var raw = ConsoleTerminal.EnterRawMode();
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A thread of its own: a read of the console is not cancelled, and the process ends with it pending
        var thread = new Thread(() =>
        {
            try
            {
                using var console = ConsoleTerminal.OpenRawInput();
                if (DetachKeys.CopyAsync(console, input, detachKeys).GetAwaiter().GetResult()) detached.TrySetResult();
            }
            catch (Exception) { }
        }) { IsBackground = true, Name = "terminal input" };
        thread.Start();
        return new TerminalAttachment(raw, watch, detached.Task);
    }

    public void Dispose()
    {
        _watch.Dispose();
        _raw.Dispose();
    }
}

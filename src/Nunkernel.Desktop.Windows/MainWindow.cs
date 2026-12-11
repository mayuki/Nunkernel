using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Nunkernel.Desktop.Windows;

/// <summary>The launcher: boots the guest, runs commands (Wayland apps among them) and shows the log.</summary>
internal sealed class MainWindow : Window
{
    private const int MaxLogChars = 200_000;

    private readonly CompositorHost _host;
    private readonly GuestSession _session;
    private readonly TextBox _log;
    private readonly TextBlock _status;
    private readonly ComboBox _command;
    private readonly CheckBox _asRoot;
    private readonly Button _run;
    private readonly StringBuilder _pending = new();
    private readonly DispatcherTimer _logTimer;
    private bool _shuttingDown;
    private readonly List<(string Command, bool Root)> _startup = [];
    private readonly StreamWriter? _logFile;
    private readonly CancellationTokenSource _closing = new();
    private bool _control;

    /// <summary>Commands worth trying, the installs first.</summary>
    private static readonly string[] Examples =
    [
        "foot",
        "gtk4-demo",
        "gtk3-demo",
        "weston-simple-shm",
        "weston-terminal",
        "apt-get update && apt-get install -y foot",
        "apt-get install -y gtk-4-examples gtk-3-examples weston",
    ];

    public MainWindow(string[] args)
    {
        Title = "Nunkernel Desktop";
        Width = 900;
        Height = 600;
        Background = new SolidColorBrush(Color.FromRgb(0x1e, 0x1e, 0x1e));
        Foreground = Brushes.Gainsboro;

        _host = new CompositorHost(Dispatcher);
        _host.Log += Append;
        _host.WindowsChanged += UpdateStatus;
        _session = new GuestSession(_host);
        _session.Log += Append;
        _session.Exited += why => Dispatcher.InvokeAsync(() =>
        {
            Append($"[host] the guest exited: {why}");
            SetStatus("stopped");
            _host.CloseAll();
        });

        _status = new TextBlock { Margin = new Thickness(8, 6, 8, 6), Text = "starting", Foreground = Brushes.Silver };
        _log = new TextBox
        {
            IsReadOnly = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x12)),
            Foreground = Brushes.Gainsboro,
            BorderThickness = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.NoWrap,
        };
        _command = new ComboBox { IsEditable = true, ItemsSource = Examples, Text = "foot", Margin = new Thickness(0, 0, 8, 0), MinWidth = 300 };
        _command.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) RunCommand();
        };
        _asRoot = new CheckBox { Content = "root", Foreground = Brushes.Silver, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _run = new Button { Content = "Run", Padding = new Thickness(16, 2, 16, 2), IsEnabled = false };
        _run.Click += (_, _) => RunCommand();

        var bar = new DockPanel { Margin = new Thickness(8) };
        DockPanel.SetDock(_run, Dock.Right);
        DockPanel.SetDock(_asRoot, Dock.Right);
        bar.Children.Add(_run);
        bar.Children.Add(_asRoot);
        bar.Children.Add(_command);

        var root = new DockPanel();
        DockPanel.SetDock(_status, Dock.Top);
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(_status);
        root.Children.Add(bar);
        root.Children.Add(_log);
        Content = root;

        _logTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => FlushLog(), Dispatcher);
        var options = ParseOptions(args);
        // The log also goes to a file next to the data disk (desktop.log), for when something goes wrong
        try
        {
            string logPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.DataDisk))!, "desktop.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            _logFile = new StreamWriter(logPath, append: false, Encoding.UTF8) { AutoFlush = true };
            _logFile.WriteLine($"Nunkernel Desktop {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        }
        catch (IOException) { }
        if (_control) new ControlPipe(Dispatcher, _host, RunAsync, ExecAsync, MachineCounters).Start(_closing.Token);
        Loaded += async (_, _) => await StartAsync(options);
        Closing += async (_, e) =>
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
            _closing.Cancel();
            e.Cancel = true;
            SetStatus("shutting down");
            _host.CloseAll();
            await _session.DisposeAsync();
            Application.Current.Shutdown();
        };
    }

    /// <summary>
    /// --distro NAME, --mem MIB, --cpus N, --data FILE, --no-precompile, --no-gl (GL apps render in software), --cpu-engine interpreter|il|jit
    /// (how the kernel's CPU engine runs guest code, as the CLI's option); --run CMD and --run-root CMD run commands once the
    /// guest is up (in order, each after the last one ended; a Wayland app's command ends when the app does, so put it last).
    /// </summary>
    private SessionOptions ParseOptions(string[] args)
    {
        var o = new SessionOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--distro" when i + 1 < args.Length: o = o with { Distro = args[++i] }; break;
                case "--mem" when i + 1 < args.Length && int.TryParse(args[i + 1], out int mem): o = o with { MemoryMiB = mem }; i++; break;
                case "--cpus" when i + 1 < args.Length && int.TryParse(args[i + 1], out int cpus): o = o with { Cpus = Math.Clamp(cpus, 1, Nunkernel.Host.KernelHost.MaxCpus) }; i++; break;
                case "--data" when i + 1 < args.Length: o = o with { DataDisk = args[++i] }; break;
                case "--no-precompile": o = o with { Precompile = false }; break;
                case "--cpu-engine" when i + 1 < args.Length && Enum.TryParse(args[i + 1], ignoreCase: true, out Nunkernel.Host.GuestCpuEngine engine) && engine != Nunkernel.Host.GuestCpuEngine.Default:
                    o = o with { CpuEngine = engine }; i++; break;
                case "--no-gl": o = o with { Gl = false }; break;
                case "--run" when i + 1 < args.Length: _startup.Add((args[++i], false)); break;
                case "--run-root" when i + 1 < args.Length: _startup.Add((args[++i], true)); break;
                case "--verbose": _host.Compositor.Verbose = true; break;
                case "--control": _control = true; break;
            }
        }
        return o;
    }

    private async Task StartAsync(SessionOptions options)
    {
        SetStatus("booting");
        try
        {
            await Task.Run(() => _session.StartAsync(options));
            _run.IsEnabled = true;
            SetStatus("running");
            Append("[host] ready: run a Wayland app below (install it first: apt-get, as root)");
            if (_startup.Count > 0)
            {
                _ = Task.Run(async () =>
                {
                    foreach (var (command, root) in _startup) await RunAsync(command, root);
                });
            }
        }
        catch (Exception ex)
        {
            Append($"[host] boot failed: {ex}");
            SetStatus("boot failed");
        }
    }

    private void RunCommand()
    {
        string command = _command.Text.Trim();
        if (command.Length == 0 || _session.Machine is null) return;
        bool root = _asRoot.IsChecked == true || command.StartsWith("apt", StringComparison.Ordinal);
        _ = Task.Run(() => RunAsync(command, root));
    }

    private async Task RunAsync(string command, bool root)
    {
        Append($"$ {command}{(root ? "   (as root)" : "")}");
        try
        {
            bool install = command.StartsWith("apt", StringComparison.Ordinal);
            int code = await _session.RunAsync(command, line => Append($"  {line}"), wayland: !install, user: root ? "root" : null);
            Append($"[exit {code}] {command}");
        }
        catch (Exception ex)
        {
            Append($"[host] {command}: {ex.Message}");
        }
    }

    /// <summary>Runs a command in the guest (no Wayland session) and returns its output and exit code, for the control pipe.</summary>
    private async Task<string> ExecAsync(string command)
    {
        if (_session.Machine is null) return "the guest is not running";
        var output = new StringBuilder();
        try
        {
            int code = await _session.RunAsync(command, line =>
            {
                lock (output) output.Append(line).Append('\n');
            }, wayland: false);
            return $"{output}[exit {code}]";
        }
        catch (Exception ex)
        {
            return $"{output}[failed: {ex.Message}]";
        }
    }

    /// <summary>The machine's counters as name=value pairs, for the control pipe.</summary>
    private string MachineCounters()
    {
        if (_session.Machine is not { } machine) return "";
        var s = machine.Statistics;
        string line = FormattableString.Invariant($"cpus={machine.Cpus} taskSwitches={s.TaskSwitches} idles={s.Idles}");
        // (the kernel's CPU engine's)
        if (machine.GuestCpuCounters is { } c)
            line += FormattableString.Invariant($" cpuNative={c["instructionsInBlocks"]} cpuInterpreted={c["instructionsInterpreted"]} cpuBlocks={c["blocks"]} cpuTranslateMs={c["translateMilliseconds"]} cpuExits={c["exits"]} cpuTlbFills={c["tlbFills"]} cpuSwitches={c["addressSpaceChanges"]}");
        if (machine.Gpu is not { } gpu) return line;
        var g = gpu.Statistics;
        return line + FormattableString.Invariant($" gpuCommands={g.Commands} gpuErrors={g.Errors} gpuSubmits={g.Submits} gpuSubmitBytes={g.SubmitBytes} gpuFences={g.Fences} gpuReadbacks={g.Readbacks}");
    }

    private void SetStatus(string state)
    {
        _status.Tag = state;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        _status.Text = $"guest: {_status.Tag}    windows: {_host.WindowCount}    {(_host.Compositor.IsLinked ? "relay connected" : "relay not connected")}";
    }

    /// <summary>Appends a log line (from any thread).</summary>
    private void Append(string line)
    {
        lock (_pending)
        {
            _pending.Append(line).Append('\n');
            try { _logFile?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}"); } catch (IOException) { }
        }
        if (!Dispatcher.CheckAccess()) return;
        FlushLog();
    }

    private void FlushLog()
    {
        string text;
        lock (_pending)
        {
            if (_pending.Length == 0) return;
            text = _pending.ToString();
            _pending.Clear();
        }
        bool atEnd = _log.VerticalOffset + _log.ViewportHeight >= _log.ExtentHeight - 2;
        _log.AppendText(text);
        if (_log.Text.Length > MaxLogChars) _log.Text = _log.Text[^(MaxLogChars / 2)..];
        if (atEnd) _log.ScrollToEnd();
        UpdateStatus();
    }
}

using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Nunkernel.Desktop.Windows;

/// <summary>
/// A named pipe (<c>\\.\pipe\nunkernel-desktop</c>, with <c>--control</c>) for driving the desktop from scripts: one
/// command per connection, answered with lines.
/// <list type="bullet">
/// <item><c>run CMD</c>, <c>run-root CMD</c>: runs a command in the guest (returns at once).</item>
/// <item><c>windows</c>: the windows shown, their titles, sizes, states and layouts.</item>
/// <item><c>screenshot DIR</c>: saves what each window shows as PNG files.</item>
/// <item><c>exec CMD</c>: runs a command in the guest and answers with its output, once it ended.</item>
/// <item><c>stats</c>: the compositor's counters.</item>
/// <item><c>counters</c>: the compositor's, the host's and the machine's counters as name=value pairs, to compare two readings.</item>
/// <item><c>type TEXT</c>, <c>key [ctrl+|shift+|alt+]NAME</c>: keys to the active app window, as window messages.</item>
/// <item><c>click [popup|@N] X Y [right|move]</c>: a click or a move in a window, through its pointer handling.</item>
/// <item><c>wheel [@N] X Y VALUE120 [COUNT [INTERVAL]]</c>: wheel turns over a point of a window, COUNT of them INTERVAL ms apart.</item>
/// </list>
/// </summary>
internal sealed class ControlPipe(Dispatcher dispatcher, CompositorHost host, Func<string, bool, Task> run, Func<string, Task<string>> exec, Func<string> machineCounters)
{
    public const string Name = "nunkernel-desktop";

    public void Start(CancellationToken cancellationToken) => _ = Task.Run(() => LoopAsync(cancellationToken), cancellationToken);

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null) continue;
                string reply = await HandleAsync(line.Trim()).ConfigureAwait(false);
                await writer.WriteAsync(reply.EndsWith('\n') ? reply : reply + "\n").ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException)
            {
            }
        }
    }

    private async Task<string> HandleAsync(string line)
    {
        int space = line.IndexOf(' ');
        string verb = space < 0 ? line : line[..space];
        string arg = space < 0 ? "" : line[(space + 1)..];
        switch (verb)
        {
            case "run":
            case "run-root":
                _ = Task.Run(() => run(arg, verb == "run-root"));
                return "ok";
            case "windows":
                return await dispatcher.InvokeAsync(Windows);
            case "screenshot":
                return await dispatcher.InvokeAsync(() => Screenshot(arg));
            case "exec":
                return await exec(arg).ConfigureAwait(false);
            case "stats":
                return await dispatcher.InvokeAsync(() => host.Compositor.Statistics);
            case "counters":
                return await dispatcher.InvokeAsync(() => $"{host.Counters()} {machineCounters()}");
            case "wheel":
                return await WheelAsync(arg).ConfigureAwait(false);
            case "type":
                return await dispatcher.InvokeAsync(() => TypeText(arg));
            case "key":
                return await dispatcher.InvokeAsync(() => PressKey(arg));
            case "click":
                return await dispatcher.InvokeAsync(() => Click(arg));
            default:
                return $"unknown command: {verb}";
        }
    }

    private string Windows()
    {
        var sb = new StringBuilder();
        foreach (Window w in Application.Current.Windows)
        {
            if (w is not SurfaceWindow s) continue;
            string kind = s is ToplevelWindow ? "toplevel" : "popup";
            Native.GetWindowRect(new System.Windows.Interop.WindowInteropHelper(w).Handle, out var r);
            sb.AppendLine($"{kind} \"{w.Title}\" {w.ActualWidth:F0}x{w.ActualHeight:F0} at {w.Left:F0},{w.Top:F0} state={w.WindowState} active={w.IsActive} scale={s.Scale}"
                + $" device=({r.Left},{r.Top})-({r.Right},{r.Bottom})");
            sb.AppendLine($"  {s.Describe()}");
        }
        return sb.Length == 0 ? "no windows" : sb.ToString();
    }

    // ---- Input, as window messages to the focused app window (the path real keys and clicks take) ----

    private const string Unshifted = "1234567890-=qwertyuiop[]asdfghjkl;'`\\zxcvbnm,./";
    private const string Shifted = "!@#$%^&*()_+QWERTYUIOP{}ASDFGHJKL:\"~|ZXCVBNM<>?";
    private static readonly byte[] Scans =
    [
        0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D,
        0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B,
        0x1E, 0x1F, 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2B,
        0x2C, 0x2D, 0x2E, 0x2F, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35,
    ];

    /// <summary>The window input goes to: the active toplevel window, else the newest one.</summary>
    private static SurfaceWindow? Target()
    {
        SurfaceWindow? last = null;
        foreach (Window w in Application.Current.Windows)
        {
            if (w is not ToplevelWindow t) continue;
            if (t.IsActive) return t;
            last = t;
        }
        return last;
    }

    private static void SendScan(nint hwnd, int scan, bool down, bool extended = false, int vk = 0)
    {
        nint lParam = 1 | (scan << 16) | (extended ? 1 << 24 : 0) | (down ? 0 : unchecked((int)0xC0000000));
        Native.SendMessage(hwnd, down ? Native.WM_KEYDOWN : Native.WM_KEYUP, vk, lParam);
    }

    private static nint Activate(SurfaceWindow w)
    {
        w.Activate();
        return new System.Windows.Interop.WindowInteropHelper(w).Handle;
    }

    private static string TypeText(string text)
    {
        if (Target() is not { } w) return "no window";
        nint hwnd = Activate(w);
        foreach (char c in text)
        {
            int scan, at;
            bool shift = false;
            if (c == ' ') scan = 0x39;
            else if (c == '\n') scan = 0x1C;
            else if ((at = Unshifted.IndexOf(c)) >= 0) scan = Scans[at];
            else if ((at = Shifted.IndexOf(c)) >= 0) (scan, shift) = (Scans[at], true);
            else continue;
            if (shift) SendScan(hwnd, 0x2A, true, vk: Native.VK_SHIFT);
            SendScan(hwnd, scan, true);
            SendScan(hwnd, scan, false);
            if (shift) SendScan(hwnd, 0x2A, false, vk: Native.VK_SHIFT);
        }
        return $"typed {text.Length} characters into \"{w.Title}\"";
    }

    private static string PressKey(string name)
    {
        if (Target() is not { } w) return "no window";
        nint hwnd = Activate(w);
        // ctrl+X style chords: modifiers then the key
        var parts = name.Split('+');
        var mods = new List<int>();
        foreach (var m in parts[..^1])
            mods.Add(m.ToLowerInvariant() switch { "ctrl" => 0x1D, "shift" => 0x2A, "alt" => 0x38, _ => 0 });
        string key = parts[^1];
        (int scan, bool ext) = key.ToLowerInvariant() switch
        {
            "return" or "enter" => (0x1C, false),
            "escape" or "esc" => (0x01, false),
            "tab" => (0x0F, false),
            "backspace" => (0x0E, false),
            "up" => (0x48, true),
            "down" => (0x50, true),
            "left" => (0x4B, true),
            "right" => (0x4D, true),
            "f10" => (0x44, false),
            _ when key.Length == 1 && Unshifted.IndexOf(char.ToLowerInvariant(key[0])) is >= 0 and var i => (Scans[i], false),
            _ => (0, false),
        };
        if (scan == 0) return $"unknown key {key}";
        foreach (var m in mods) SendScan(hwnd, m, true);
        SendScan(hwnd, scan, true, ext);
        SendScan(hwnd, scan, false, ext);
        foreach (var m in Enumerable.Reverse(mods)) SendScan(hwnd, m, false);
        return $"pressed {name} in \"{w.Title}\"";
    }

    /// <summary>
    /// click [popup|@N] X Y [right|move]: a click (or just a move) at (X, Y) of a window's content in logical pixels,
    /// through the window's pointer handling: the active toplevel window's, the newest popup's, or the Nth toplevel
    /// window's (from 0, in the order <c>windows</c> lists them).
    /// </summary>
    private static string Click(string arg)
    {
        var parts = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        SurfaceWindow? w;
        if (parts.Count > 0 && parts[0] == "popup")
        {
            w = Application.Current.Windows.OfType<PopupWindow>().LastOrDefault();
            parts.RemoveAt(0);
        }
        else if (parts.Count > 0 && parts[0].StartsWith('@') && int.TryParse(parts[0][1..], out int index))
        {
            w = Application.Current.Windows.OfType<ToplevelWindow>().ElementAtOrDefault(index);
            parts.RemoveAt(0);
        }
        else w = Target();
        if (parts.Count < 2 || !double.TryParse(parts[0], out double x) || !double.TryParse(parts[1], out double y)) return "click [popup|@N] X Y [right|move]";
        string mode = parts.Count > 2 ? parts[2] : "left";
        if (w is null) return "no window";
        w.InjectPointer(new Point(x, y), mode switch { "right" => 0x111u, "move" => 0u, _ => 0x110u });
        return $"{mode} at {x},{y} in \"{w.Title}\"";
    }

    /// <summary>
    /// wheel [@N] X Y VALUE120 [COUNT [INTERVAL]]: COUNT wheel turns (default 1) of VALUE120 120ths of a detent
    /// (positive: down) over (X, Y) of a window's content, INTERVAL ms apart (default 16), as a hand turns a wheel.
    /// Answers when the last one was sent.
    /// </summary>
    private async Task<string> WheelAsync(string arg)
    {
        var parts = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        int index = -1;
        if (parts.Count > 0 && parts[0].StartsWith('@') && int.TryParse(parts[0][1..], out index)) parts.RemoveAt(0);
        if (parts.Count < 3 || !double.TryParse(parts[0], out double x) || !double.TryParse(parts[1], out double y) || !int.TryParse(parts[2], out int value))
            return "wheel [@N] X Y VALUE120 [COUNT [INTERVAL]]";
        int count = parts.Count > 3 && int.TryParse(parts[3], out int c) ? Math.Clamp(c, 1, 10_000) : 1;
        int interval = parts.Count > 4 && int.TryParse(parts[4], out int ms) ? Math.Clamp(ms, 1, 10_000) : 16;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int sent = 0;
        for (int i = 0; i < count; i++)
        {
            // Paced by the clock, not by how long the window takes to handle a turn
            int wait = (int)(i * (long)interval - sw.ElapsedMilliseconds);
            if (wait > 0) await Task.Delay(wait).ConfigureAwait(false);
            bool ok = await dispatcher.InvokeAsync(() =>
            {
                SurfaceWindow? w = index >= 0 ? Application.Current.Windows.OfType<ToplevelWindow>().ElementAtOrDefault(index) : Target();
                if (w is null) return false;
                w.InjectWheel(new Point(x, y), value);
                return true;
            });
            if (!ok) return sent == 0 ? "no window" : $"{sent} wheel turns, then the window went away";
            sent++;
        }
        return $"{sent} wheel turns of {value} at {x},{y} in {sw.ElapsedMilliseconds} ms";
    }

    private static string Screenshot(string dir)
    {
        if (dir.Length == 0) return "screenshot DIR";
        Directory.CreateDirectory(dir);
        var sb = new StringBuilder();
        int n = 0;
        foreach (Window w in Application.Current.Windows)
        {
            if (w.Content is not FrameworkElement content || content.ActualWidth < 1) continue;
            var dpi = VisualTreeHelper.GetDpi(w);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(content.ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            string name = $"{n++:D2}-{(w is ToplevelWindow ? "toplevel" : w is PopupWindow ? "popup" : "main")}.png";
            string path = Path.Combine(dir, name);
            using (var file = File.Create(path)) encoder.Save(file);
            sb.AppendLine($"{path} \"{w.Title}\" {bitmap.PixelWidth}x{bitmap.PixelHeight}");
        }
        return sb.ToString();
    }
}

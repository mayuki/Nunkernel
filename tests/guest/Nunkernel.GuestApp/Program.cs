// Runtime checks for the guest (design document, section 12): each exercises a part of Linux that CoreCLR depends on
// and prints "ok NAME (ms): detail" or "FAIL NAME (ms): exception". The exit code is the number of failures.
//
//   Nunkernel.GuestApp [CHECK...] [--http URL]
//
// Without CHECKs every check runs; --http adds a GET of URL (a server on the host, through the guest's network).
// The check kms runs only when it is named: it draws on the machine's display through KMS. So does gl: it renders with
// OpenGL ES on the machine's graphics card through the guest's Mesa.
using System.Diagnostics;
using System.Linq.Expressions;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Nunkernel.GuestApp;

string? httpUrl = null;
var selected = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--http" && i + 1 < args.Length) httpUrl = args[++i];
    else selected.Add(args[i]);
}

var checks = new List<(string Name, Func<Task<string>> Run)>
{
    ("runtime", () => Task.FromResult($"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier} {RuntimeInformation.OSArchitecture}, {Environment.ProcessorCount} CPU(s){(RuntimeFeature.IsDynamicCodeSupported ? "" : ", Native AOT")}")),
    ("threads", Checks.Threads),
    ("tasks", Checks.Tasks),
    ("gc", Checks.Gc),
    ("pinvoke", Checks.PInvoke),
    ("exceptions", Checks.Exceptions),
    ("codegen", Checks.CodeGeneration),
    ("simd", Checks.Simd),
    ("crypto", Checks.Crypto),
    ("files", Checks.Files),
    ("process", Checks.ProcessStart),
    ("sockets", Checks.Sockets),
};
if (httpUrl is not null) checks.Add(("http", () => Checks.Http(httpUrl)));
// Only when it is named: it takes the display of a machine with a graphics card (/dev/dri/card0)
if (selected.Contains("kms")) checks.Add(("kms", Checks.Kms));
// Only when it is named: it needs Mesa in the guest and a graphics card with 3D (/dev/dri/renderD128)
if (selected.Contains("gl")) checks.Add(("gl", GlCheck.Run));

int failures = 0;
foreach (var (name, run) in checks)
{
    if (selected.Count > 0 && !selected.Contains(name) && !(name == "http" && httpUrl is not null)) continue;
    var sw = Stopwatch.StartNew();
    try
    {
        string detail = await run();
        Console.WriteLine($"ok   {name} ({sw.ElapsedMilliseconds} ms): {detail}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"FAIL {name} ({sw.ElapsedMilliseconds} ms): {ex}");
    }
}
Console.WriteLine($"{failures} failure(s)");
return failures;

namespace Nunkernel.GuestApp
{
    internal static class Checks
    {
        /// <summary>Threads, Interlocked, lock, Monitor.Wait/Pulse, thread-local storage (futex, TLS, atomics).</summary>
        public static Task<string> Threads()
        {
            const int n = 4, per = 20000;
            long counter = 0;
            int locked = 0;
            var gate = new object();
            var threads = Enumerable.Range(0, n).Select(_ => new Thread(() =>
            {
                for (int i = 0; i < per; i++)
                {
                    Interlocked.Increment(ref counter);
                    lock (gate) locked++;
                }
            })).ToArray();
            foreach (var t in threads) t.Start();
            foreach (var t in threads) t.Join();
            if (counter != n * per || locked != n * per) throw new InvalidOperationException($"counter {counter}, locked {locked}");

            int turns = 0;
            var pong = new Thread(() =>
            {
                lock (gate)
                    for (int i = 0; i < 100; i++) { while (turns % 2 == 0) Monitor.Wait(gate); turns++; Monitor.Pulse(gate); }
            });
            pong.Start();
            lock (gate)
                for (int i = 0; i < 100; i++) { while (turns % 2 == 1) Monitor.Wait(gate); turns++; Monitor.Pulse(gate); }
            pong.Join();

            using var tls = new ThreadLocal<int>(() => Environment.CurrentManagedThreadId);
            var seen = new int[8];
            Parallel.For(0, seen.Length, i => seen[i] = tls.Value);
            return Task.FromResult($"{n}x{per} increments, {turns} Monitor ping-pongs, Parallel.For on {seen.Distinct().Count()} thread(s)");
        }

        /// <summary>async/await, timers, cancellation and channels on the thread pool.</summary>
        public static async Task<string> Tasks()
        {
            var squares = await Task.WhenAll(Enumerable.Range(0, 32).Select(async i =>
            {
                await Task.Delay(10);
                await Task.Yield();
                return i * i;
            }));
            using var cts = new CancellationTokenSource(50);
            try
            {
                await Task.Delay(10000, cts.Token);
                throw new InvalidOperationException("the delay was not cancelled");
            }
            catch (TaskCanceledException)
            {
            }
            var channel = Channel.CreateUnbounded<int>();
            var producer = Task.Run(async () =>
            {
                for (int i = 0; i < 1000; i++) await channel.Writer.WriteAsync(i);
                channel.Writer.Complete();
            });
            long sum = 0;
            await foreach (int v in channel.Reader.ReadAllAsync()) sum += v;
            await producer;
            if (squares.Sum() != Enumerable.Range(0, 32).Sum(i => i * i) || sum != 499500) throw new InvalidOperationException("wrong results");
            return "32 tasks, a cancelled delay, a channel of 1000 items";
        }

        /// <summary>Allocation, collections, the large object heap, weak references and finalizers.</summary>
        public static Task<string> Gc()
        {
            var weak = MakeWeak();
            long before = GC.GetTotalAllocatedBytes();
            var keep = new List<byte[]>();
            for (int i = 0; i < 20000; i++)
            {
                var a = new byte[i % 2000 + 16];
                if (i % 100 == 0) keep.Add(a);
            }
            var large = new byte[20 * 1024 * 1024];
            large[^1] = 1;
            Finalizable.Count = 0;
            MakeFinalizables();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (weak.IsAlive) throw new InvalidOperationException("a weak reference survived a full collection");
            if (Finalizable.Count != 100) throw new InvalidOperationException($"{Finalizable.Count} of 100 finalizers ran");
            long allocated = GC.GetTotalAllocatedBytes() - before;
            GC.KeepAlive(keep);
            return Task.FromResult($"{allocated / 1048576} MiB allocated, {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} collections, 100 finalizers");

            static WeakReference MakeWeak() => new(new byte[1000]);
            static void MakeFinalizables() { for (int i = 0; i < 100; i++) _ = new Finalizable(); }
        }

        /// <summary>P/Invoke into libc, a native-to-managed callback, native memory.</summary>
        public static unsafe Task<string> PInvoke()
        {
            int pid = Native.getpid();
            if (pid != Environment.ProcessId) throw new InvalidOperationException($"getpid {pid}, Environment.ProcessId {Environment.ProcessId}");
            var utsname = new byte[65 * 6];
            fixed (byte* p = utsname)
                if (Native.uname(p) != 0) throw new InvalidOperationException("uname failed");
            string sysname = Field(0), machine = Field(4);
            int[] values = [5, 3, 9, 1, 7];
            fixed (int* v = values) Native.qsort(v, (nuint)values.Length, sizeof(int), &Native.Compare);
            if (!values.SequenceEqual([1, 3, 5, 7, 9])) throw new InvalidOperationException("qsort did not sort");
            var memory = (byte*)NativeMemory.Alloc(1 << 20);
            new Span<byte>(memory, 1 << 20).Fill(0xAB);
            NativeMemory.Free(memory);
            return Task.FromResult($"getpid, uname ({sysname} {machine}), qsort calling a managed comparer");

            string Field(int i) => Encoding.ASCII.GetString(utsname, 65 * i, Array.IndexOf(utsname, (byte)0, 65 * i) - 65 * i);
        }

        /// <summary>Exceptions through frames and from hardware faults (SIGSEGV becomes NullReferenceException).</summary>
        public static Task<string> Exceptions()
        {
            int caught = 0;
            try { Throw(5); } catch (InvalidOperationException ex) when (ex.Message == "depth 0") { caught++; }
            try { string? s = Environment.GetEnvironmentVariable("NUNKERNEL_UNSET_VARIABLE"); _ = s!.Length; } catch (NullReferenceException) { caught++; }
            try { int zero = Environment.ProcessorCount - Environment.ProcessorCount; _ = 1 / zero; } catch (DivideByZeroException) { caught++; }
            try { checked { int big = int.MaxValue - Environment.ProcessorCount + 1; big += Environment.ProcessorCount; } } catch (OverflowException) { caught++; }
            try { var one = new int[1]; _ = one[Environment.ProcessorCount + 4]; } catch (IndexOutOfRangeException) { caught++; }
            if (caught != 5) throw new InvalidOperationException($"caught {caught} of 5");
            return Task.FromResult("thrown, null dereference, division by zero, overflow, index out of range");

            static void Throw(int depth)
            {
                if (depth == 0) throw new InvalidOperationException("depth 0");
                Throw(depth - 1);
            }
        }

        /// <summary>
        /// Code generated at run time (the guest's CoreCLR JIT writes new code and flushes the instruction cache). Native
        /// AOT has no JIT: there expression trees are interpreted and Reflection.Emit is skipped.
        /// </summary>
        public static Task<string> CodeGeneration()
        {
            var x = Expression.Parameter(typeof(int), "x");
            var triple = Expression.Lambda<Func<int, int>>(Expression.Multiply(Expression.Constant(3), x), x).Compile();
            if (triple(14) != 42) throw new InvalidOperationException("the expression tree computed something else");
            if (!RuntimeFeature.IsDynamicCodeSupported) return Task.FromResult("an interpreted expression tree (no dynamic code)");

            var method = new DynamicMethod("MulAdd", typeof(long), [typeof(long), typeof(long)]);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldc_I8, 7L);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ret);
            var mulAdd = method.CreateDelegate<Func<long, long, long>>();
            if (mulAdd(6, 7) != 49) throw new InvalidOperationException("the DynamicMethod computed something else");
            return Task.FromResult("a DynamicMethod and a compiled expression tree");
        }

        /// <summary>Vector128 and Vector&lt;T&gt; (AdvSIMD).</summary>
        public static Task<string> Simd()
        {
            float dot = Vector128.Dot(Vector128.Create(1f, 2f, 3f, 4f), Vector128.Create(10f, 20f, 30f, 40f));
            var values = Enumerable.Range(0, 1000).ToArray().AsSpan();
            var acc = Vector<int>.Zero;
            int i = 0;
            for (; i <= values.Length - Vector<int>.Count; i += Vector<int>.Count) acc += new Vector<int>(values[i..]);
            int sum = Vector.Sum(acc);
            for (; i < values.Length; i++) sum += values[i];
            if (dot != 300 || sum != 499500) throw new InvalidOperationException($"dot {dot}, sum {sum}");
            return Task.FromResult($"Vector128 accelerated: {Vector128.IsHardwareAccelerated}, AdvSimd: {System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported}");
        }

        /// <summary>Hashing, encryption and random numbers (OpenSSL's libssl and libcrypto).</summary>
        public static Task<string> Crypto()
        {
            var data = Encoding.UTF8.GetBytes("The quick brown fox jumps over the lazy dog");
            string sha = Convert.ToHexStringLower(SHA256.HashData(data));
            if (sha != "d7a8fbb307d7809469ca9abcb0082e4f8d5651e46d3cdb762d02d0bf37c9e592") throw new InvalidOperationException($"SHA-256 {sha}");
            using var aes = Aes.Create();
            aes.Key = new byte[32];
            var iv = new byte[16];
            if (!aes.DecryptCbc(aes.EncryptCbc(data, iv), iv).SequenceEqual(data)) throw new InvalidOperationException("AES round trip");
            _ = RandomNumberGenerator.GetBytes(16);
            return Task.FromResult("SHA-256, AES-256-CBC, random bytes");
        }

        /// <summary>File I/O and memory-mapped files.</summary>
        public static async Task<string> Files()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"guestapp-{Environment.ProcessId}");
            Directory.CreateDirectory(dir);
            try
            {
                string file = Path.Combine(dir, "data.bin");
                var bytes = new byte[1 << 20];
                new Random(1).NextBytes(bytes);
                await File.WriteAllBytesAsync(file, bytes);
                if (!(await File.ReadAllBytesAsync(file)).SequenceEqual(bytes)) throw new InvalidOperationException("read back");
                using var mapped = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(file);
                using var view = mapped.CreateViewAccessor();
                if (view.ReadByte(12345) != bytes[12345]) throw new InvalidOperationException("memory-mapped read");
                return "1 MiB written, read back and memory-mapped";
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        /// <summary>Starting a process (fork and exec from a multithreaded process) with redirected output.</summary>
        public static async Task<string> ProcessStart()
        {
            var start = new ProcessStartInfo("/bin/sh", ["-c", "echo hello from $0; exit 3"]) { RedirectStandardOutput = true };
            using var process = System.Diagnostics.Process.Start(start)!;
            string output = (await process.StandardOutput.ReadToEndAsync()).Trim();
            await process.WaitForExitAsync();
            if (process.ExitCode != 3 || output != "hello from /bin/sh") throw new InvalidOperationException($"exit code {process.ExitCode}, output '{output}'");
            return $"/bin/sh printed '{output}' and exited with 3";
        }

        /// <summary>TCP and UDP over loopback with asynchronous sockets (epoll).</summary>
        public static async Task<string> Sockets()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                var stream = connection.GetStream();
                var buffer = new byte[1 << 16];
                int n, total = 0;
                while ((n = await stream.ReadAsync(buffer)) > 0)
                {
                    total += n;
                    await stream.WriteAsync(buffer.AsMemory(0, n));
                }
                return total;
            });
            var payload = new byte[256 * 1024];
            new Random(2).NextBytes(payload);
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                var stream = client.GetStream();
                var reader = Task.Run(async () =>
                {
                    var echoed = new byte[payload.Length];
                    int offset = 0;
                    while (offset < echoed.Length) offset += await stream.ReadAsync(echoed.AsMemory(offset));
                    return echoed;
                });
                await stream.WriteAsync(payload);
                client.Client.Shutdown(SocketShutdown.Send);
                if (!(await reader).SequenceEqual(payload)) throw new InvalidOperationException("the echo differs");
            }
            int served = await server;

            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var sender = new UdpClient();
            await sender.SendAsync(new byte[] { 1, 2, 3 }, (IPEndPoint)receiver.Client.LocalEndPoint!);
            var datagram = await receiver.ReceiveAsync();
            return $"TCP echo of {served / 1024} KiB, a UDP datagram of {datagram.Buffer.Length} bytes";
        }

        /// <summary>An HTTP GET through the guest's network (the host's NAT): the body's length and first line.</summary>
        public static async Task<string> Http(string url)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            using var response = await http.GetAsync(url);
            response.EnsureSuccessStatusCode();
            string body = await response.Content.ReadAsStringAsync();
            return $"{(int)response.StatusCode}, {body.Length} characters: {body.Split('\n')[0]}";
        }

        /// <summary>
        /// KMS on /dev/dri/card0: a dumb buffer on the connector's preferred mode, a pattern in it (a pixel's blue is
        /// its x, its green its y, its red the two xored), then the middle of it filled with one colour and only that
        /// part flushed. The host reads the picture from its graphics card.
        /// </summary>
        public static unsafe Task<string> Kms()
        {
            const int O_RDWR = 2, O_CLOEXEC = 0x80000, PROT_READ = 1, PROT_WRITE = 2, MAP_SHARED = 1;
            int fd;
            fixed (byte* path = "/dev/dri/card0\0"u8) fd = Native.open(path, O_RDWR | O_CLOEXEC);
            if (fd < 0) throw new InvalidOperationException($"open /dev/dri/card0: errno {Marshal.GetLastPInvokeError()}");
            try
            {
                // The card's one CRTC and connector
                var resources = new Drm.CardResources();
                Ioctl(Drm.GetResources, &resources, "GETRESOURCES");
                if (resources.CountCrtcs < 1 || resources.CountConnectors < 1) throw new InvalidOperationException($"{resources.CountCrtcs} CRTC(s), {resources.CountConnectors} connector(s)");
                uint* crtcs = stackalloc uint[(int)resources.CountCrtcs], connectors = stackalloc uint[(int)resources.CountConnectors];
                resources = new Drm.CardResources { CrtcIdPtr = (ulong)crtcs, CountCrtcs = resources.CountCrtcs, ConnectorIdPtr = (ulong)connectors, CountConnectors = resources.CountConnectors };
                Ioctl(Drm.GetResources, &resources, "GETRESOURCES");

                // Its modes: asking with no room for them probes the connector; the preferred one is first
                var connector = new Drm.GetConnector { ConnectorId = connectors[0] };
                Ioctl(Drm.GetConnectorRequest, &connector, "GETCONNECTOR");
                if (connector.CountModes < 1) throw new InvalidOperationException("the connector has no mode");
                var modes = stackalloc Drm.ModeInfo[(int)connector.CountModes];
                connector = new Drm.GetConnector { ConnectorId = connectors[0], ModesPtr = (ulong)modes, CountModes = connector.CountModes };
                Ioctl(Drm.GetConnectorRequest, &connector, "GETCONNECTOR");
                int width = modes[0].HDisplay, height = modes[0].VDisplay;

                var dumb = new Drm.CreateDumb { Width = (uint)width, Height = (uint)height, Bpp = 32 };
                Ioctl(Drm.CreateDumbRequest, &dumb, "CREATE_DUMB");
                var fb = new Drm.FbCmd { Width = (uint)width, Height = (uint)height, Pitch = dumb.Pitch, Bpp = 32, Depth = 24, Handle = dumb.Handle };
                Ioctl(Drm.AddFb, &fb, "ADDFB");
                var map = new Drm.MapDumb { Handle = dumb.Handle };
                Ioctl(Drm.MapDumbRequest, &map, "MAP_DUMB");
                void* mapped = Native.mmap(null, (nuint)dumb.Size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, (long)map.Offset);
                if ((nint)mapped == -1) throw new InvalidOperationException($"mmap of the dumb buffer: errno {Marshal.GetLastPInvokeError()}");
                var pixels = (byte*)mapped;

                for (int y = 0; y < height; y++)
                {
                    var row = new Span<uint>(pixels + y * dumb.Pitch, width);
                    for (int x = 0; x < width; x++) row[x] = (uint)(((x ^ y) & 0xFF) << 16 | (y & 0xFF) << 8 | (x & 0xFF));
                }
                var crtc = new Drm.Crtc { SetConnectorsPtr = (ulong)connectors, CountConnectors = 1, CrtcId = crtcs[0], FbId = fb.FbId, ModeValid = 1, Mode = modes[0] };
                Ioctl(Drm.SetCrtc, &crtc, "SETCRTC");
                var dirty = new Drm.FbDirtyCmd { FbId = fb.FbId };
                Ioctl(Drm.DirtyFb, &dirty, "DIRTYFB");

                var clip = new Drm.ClipRect { X1 = (ushort)(width / 4), Y1 = (ushort)(height / 4), X2 = (ushort)(width / 4 + width / 2), Y2 = (ushort)(height / 4 + height / 2) };
                for (int y = clip.Y1; y < clip.Y2; y++) new Span<uint>(pixels + y * dumb.Pitch + clip.X1 * 4, clip.X2 - clip.X1).Fill(0x00FF8040);
                // What a client drew outside the rectangle it flushes is not shown yet
                *(uint*)pixels = 0x00123456;
                dirty = new Drm.FbDirtyCmd { FbId = fb.FbId, NumClips = 1, ClipsPtr = (ulong)&clip };
                Ioctl(Drm.DirtyFb, &dirty, "DIRTYFB");

                Native.munmap(mapped, (nuint)dumb.Size);
                return Task.FromResult($"{width}x{height} on connector {connectors[0]} and CRTC {crtcs[0]}, a dumb buffer of {dumb.Size} bytes (pitch {dumb.Pitch})");
            }
            finally
            {
                // With the card closed its framebuffer goes, and the CRTC is turned off
                Native.close(fd);
            }

            void Ioctl(uint request, void* argument, string name)
            {
                if (Native.ioctl(fd, request, argument) != 0) throw new InvalidOperationException($"DRM_IOCTL_MODE_{name}: errno {Marshal.GetLastPInvokeError()}");
            }
        }
    }

    /// <summary>
    /// OpenGL ES on /dev/dri/renderD128 through Mesa (GBM, EGL without a surface): a GBM buffer, as a Wayland client
    /// has for a window, is the target of a framebuffer; it is cleared, a triangle is drawn over its half, and the
    /// picture is read back and checked. The buffer's virtio-gpu resource is told on a line of its own
    /// ("gl-buffer RESOURCE WIDTH HEIGHT") and kept until stdin gives a line or ends, so that the host can read the
    /// same picture from its graphics card.
    /// </summary>
    internal static unsafe class GlCheck
    {
        private const string Gbm = "libgbm.so.1", Egl = "libEGL.so.1", Gles = "libGLESv2.so.2";
        public const int Width = 256, Height = 192;
        /// <summary>The clear colour and the triangle's, as red, green, blue.</summary>
        public static readonly (byte R, byte G, byte B) Clear = (64, 128, 191), Triangle = (255, 0, 0);

        public static Task<string> Run()
        {
            const int O_RDWR = 2, O_CLOEXEC = 0x80000;
            const uint GBM_FORMAT_XRGB8888 = 0x34325258, GBM_BO_USE_RENDERING = 1 << 2;
            const uint EGL_PLATFORM_GBM_KHR = 0x31D7, EGL_OPENGL_ES_API = 0x30A0, EGL_NATIVE_PIXMAP_KHR = 0x30B0;
            const uint GL_RENDERER = 0x1F01, GL_VERSION = 0x1F02, GL_TEXTURE_2D = 0x0DE1, GL_FRAMEBUFFER = 0x8D40, GL_COLOR_ATTACHMENT0 = 0x8CE0,
                GL_FRAMEBUFFER_COMPLETE = 0x8CD5, GL_COLOR_BUFFER_BIT = 0x4000, GL_VERTEX_SHADER = 0x8B31, GL_FRAGMENT_SHADER = 0x8B30,
                GL_FLOAT = 0x1406, GL_TRIANGLES = 4, GL_RGBA = 0x1908, GL_UNSIGNED_BYTE = 0x1401;
            // DRM_IOWR(DRM_COMMAND_BASE + 0x05, struct drm_virtgpu_resource_info)
            const uint DRM_IOCTL_VIRTGPU_RESOURCE_INFO = 0xC0106445;

            int fd;
            fixed (byte* path = "/dev/dri/renderD128\0"u8) fd = Native.open(path, O_RDWR | O_CLOEXEC);
            if (fd < 0) throw new InvalidOperationException($"open /dev/dri/renderD128: errno {Marshal.GetLastPInvokeError()}");
            nint gbm = gbm_create_device(fd);
            if (gbm == 0) throw new InvalidOperationException("gbm_create_device failed");
            nint display = eglGetPlatformDisplay(EGL_PLATFORM_GBM_KHR, gbm, null);
            int major, minor;
            if (display == 0 || eglInitialize(display, &major, &minor) == 0) throw new InvalidOperationException($"eglInitialize: 0x{eglGetError():x}");
            eglBindAPI(EGL_OPENGL_ES_API);
            // No config (EGL_KHR_no_config_context) and no surface (EGL_KHR_surfaceless_context): the target is a framebuffer object
            int* contextAttributes = stackalloc int[] { 0x3098 /* EGL_CONTEXT_CLIENT_VERSION */, 2, 0x3038 /* EGL_NONE */ };
            nint context = eglCreateContext(display, 0, 0, contextAttributes);
            if (context == 0 || eglMakeCurrent(display, 0, 0, context) == 0) throw new InvalidOperationException($"eglCreateContext: 0x{eglGetError():x}");
            string renderer = Marshal.PtrToStringUTF8((nint)glGetString(GL_RENDERER)) ?? "?", version = Marshal.PtrToStringUTF8((nint)glGetString(GL_VERSION)) ?? "?";

            // The buffer, and a texture that is it
            nint bo = gbm_bo_create(gbm, Width, Height, GBM_FORMAT_XRGB8888, GBM_BO_USE_RENDERING);
            if (bo == 0) throw new InvalidOperationException("gbm_bo_create failed");
            nint image = eglCreateImage(display, 0, EGL_NATIVE_PIXMAP_KHR, bo, null);
            if (image == 0) throw new InvalidOperationException($"eglCreateImage of the GBM buffer: 0x{eglGetError():x}");
            nint imageTarget;
            fixed (byte* name = "glEGLImageTargetTexture2DOES\0"u8) imageTarget = eglGetProcAddress(name);
            if (imageTarget == 0) throw new InvalidOperationException("no glEGLImageTargetTexture2DOES");
            uint texture, framebuffer;
            glGenTextures(1, &texture);
            glBindTexture(GL_TEXTURE_2D, texture);
            ((delegate* unmanaged<uint, nint, void>)imageTarget)(GL_TEXTURE_2D, image);
            glGenFramebuffers(1, &framebuffer);
            glBindFramebuffer(GL_FRAMEBUFFER, framebuffer);
            glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture, 0);
            uint status = glCheckFramebufferStatus(GL_FRAMEBUFFER);
            if (status != GL_FRAMEBUFFER_COMPLETE) throw new InvalidOperationException($"the framebuffer is not complete: 0x{status:x}");

            // The clear, then a triangle over the half nearer the origin
            glViewport(0, 0, Width, Height);
            glClearColor(Clear.R / 255f, Clear.G / 255f, Clear.B / 255f, 1);
            glClear(GL_COLOR_BUFFER_BIT);
            uint program = glCreateProgram();
            glAttachShader(program, Shader(GL_VERTEX_SHADER, "attribute vec2 p; void main() { gl_Position = vec4(p, 0.0, 1.0); }"));
            glAttachShader(program, Shader(GL_FRAGMENT_SHADER, "precision mediump float; void main() { gl_FragColor = vec4(1.0, 0.0, 0.0, 1.0); }"));
            fixed (byte* name = "p\0"u8) glBindAttribLocation(program, 0, name);
            glLinkProgram(program);
            int linked;
            glGetProgramiv(program, 0x8B82 /* GL_LINK_STATUS */, &linked);
            if (linked == 0) throw new InvalidOperationException("the program does not link");
            glUseProgram(program);
            float* vertices = stackalloc float[] { -1, -1, 1, -1, -1, 1 };
            glVertexAttribPointer(0, 2, GL_FLOAT, 0, 0, vertices);
            glEnableVertexAttribArray(0);
            glDrawArrays(GL_TRIANGLES, 0, 3);
            glFinish();
            uint error = glGetError();
            if (error != 0) throw new InvalidOperationException($"GL error 0x{error:x}");

            // Read back: row 0 is the framebuffer's y = 0, the buffer's first row
            var pixels = new byte[Width * Height * 4];
            fixed (byte* p = pixels) glReadPixels(0, 0, Width, Height, GL_RGBA, GL_UNSIGNED_BYTE, p);
            int inside = 0, outside = 0;
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                {
                    // The triangle's edge runs from the buffer's (Width, 0) to (0, Height); pixels near it are whichever
                    double side = (x + 0.5) / Width + (y + 0.5) / Height - 1;
                    if (Math.Abs(side) < 0.02) continue;
                    var expected = side < 0 ? Triangle : Clear;
                    int at = (y * Width + x) * 4;
                    if (Math.Abs(pixels[at] - expected.R) > 1 || Math.Abs(pixels[at + 1] - expected.G) > 1 || Math.Abs(pixels[at + 2] - expected.B) > 1)
                        throw new InvalidOperationException($"pixel ({x}, {y}) is {pixels[at]}, {pixels[at + 1]}, {pixels[at + 2]}, not {expected}");
                    if (side < 0) inside++;
                    else outside++;
                }

            // The buffer's resource of the graphics card, for the host
            var info = stackalloc uint[4];
            info[0] = gbm_bo_get_handle(bo).U32;
            string resource = Native.ioctl(fd, DRM_IOCTL_VIRTGPU_RESOURCE_INFO, info) == 0 ? $"resource {info[1]}" : $"no resource (errno {Marshal.GetLastPInvokeError()})";
            if (info[1] != 0)
            {
                Console.Out.WriteLine($"gl-buffer {info[1]} {Width} {Height}");
                Console.Out.Flush();
                Console.In.ReadLine();
            }

            eglMakeCurrent(display, 0, 0, 0);
            eglDestroyImage(display, image);
            gbm_bo_destroy(bo);
            eglDestroyContext(display, context);
            eglTerminate(display);
            gbm_device_destroy(gbm);
            Native.close(fd);
            return Task.FromResult($"{renderer} ({version}), EGL {major}.{minor}; a {Width}x{Height} GBM buffer ({resource}): {inside} pixels of the triangle and {outside} of the clear are right");

            static uint Shader(uint type, string source)
            {
                uint shader = glCreateShader(type);
                byte[] text = Encoding.ASCII.GetBytes(source + "\0");
                fixed (byte* p = text)
                {
                    byte* pointer = p;
                    glShaderSource(shader, 1, &pointer, null);
                }
                glCompileShader(shader);
                int compiled;
                glGetShaderiv(shader, 0x8B81 /* GL_COMPILE_STATUS */, &compiled);
                if (compiled == 0) throw new InvalidOperationException($"the shader does not compile: {source}");
                return shader;
            }
        }

        /// <summary>union gbm_bo_handle.</summary>
        [StructLayout(LayoutKind.Explicit, Size = 8)]
        private struct BoHandle
        {
            [FieldOffset(0)] public uint U32;
        }

        [DllImport(Gbm)] private static extern nint gbm_create_device(int fd);
        [DllImport(Gbm)] private static extern void gbm_device_destroy(nint device);
        [DllImport(Gbm)] private static extern nint gbm_bo_create(nint device, uint width, uint height, uint format, uint flags);
        [DllImport(Gbm)] private static extern BoHandle gbm_bo_get_handle(nint bo);
        [DllImport(Gbm)] private static extern void gbm_bo_destroy(nint bo);

        [DllImport(Egl)] private static extern nint eglGetPlatformDisplay(uint platform, nint nativeDisplay, nint* attributes);
        [DllImport(Egl)] private static extern int eglInitialize(nint display, int* major, int* minor);
        [DllImport(Egl)] private static extern int eglTerminate(nint display);
        [DllImport(Egl)] private static extern int eglBindAPI(uint api);
        [DllImport(Egl)] private static extern nint eglCreateContext(nint display, nint config, nint share, int* attributes);
        [DllImport(Egl)] private static extern int eglDestroyContext(nint display, nint context);
        [DllImport(Egl)] private static extern int eglMakeCurrent(nint display, nint draw, nint read, nint context);
        [DllImport(Egl)] private static extern nint eglCreateImage(nint display, nint context, uint target, nint buffer, nint* attributes);
        [DllImport(Egl)] private static extern int eglDestroyImage(nint display, nint image);
        [DllImport(Egl)] private static extern nint eglGetProcAddress(byte* name);
        [DllImport(Egl)] private static extern int eglGetError();

        [DllImport(Gles)] private static extern byte* glGetString(uint name);
        [DllImport(Gles)] private static extern uint glGetError();
        [DllImport(Gles)] private static extern void glGenTextures(int count, uint* textures);
        [DllImport(Gles)] private static extern void glBindTexture(uint target, uint texture);
        [DllImport(Gles)] private static extern void glGenFramebuffers(int count, uint* framebuffers);
        [DllImport(Gles)] private static extern void glBindFramebuffer(uint target, uint framebuffer);
        [DllImport(Gles)] private static extern void glFramebufferTexture2D(uint target, uint attachment, uint textureTarget, uint texture, int level);
        [DllImport(Gles)] private static extern uint glCheckFramebufferStatus(uint target);
        [DllImport(Gles)] private static extern void glViewport(int x, int y, int width, int height);
        [DllImport(Gles)] private static extern void glClearColor(float red, float green, float blue, float alpha);
        [DllImport(Gles)] private static extern void glClear(uint mask);
        [DllImport(Gles)] private static extern uint glCreateShader(uint type);
        [DllImport(Gles)] private static extern void glShaderSource(uint shader, int count, byte** sources, int* lengths);
        [DllImport(Gles)] private static extern void glCompileShader(uint shader);
        [DllImport(Gles)] private static extern void glGetShaderiv(uint shader, uint name, int* value);
        [DllImport(Gles)] private static extern uint glCreateProgram();
        [DllImport(Gles)] private static extern void glAttachShader(uint program, uint shader);
        [DllImport(Gles)] private static extern void glBindAttribLocation(uint program, uint index, byte* name);
        [DllImport(Gles)] private static extern void glLinkProgram(uint program);
        [DllImport(Gles)] private static extern void glGetProgramiv(uint program, uint name, int* value);
        [DllImport(Gles)] private static extern void glUseProgram(uint program);
        [DllImport(Gles)] private static extern void glVertexAttribPointer(uint index, int size, uint type, byte normalized, int stride, void* pointer);
        [DllImport(Gles)] private static extern void glEnableVertexAttribArray(uint index);
        [DllImport(Gles)] private static extern void glDrawArrays(uint mode, int first, int count);
        [DllImport(Gles)] private static extern void glFinish();
        [DllImport(Gles)] private static extern void glReadPixels(int x, int y, int width, int height, uint format, uint type, void* pixels);
    }

    internal sealed class Finalizable
    {
        public static int Count;

        ~Finalizable() => Interlocked.Increment(ref Count);
    }

    internal static unsafe class Native
    {
        [DllImport("libc")]
        public static extern int getpid();

        [DllImport("libc")]
        public static extern int uname(byte* buf);

        [DllImport("libc")]
        public static extern void qsort(void* items, nuint count, nuint size, delegate* unmanaged<void*, void*, int> compare);

        [UnmanagedCallersOnly]
        public static int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);

        [DllImport("libc", SetLastError = true)]
        public static extern int open(byte* path, int flags);

        [DllImport("libc")]
        public static extern int close(int fd);

        [DllImport("libc", SetLastError = true)]
        public static extern int ioctl(int fd, nuint request, void* argument);

        [DllImport("libc", SetLastError = true)]
        public static extern void* mmap(void* address, nuint length, int protection, int flags, int fd, long offset);

        [DllImport("libc")]
        public static extern int munmap(void* address, nuint length);
    }

    /// <summary>The KMS ioctls of drm_mode.h and their arguments (the layouts are the kernel's).</summary>
    internal static unsafe class Drm
    {
        // _IOWR('d', number, sizeof argument)
        public const uint GetResources = 0xC04064A0, SetCrtc = 0xC06864A2, GetConnectorRequest = 0xC05064A7, AddFb = 0xC01C64AE,
            DirtyFb = 0xC01864B1, CreateDumbRequest = 0xC02064B2, MapDumbRequest = 0xC01064B3;

        /// <summary>struct drm_mode_card_res.</summary>
        public struct CardResources
        {
            public ulong FbIdPtr, CrtcIdPtr, ConnectorIdPtr, EncoderIdPtr;
            public uint CountFbs, CountCrtcs, CountConnectors, CountEncoders, MinWidth, MaxWidth, MinHeight, MaxHeight;
        }

        /// <summary>struct drm_mode_modeinfo.</summary>
        public struct ModeInfo
        {
            public uint Clock;
            public ushort HDisplay, HSyncStart, HSyncEnd, HTotal, HSkew, VDisplay, VSyncStart, VSyncEnd, VTotal, VScan;
            public uint VRefresh, Flags, Type;
            public fixed byte Name[32];
        }

        /// <summary>struct drm_mode_get_connector.</summary>
        public struct GetConnector
        {
            public ulong EncodersPtr, ModesPtr, PropsPtr, PropValuesPtr;
            public uint CountModes, CountProps, CountEncoders, EncoderId, ConnectorId, ConnectorType, ConnectorTypeId, Connection, MmWidth, MmHeight, Subpixel, Pad;
        }

        /// <summary>struct drm_mode_crtc.</summary>
        public struct Crtc
        {
            public ulong SetConnectorsPtr;
            public uint CountConnectors, CrtcId, FbId, X, Y, GammaSize, ModeValid;
            public ModeInfo Mode;
        }

        /// <summary>struct drm_mode_create_dumb.</summary>
        public struct CreateDumb
        {
            public uint Height, Width, Bpp, Flags, Handle, Pitch;
            public ulong Size;
        }

        /// <summary>struct drm_mode_fb_cmd.</summary>
        public struct FbCmd
        {
            public uint FbId, Width, Height, Pitch, Bpp, Depth, Handle;
        }

        /// <summary>struct drm_mode_map_dumb.</summary>
        public struct MapDumb
        {
            public uint Handle, Pad;
            public ulong Offset;
        }

        /// <summary>struct drm_mode_fb_dirty_cmd.</summary>
        public struct FbDirtyCmd
        {
            public uint FbId, Flags, Color, NumClips;
            public ulong ClipsPtr;
        }

        /// <summary>struct drm_clip_rect.</summary>
        public struct ClipRect
        {
            public ushort X1, Y1, X2, Y2;
        }
    }
}

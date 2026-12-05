// Runtime checks for the guest (design document, section 12): each exercises a part of Linux that CoreCLR depends on
// and prints "ok NAME (ms): detail" or "FAIL NAME (ms): exception". The exit code is the number of failures.
//
//   Nunkernel.GuestApp [CHECK...] [--http URL]
//
// Without CHECKs every check runs; --http adds a GET of URL (a server on the host, through the guest's network).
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
    }
}

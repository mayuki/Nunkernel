#:property AllowUnsafeBlocks=true
#:property PublishAot=false
// What a call into one of many separately compiled methods costs on this host, by how many of them are in use and
// by where the runtime puts their code (docs/dotnet-guest-performance.md, "Calibrating the cache").
//
//   dotnet run --file eng/code-placement-bench.cs -c Release -- MODE COUNT [BLOCKS] [STEPS]
//
// MODE is how each method is loaded:
//   collect   a collectible dynamic assembly each, the way Nunkernel loads kwemu's guest-JIT modules
//   shared    a collectible dynamic assembly for every 64 methods (they share its code heap)
//   run       a dynamic assembly each that is never unloaded
//   dynamic   a DynamicMethod each
// A method is a switch over BLOCKS (32) straight-line blocks of STEPS (20) load-add-xor-store steps on a small buffer,
// compiled with full optimization. A call runs one block, chosen at random, of one method, chosen at random among the
// first 1, 8, 32, ... of the COUNT that were built.
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

if (args.Length < 2 || args[0] is not ("collect" or "shared" or "run" or "dynamic") || !int.TryParse(args[1], out int count))
{
    Console.Error.WriteLine("usage: code-placement-bench.cs collect|shared|run|dynamic COUNT [BLOCKS] [STEPS]");
    return 1;
}
string mode = args[0];
int blocks = args.Length > 2 ? int.Parse(args[2]) : 32;
int steps = args.Length > 3 ? int.Parse(args[3]) : 20;

var keepAlive = new List<object>();
var entries = new nint[count];
var building = Stopwatch.StartNew();
for (int i = 0; i < count; i++) entries[i] = Bench.Build(mode, i, blocks, steps, keepAlive);
building.Stop();

nint lowest = entries.Min(), highest = entries.Max();
Console.WriteLine($"{mode}: {count} methods built in {building.Elapsed.TotalSeconds:F1} s; their entry points span {(highest - lowest) / 1048576.0:F1} MiB, " +
    $"{entries.Select(e => e >> 12).Distinct().Count()} pages of 4 KiB, {entries.Select(e => e & 0xFFFF).Distinct().Count()} distinct offsets within 64 KiB; " +
    $"the first four: {string.Join(' ', entries.Take(4).Select(e => e.ToString("x")))}");

unsafe
{
    byte* buffer = (byte*)NativeMemory.AllocZeroed(1 << 16);
    foreach (int inUse in (ReadOnlySpan<int>)[1, 8, 32, 128, 512, 2048, 8192])
    {
        if (inUse > count) break;
        const long Calls = 20_000_000;
        Bench.Run(entries, inUse, blocks, Calls / 10, buffer);
        var running = Stopwatch.StartNew();
        Bench.Run(entries, inUse, blocks, Calls, buffer);
        running.Stop();
        Console.WriteLine($"  {inUse,5} methods in use: {running.Elapsed.TotalNanoseconds / Calls,7:F1} ns a call");
    }
    NativeMemory.Free(buffer);
}
GC.KeepAlive(keepAlive);
return 0;

static unsafe class Bench
{
    private static ModuleBuilder? s_shared;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static long Run(nint[] entries, int inUse, int blocks, long calls, byte* buffer)
    {
        ulong x = 88172645463325252UL;
        long sum = 0;
        for (long i = 0; i < calls; i++)
        {
            x ^= x << 13; x ^= x >> 7; x ^= x << 17;
            nint entry = entries[(int)((x >> 32) % (uint)inUse)];
            sum += ((delegate*<long, long, long>)entry)((long)buffer, (long)((x >> 8) % (uint)blocks));
        }
        return sum;
    }

    /// <summary>Builds and compiles method <paramref name="index"/> and returns its entry point.</summary>
    public static nint Build(string mode, int index, int blocks, int steps, List<object> keepAlive)
    {
        if (mode == "dynamic")
        {
            var dynamic = new DynamicMethod($"f{index}", typeof(long), [typeof(long), typeof(long)], typeof(Bench).Module, skipVisibility: true);
            Emit(dynamic.GetILGenerator(), blocks, steps, index);
            keepAlive.Add(dynamic.CreateDelegate<Func<long, long, long>>());
            // A DynamicMethod has no public handle: the runtime's own accessor gives the one to prepare and enter it by.
            var descriptor = typeof(DynamicMethod).GetMethod("GetMethodDescriptor", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new NotSupportedException("this runtime has no DynamicMethod.GetMethodDescriptor");
            var handle = (RuntimeMethodHandle)descriptor.Invoke(dynamic, null)!;
            RuntimeHelpers.PrepareMethod(handle);
            return handle.GetFunctionPointer();
        }

        if (mode != "shared" || index % 64 == 0)
        {
            var access = mode == "run" ? AssemblyBuilderAccess.Run : AssemblyBuilderAccess.RunAndCollect;
            s_shared = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName($"M{index}"), access).DefineDynamicModule("m");
        }
        var type = s_shared!.DefineType($"F{index}", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var builder = type.DefineMethod("f", MethodAttributes.Public | MethodAttributes.Static, typeof(long), [typeof(long), typeof(long)]);
        builder.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
        Emit(builder.GetILGenerator(), blocks, steps, index);
        var method = type.CreateType().GetMethod("f")!;
        keepAlive.Add(method);
        RuntimeHelpers.PrepareMethod(method.MethodHandle);
        return method.MethodHandle.GetFunctionPointer();
    }

    /// <summary>long f(long buffer, long block): runs one of the blocks; each step is t = (*(long*)(buffer + a) + c) ^ t; *(long*)(buffer + b) = t.</summary>
    private static void Emit(ILGenerator il, int blocks, int steps, int seed)
    {
        var random = new Random(seed);
        var t = il.DeclareLocal(typeof(long));
        var labels = new Label[blocks];
        foreach (ref var label in labels.AsSpan()) label = il.DefineLabel();
        var end = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stloc, t);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Switch, labels);
        il.Emit(OpCodes.Br, end);
        foreach (var label in labels)
        {
            il.MarkLabel(label);
            for (int step = 0; step < steps; step++)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Conv_I);
                il.Emit(OpCodes.Ldc_I4, random.Next(0, 8000) & ~7);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldind_I8);
                il.Emit(OpCodes.Ldc_I4, random.Next(1, 1 << 20));
                il.Emit(OpCodes.Conv_I8);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldloc, t);
                il.Emit(OpCodes.Xor);
                il.Emit(OpCodes.Stloc, t);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Conv_I);
                il.Emit(OpCodes.Ldc_I4, random.Next(0, 8000) & ~7);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldloc, t);
                il.Emit(OpCodes.Stind_I8);
            }
            il.Emit(OpCodes.Br, end);
        }
        il.MarkLabel(end);
        il.Emit(OpCodes.Ldloc, t);
        il.Emit(OpCodes.Ret);
    }
}

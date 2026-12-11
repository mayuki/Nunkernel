using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel;

/// <summary>What <see cref="KernelPrecompiler.PrecompileAsync"/> is doing.</summary>
/// <param name="Stage">
/// <c>download</c> (fetching crossgen2; <paramref name="Loaded"/> and <paramref name="Total"/> are bytes),
/// <c>compile</c> (the kernel to an assembly), <c>crossgen2</c> (precompiling it to native code) or <c>done</c>.
/// </param>
public sealed record KernelPrecompileProgress(string Stage, long Loaded = 0, long? Total = null);

public sealed record KernelPrecompilerOptions
{
    /// <summary>Where precompiled kernels (and a downloaded crossgen2) are kept. Default: <see cref="DistroImages.DefaultCacheDirectory"/>.</summary>
    public string? CacheDirectory { get; init; }
    /// <summary>
    /// The crossgen2 executable (or the directory holding it). Default: NUNKERNEL_CROSSGEN2, else the package of the
    /// running runtime's version in the NuGet packages folder or the cache, else downloaded (<see cref="AllowDownload"/>).
    /// </summary>
    public string? Crossgen2Path { get; init; }
    /// <summary>Download crossgen2 (the Microsoft.NETCore.App.Crossgen2 package, about 15 MB) when it is not found.</summary>
    public bool AllowDownload { get; init; } = true;
    /// <summary>A NuGet v3 flat container to download it from. Default: NUNKERNEL_NUGET_SOURCE, else nuget.org.</summary>
    public string? PackageSource { get; init; }
    /// <summary>crossgen2's compiler threads.</summary>
    public int Parallelism { get; init; } = Environment.ProcessorCount;
    /// <summary>
    /// Build the image for a guarded memory (no bounds checks, see <see cref="Host.KernelOptions.GuardedMemory"/>), where
    /// this process can have one; false builds one that checks every access. <see cref="LinuxMachine"/> sets it from
    /// <see cref="LinuxMachineOptions.GuardedMemory"/>.
    /// </summary>
    public bool GuardedMemory { get; init; } = true;
    /// <summary>
    /// A saved assembly of the kernel (<see cref="KernelAssembly"/>, such as the repository's
    /// <c>kernel/unkernel.cil.dll</c>) to precompile instead of compiling the kernel again. Ignored unless it is
    /// current (<see cref="KernelAssembly.Check"/>) and holds the kernel's functions whole
    /// (<see cref="KernelAssembly.IsSplit"/>): split for the JIT, as it is saved by default, the kernel would run a
    /// tenth slower precompiled. <see cref="LinuxMachine"/> sets it to the kernel's own.
    /// </summary>
    public string? KernelAssemblyPath { get; init; }
    public Action<KernelPrecompileProgress>? Progress { get; init; }
    public HttpClient? HttpClient { get; init; }
}

/// <summary>
/// Precompiles a kernel to native code ahead of time (ReadyToRun) and keeps the result in a cache directory.
/// </summary>
/// <remarks>
/// <para>
/// A kernel compiled at start-up is a dynamic assembly, which the runtime JIT-compiles function by function. CoreCLR's
/// JIT does not optimize huge methods at run time (it falls back to MinOpts past about 60 KB of IL), and the functions
/// largest of the kernel are huge (process creation, the device ioctls). For the JIT they are split into
/// several methods (<see cref="KernelOptions.SplitKernelFunctions"/>); precompiled code is optimized whatever the
/// size, so here they stay whole, which is a little faster still, and the kernel needs neither compilation at
/// start-up nor the JIT while the first programs run.
/// </para>
/// <para>
/// The kernel is saved as an assembly with whole functions (<see cref="KernelAssembly"/>; the saved one of
/// <see cref="KernelPrecompilerOptions.KernelAssemblyPath"/> when it is current and whole) and compiled by crossgen2, the SDK's
/// ReadyToRun compiler, of the running runtime's version, against the running runtime's own assemblies. The image
/// is named after the kernel, this build of Nunkernel, the runtime version, the compiler options and whether it is
/// for a guarded memory, so a change of any of them builds a new one. Images are about 28 MB (55 MB with bounds checks); nothing deletes old ones.
/// </para>
/// </remarks>
public static class KernelPrecompiler
{
    // Codegen options for crossgen2. The JIT tracks (keeps in registers, analyses) at most 1024 locals of a method by
    // default; once the JIT has added its temporaries the kernel's biggest functions have more, and the untracked ones
    // live on the stack. (Measured with kwemu's interpreter, when the kernel had it: about twice as fast with a higher limit.)
    private static readonly string[] s_codegenOptions = ["JitMaxLocalsToTrack=16384"];
    // Bump when the way images are built changes
    // 2: the helpers of Nunkernel.Runtime are inlined (--opt-cross-module)
    // 3: the compilation ID names the compiler's source, not its build: the build's MVID is in the key
    private const int Format = 3;
    private const string DefaultPackageSource = "https://api.nuget.org/v3-flatcontainer/";

    private static readonly SemaphoreSlim s_lock = new(1, 1);
    private static readonly Lazy<HttpClient> s_http = new(() => new HttpClient { Timeout = TimeSpan.FromMinutes(30) });

    /// <summary>The running runtime's product version (Microsoft.NETCore.App, e.g. 11.0.0), which crossgen2's must match.</summary>
    // Not System.Private.CoreLib's informational version: that is the build's (11.0.0-rtm.26529.118), not the package's
    public static string RuntimeVersion { get; } =
        RuntimeInformation.FrameworkDescription.StartsWith(".NET ", StringComparison.Ordinal)
            ? RuntimeInformation.FrameworkDescription[".NET ".Length..].Trim()
            : Environment.Version.ToString(3);

    /// <summary>The runtime identifier of the crossgen2 package for this machine, or null when there is none.</summary>
    public static string? RuntimeIdentifier { get; } = GetRuntimeIdentifier();

    /// <summary>Where the precompiled image of <paramref name="kernel"/> is (or would be) cached.</summary>
    public static string GetImagePath(WasmModule kernel, KernelPrecompilerOptions? options = null)
    {
        var key = new StringBuilder()
            .Append("format=").Append(Format).Append('\n')
            .Append("compilation=").Append(WasmCompiler.GetCompilationId(kernel)).Append('\n')
            // The image inlines Nunkernel.Runtime's helpers (--opt-cross-module): it is for this very build of it
            .Append("runtimeBuild=").Append(typeof(WasmCompiler).Module.ModuleVersionId.ToString("N")).Append('\n')
            .Append("runtime=").Append(RuntimeVersion).Append('\n')
            .Append("rid=").Append(RuntimeIdentifier).Append('\n')
            .Append("codegen=").AppendJoin(' ', s_codegenOptions).Append('\n')
            .Append("memory=").Append(Guarded(options) ? "guarded" : "checked").Append('\n')
            // (made of the saved assembly that holds the kernel's CPU for guest code, and of which sources' CPU: FromSaved)
            .Append("cpu=").Append(FromSaved(kernel, options) is { } saved ? KernelAssembly.CpuSources(saved) : null).Append('\n');
        string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())))[..32];
        return Path.Combine(CacheRoot(options), "kernels", $"kernel-{id}.dll");
    }

    /// <summary>
    /// The saved assembly the image is made of, where it is not compiled from the kernel's module again: one that
    /// is current and has the kernel's functions whole, which crossgen2 compiles best; or one that holds the
    /// kernel's CPU for guest code (eng/update-kernel), although its functions are split: the image then has the
    /// CPU in it as the saved assembly has, and the kernel's code calls it there. Null: compiled from the module.
    /// </summary>
    private static string? FromSaved(WasmModule kernel, KernelPrecompilerOptions? options)
    {
        if (options?.KernelAssemblyPath is not { } saved || KernelAssembly.Check(kernel, saved, Guarded(options)) != KernelAssemblyStatus.Current) return null;
        return !KernelAssembly.IsSplit(saved) || KernelAssembly.CpuSources(saved) is not null ? saved : null;
    }

    /// <summary>The cached precompiled image of <paramref name="kernel"/>, or null when it has not been built.</summary>
    public static string? FindCached(WasmModule kernel, KernelPrecompilerOptions? options = null)
    {
        string path = GetImagePath(kernel, options);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// The precompiled image of <paramref name="kernel"/>, building it first when it is not in the cache (about ten
    /// seconds on four cores, plus crossgen2's download the first time). Pass the path to
    /// <see cref="Host.KernelHost.StartAsync"/>, or let <see cref="LinuxMachine"/> do all this (<see cref="LinuxMachineOptions.Precompile"/>).
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">There is no crossgen2 for this machine, or Nunkernel.Runtime has no file (a single-file app).</exception>
    /// <exception cref="InvalidOperationException">crossgen2 failed.</exception>
    public static async Task<string> PrecompileAsync(WasmModule kernel, KernelPrecompilerOptions? options = null, CancellationToken cancellationToken = default)
    {
        string image = GetImagePath(kernel, options);
        if (File.Exists(image)) return image;
        await s_lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(image)) return image;
            string runtimeAssembly = typeof(WasmCompiler).Assembly.Location;
            if (runtimeAssembly.Length == 0)
                throw new PlatformNotSupportedException("Nunkernel.Runtime is not a file (a single-file app?): crossgen2 needs it as a reference");
            string crossgen2 = await GetCrossgen2Async(options, cancellationToken).ConfigureAwait(false);

            string dir = Path.GetDirectoryName(image)!;
            Directory.CreateDirectory(dir);
            string temp = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(image)}.{Guid.NewGuid():N}");
            string il = temp + ".il.dll", output = temp + ".tmp";
            try
            {
                if (FromSaved(kernel, options) is { } saved)
                {
                    // The kernel is already compiled to CIL: its functions whole, or its CPU for guest code in it
                    File.Copy(saved, il);
                }
                else
                {
                    // Whole functions: crossgen2 optimizes them whatever their size, and a split costs calls
                    options?.Progress?.Invoke(new KernelPrecompileProgress("compile"));
                    await KernelAssembly.SaveAsync(kernel, il, Guarded(options), splitFunctions: false, cancellationToken).ConfigureAwait(false);
                }

                options?.Progress?.Invoke(new KernelPrecompileProgress("crossgen2"));
                string framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
                List<string> args =
                [
                    il, "-o", output, "-O",
                    "--targetos", OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux",
                    "--targetarch", RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64",
                    "-r", Path.Combine(framework, "*.dll"),
                    "-r", runtimeAssembly,
                    "--parallelism", Math.Max(1, options?.Parallelism ?? Environment.ProcessorCount).ToString(),
                    // Let the compiler inline Nunkernel.Runtime's code (WasmOps: select, bit counts, rotations...),
                    // which is outside the image's version bubble. Otherwise each use is a call through an import
                    // cell and the runtime's stub for the method, in code that is rarely recompiled: the kernel's
                    // hot loops stay in the image's code for good. The runtime checks the helpers' IL against
                    // what was inlined when it loads a method; the image is built for this build of Nunkernel.Runtime
                    // anyway (runtimeBuild in GetImagePath), which is loaded before it, as the option requires.
                    $"--opt-cross-module:{Path.GetFileNameWithoutExtension(runtimeAssembly)}",
                ];
                foreach (var option in s_codegenOptions) args.AddRange(["--codegenopt", option]);
                // Diagnostics: a perf map of the image (method names by RVA) for profilers that cannot read
                // ReadyToRun code. It does not change the code, so the image keeps its name; an image already
                // cached is not built again (use another NUNKERNEL_CACHE_DIR to get the map).
                if (Environment.GetEnvironmentVariable("NUNKERNEL_PERFMAP_DIR") is { Length: > 0 } perfMapDir)
                    args.AddRange(["--perfmap", "--perfmap-path", perfMapDir]);
                // Diagnostics: more JIT options for crossgen2 (NUNKERNEL_CROSSGEN2_CODEGENOPTS="A=1;B=2"), e.g. to list a method
                if (Environment.GetEnvironmentVariable("NUNKERNEL_CROSSGEN2_CODEGENOPTS") is { Length: > 0 } extra)
                    foreach (var option in extra.Split(';', StringSplitOptions.RemoveEmptyEntries)) args.AddRange(["--codegenopt", option]);
                await RunAsync(crossgen2, args, cancellationToken).ConfigureAwait(false);
                if (!File.Exists(output)) throw new InvalidOperationException("crossgen2 wrote no image");

                try
                {
                    File.Move(output, image);
                }
                catch (IOException) when (File.Exists(image))
                {
                    // Another process built it meanwhile
                }
            }
            finally
            {
                File.Delete(il);
                File.Delete(output);
            }
            options?.Progress?.Invoke(new KernelPrecompileProgress("done"));
            return image;
        }
        finally
        {
            s_lock.Release();
        }
    }

    /// <summary>
    /// The crossgen2 executable for the running runtime: <see cref="KernelPrecompilerOptions.Crossgen2Path"/> or
    /// NUNKERNEL_CROSSGEN2, the Microsoft.NETCore.App.Crossgen2 package in the NuGet packages folder or in the cache,
    /// else the package downloaded into the cache.
    /// </summary>
    public static async Task<string> GetCrossgen2Async(KernelPrecompilerOptions? options = null, CancellationToken cancellationToken = default)
    {
        string exe = OperatingSystem.IsWindows() ? "crossgen2.exe" : "crossgen2";
        if ((options?.Crossgen2Path ?? Environment.GetEnvironmentVariable("NUNKERNEL_CROSSGEN2")) is { Length: > 0 } given)
        {
            string path = Directory.Exists(given) ? Path.Combine(given, exe) : given;
            return File.Exists(path) ? Path.GetFullPath(path) : throw new FileNotFoundException($"crossgen2 was not found at {path}", path);
        }

        string rid = RuntimeIdentifier ?? throw new PlatformNotSupportedException($"there is no crossgen2 for {RuntimeInformation.RuntimeIdentifier}");
        string id = $"microsoft.netcore.app.crossgen2.{rid}";
        string version = RuntimeVersion.ToLowerInvariant();
        string packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } np
            ? np
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        string restored = Path.Combine(packages, id, version, "tools", exe);
        if (File.Exists(restored)) return restored;

        string cached = Path.Combine(CacheRoot(options), "crossgen2", $"{rid}.{version}");
        if (File.Exists(Path.Combine(cached, exe))) return Path.Combine(cached, exe);
        if (options?.AllowDownload == false)
            throw new FileNotFoundException($"crossgen2 {version} for {rid} was not found (looked in {Path.GetDirectoryName(restored)} and {cached})");

        string source = options?.PackageSource ?? Environment.GetEnvironmentVariable("NUNKERNEL_NUGET_SOURCE") ?? DefaultPackageSource;
        if (!source.EndsWith('/')) source += "/";
        string url = $"{source}{id}/{version}/{id}.{version}.nupkg";
        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        string temp = $"{cached}.{Guid.NewGuid():N}";
        try
        {
            var http = options?.HttpClient ?? s_http.Value;
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;
            await using (var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var file = new FileStream(temp + ".nupkg", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                long loaded = 0;
                int n;
                while ((n = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                    loaded += n;
                    options?.Progress?.Invoke(new KernelPrecompileProgress("download", loaded, total));
                }
            }

            // The compiler is the package's tools directory (flat: crossgen2, its JITs and the JIT interface)
            Directory.CreateDirectory(temp);
            using (var zip = ZipFile.OpenRead(temp + ".nupkg"))
            {
                foreach (var entry in zip.Entries)
                {
                    if (!entry.FullName.StartsWith("tools/", StringComparison.Ordinal) || entry.Name.Length == 0
                        || entry.FullName != "tools/" + entry.Name || entry.Name.StartsWith('.'))
                        continue;
                    string path = Path.Combine(temp, entry.Name);
                    entry.ExtractToFile(path);
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
            }
            if (!File.Exists(Path.Combine(temp, exe))) throw new InvalidDataException($"{url} has no tools/{exe}");
            try
            {
                Directory.Move(temp, cached);
            }
            catch (IOException) when (File.Exists(Path.Combine(cached, exe)))
            {
                // Another process downloaded it meanwhile
            }
        }
        finally
        {
            File.Delete(temp + ".nupkg");
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
        return Path.Combine(cached, exe);
    }

    private static async Task RunAsync(string file, IEnumerable<string> args, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"cannot start {file}");
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        string output = (await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"crossgen2 failed with exit code {process.ExitCode}: {(output.Length > 2000 ? output[^2000..] : output)}");
    }

    /// <summary>An image for a guarded memory is of no use where the process cannot have one.</summary>
    private static bool Guarded(KernelPrecompilerOptions? options) => (options?.GuardedMemory ?? true) && LinearMemory.IsGuardSupported;

    private static string CacheRoot(KernelPrecompilerOptions? options) => options?.CacheDirectory ?? DistroImages.DefaultCacheDirectory;

    private static string? GetRuntimeIdentifier()
    {
        string? arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null,
        };
        string? os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : OperatingSystem.IsLinux() ? (RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.Ordinal) ? "linux-musl" : "linux")
            : null;
        return arch is null || os is null ? null : $"{os}-{arch}";
    }
}

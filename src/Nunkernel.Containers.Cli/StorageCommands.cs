using System.CommandLine;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Pipelines;
using System.Text.Json.Nodes;

namespace Nunkernel.Containers.Cli;

/// <summary>Volumes, mounts and <c>cp</c>.</summary>
internal static class StorageCommands
{
    // ---- Mount flags ----

    /// <summary><c>-v SRC:DST[:OPTS]</c> (a host path when SRC starts with /, . or ~, or a drive letter; else a volume's name), or <c>-v DST</c> (an anonymous volume).</summary>
    public static ContainerMount ParseVolume(string text)
    {
        string source = "", rest = text;
        // C:\dir:/target on Windows
        if (text.Length > 2 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] is '\\' or '/')
        {
            int colon = text.IndexOf(':', 2);
            if (colon < 0) throw new FormatException($"invalid volume specification: {text}");
            source = text[..colon];
            rest = text[(colon + 1)..];
        }
        else if (text.IndexOf(':') is var first and > 0)
        {
            source = text[..first];
            rest = text[(first + 1)..];
        }
        string[] parts = rest.Split(':');
        if (parts.Length > 2 || parts[0].Length == 0) throw new FormatException($"invalid volume specification: {text}");
        string target = parts[0];
        string[] options = parts.Length > 1 ? parts[1].Split(',') : [];
        bool readOnly = options.Contains("ro");
        foreach (string option in options)
            if (option is not ("ro" or "rw" or "z" or "Z" or "consistent" or "cached" or "delegated" or "nocopy" or "rprivate" or "private"))
                throw new FormatException($"invalid volume option {option} in {text}");
        if (source.Length == 0) return ContainerMount.Volume(null, target, readOnly);
        if (IsHostPath(source))
        {
            string host = Path.GetFullPath(source.StartsWith('~') ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), source.TrimStart('~', '/', '\\')) : source);
            // docker run -v makes a missing host directory (--mount does not)
            if (!File.Exists(host)) Directory.CreateDirectory(host);
            return ContainerMount.Bind(host, target, readOnly);
        }
        return ContainerMount.Volume(source, target, readOnly);
    }

    private static bool IsHostPath(string source)
        => source.StartsWith('/') || source.StartsWith('.') || source.StartsWith('~') || source.StartsWith('\\')
            || source.Length > 2 && char.IsAsciiLetter(source[0]) && source[1] == ':';

    /// <summary><c>--mount type=bind|volume|tmpfs,source=...,target=...[,readonly][,tmpfs-size=...][,tmpfs-mode=...]</c>.</summary>
    public static ContainerMount ParseMount(string text)
    {
        string type = "volume";
        string? source = null, target = null;
        bool readOnly = false;
        var tmpfs = new List<string>();
        foreach (string field in text.Split(','))
        {
            int eq = field.IndexOf('=');
            string key = (eq < 0 ? field : field[..eq]).Trim().ToLowerInvariant();
            string value = eq < 0 ? "" : field[(eq + 1)..];
            switch (key)
            {
                case "type": type = value; break;
                case "source" or "src": source = value; break;
                case "target" or "destination" or "dst": target = value; break;
                case "readonly" or "ro": readOnly = value is "" or "true" or "1"; break;
                case "tmpfs-size": tmpfs.Add("size=" + value); break;
                case "tmpfs-mode": tmpfs.Add("mode=" + value); break;
                case "consistency" or "bind-propagation" or "volume-nocopy" or "volume-driver": break;
                default: throw new FormatException($"unexpected key '{key}' in '{text}'");
            }
        }
        if (target is null) throw new FormatException($"target is required in --mount {text}");
        return type switch
        {
            "bind" when source is { Length: > 0 } => ContainerMount.Bind(Path.GetFullPath(source), target, readOnly),
            "bind" => throw new FormatException($"source is required for a bind mount: {text}"),
            "volume" => ContainerMount.Volume(source is { Length: > 0 } ? source : null, target, readOnly),
            "tmpfs" => new ContainerMount(ContainerMountType.Tmpfs, null, target, readOnly, tmpfs.Count > 0 ? string.Join(',', tmpfs) : null),
            _ => throw new NotSupportedException($"--mount type={type}: bind, volume and tmpfs"),
        };
    }

    /// <summary><c>--tmpfs PATH[:OPTIONS]</c>.</summary>
    public static ContainerMount ParseTmpfs(string text)
    {
        int colon = text.IndexOf(':');
        return colon < 0 ? ContainerMount.Tmpfs(text) : ContainerMount.Tmpfs(text[..colon], text[(colon + 1)..]);
    }

    // ---- Volumes ----

    public static Command Volume() => new("volume", "Manage volumes (ext4 disks attached to containers; one running container each)")
    {
        VolumeCreate(), VolumeList(), VolumeInspect("inspect"), VolumeRemove(), VolumePrune(),
    };

    private static Command VolumeCreate()
    {
        var name = new Argument<string?>("VOLUME") { Arity = ArgumentArity.ZeroOrOne };
        var label = new Option<string[]>("--label") { Description = "Set a label (K=V)" };
        var driver = new Option<string?>("--driver", "-d") { Description = "Only local" };
        var command = new Command("create", "Create a volume") { name, label, driver };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            if (parse.GetValue(driver) is { } d && d != "local") throw new NotSupportedException($"--driver {d}: only local volumes");
            var volume = await engine.Volumes.CreateAsync(parse.GetValue(name), ParseLabels(parse.GetValue(label)), cancellationToken);
            Console.WriteLine(volume.Name);
            return 0;
        }, cancellationToken));
        return command;
    }

    private static Dictionary<string, string> ParseLabels(string[]? labels)
    {
        var result = new Dictionary<string, string>();
        foreach (string label in labels ?? [])
        {
            int eq = label.IndexOf('=');
            result[eq < 0 ? label : label[..eq]] = eq < 0 ? "" : label[(eq + 1)..];
        }
        return result;
    }

    private static Command VolumeList()
    {
        var quiet = new Option<bool>("--quiet", "-q") { Description = "Print only names" };
        var filter = new Option<string[]>("--filter", "-f") { Description = "dangling=true|false, name=, label=K[=V]" };
        var format = new Option<string?>("--format") { Description = "A Go template ({{.Name}}, {{.Driver}}, {{.Labels}}), or json" };
        var command = new Command("ls", "List volumes") { quiet, filter, format };
        command.Aliases.Add("list");
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            var filters = Filters.Parse(parse.GetValue(filter), "dangling", "name", "label", "driver");
            IEnumerable<VolumeInfo> volumes = engine.Volumes.List();
            if (filters.TryGet("dangling", out var dangling))
                volumes = volumes.Where(v => dangling.All(d => (engine.Volumes.GetUsers(v.Name).Count == 0) == d is "true" or "1"));
            if (filters.TryGet("name", out var names)) volumes = volumes.Where(v => names.Any(n => v.Name.Contains(n, StringComparison.Ordinal)));
            if (filters.TryGet("label", out var labels)) volumes = volumes.Where(v => labels.All(l => Filters.MatchesLabel(v.Labels, l)));
            var list = volumes.ToList();
            if (parse.GetValue(quiet))
            {
                foreach (var v in list) Console.WriteLine(v.Name);
                return Task.FromResult(0);
            }
            if (parse.GetValue(format) is { } template)
            {
                foreach (var v in list)
                {
                    var row = new JsonObject
                    {
                        ["Driver"] = "local",
                        ["Labels"] = string.Join(',', v.Labels.Select(l => $"{l.Key}={l.Value}")),
                        ["Links"] = engine.Volumes.GetUsers(v.Name).Count.ToString(CultureInfo.InvariantCulture),
                        ["Mountpoint"] = v.DiskPath,
                        ["Name"] = v.Name,
                        ["Scope"] = "local",
                        ["Size"] = v.Size is { } size ? Output.Size(size) : "N/A",
                    };
                    Console.WriteLine(template == "json" ? row.ToJsonString() : Output.Format(template, row));
                }
                return Task.FromResult(0);
            }
            Output.Table(Console.Out, ["DRIVER", "VOLUME NAME"], list.Select(v => (IReadOnlyList<string>)["local", v.Name]));
            return Task.FromResult(0);
        }, cancellationToken));
        return command;
    }

    public static Command VolumeInspect(string name)
    {
        var names = new Argument<string[]>("VOLUME") { Arity = ArgumentArity.OneOrMore };
        var format = new Option<string?>("--format", "-f") { Description = "A Go template ({{.Name}}, {{.Mountpoint}}, {{json .Labels}})" };
        var command = new Command(name, "Show volumes' details as JSON") { names, format };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            var found = new JsonArray();
            int status = 0;
            foreach (string item in parse.GetValue(names)!)
            {
                if (engine.Volumes.Find(item) is { } volume) found.Add(DockerShapes.VolumeInspect(volume));
                else
                {
                    Cli.Error($"No such volume: {item}");
                    status = 1;
                }
            }
            if (parse.GetValue(format) is { } template)
                foreach (var node in found) Console.WriteLine(Output.Format(template, node));
            else
                Console.WriteLine(Output.Json(found));
            return Task.FromResult(status);
        }, cancellationToken));
        return command;
    }

    private static Command VolumeRemove()
    {
        var names = new Argument<string[]>("VOLUME") { Arity = ArgumentArity.OneOrMore };
        var force = new Option<bool>("--force", "-f") { Description = "No error for a volume that is not there" };
        var command = new Command("rm", "Remove volumes (not one a container mounts)") { names, force };
        command.Aliases.Add("remove");
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            int status = 0;
            foreach (string name in parse.GetValue(names)!)
            {
                try
                {
                    await engine.Volumes.RemoveAsync(name, cancellationToken);
                    Console.WriteLine(name);
                }
                catch (VolumeNotFoundException) when (parse.GetValue(force)) { }
                catch (Exception e) when (e is VolumeNotFoundException or VolumeInUseException)
                {
                    Cli.Error(e.Message);
                    status = 1;
                }
            }
            return status;
        }, cancellationToken));
        return command;
    }

    private static Command VolumePrune()
    {
        var all = new Option<bool>("--all", "-a") { Description = "Remove all unused volumes, not just anonymous ones" };
        var force = new Option<bool>("--force", "-f") { Description = "Do not ask" };
        var filter = new Option<string[]>("--filter") { Description = "label=K[=V]" };
        var command = new Command("prune", "Remove unused volumes (anonymous ones, or all with -a)") { all, force, filter };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            var filters = Filters.Parse(parse.GetValue(filter), "label", "all");
            bool everything = parse.GetValue(all) || filters.TryGet("all", out var a) && a.Contains("true");
            if (!parse.GetValue(force) && !Cli.Confirm(everything ? "WARNING! This will remove all local volumes not used by at least one container." : "WARNING! This will remove anonymous local volumes not used by at least one container."))
                return 0;
            filters.TryGet("label", out var labels);
            var (removed, reclaimed) = await engine.Volumes.PruneAsync(everything, v => labels.All(l => Filters.MatchesLabel(v.Labels, l)), cancellationToken);
            if (removed.Count > 0)
            {
                Console.WriteLine("Deleted Volumes:");
                foreach (string name in removed) Console.WriteLine(name);
                Console.WriteLine();
            }
            Console.WriteLine($"Total reclaimed space: {Output.Size(reclaimed)}");
            return 0;
        }, cancellationToken));
        return command;
    }

    // ---- cp ----

    public static Command Cp()
    {
        var source = new Argument<string>("SRC") { Description = "CONTAINER:PATH, a host path, or - (a tar on stdin)" };
        var destination = new Argument<string>("DEST") { Description = "CONTAINER:PATH, a host path, or - (a tar on stdout)" };
        var archive = new Option<bool>("--archive", "-a") { Description = "Keep the files' owners (default: root in the container)" };
        var followLink = new Option<bool>("--follow-link", "-L") { Description = "Follow a symbolic link at SRC" };
        var quiet = new Option<bool>("--quiet", "-q") { Description = "No progress output" };
        var command = new Command("cp", "Copy files between a container and the host") { source, destination, archive, followLink, quiet };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            string src = parse.GetValue(source)!, dst = parse.GetValue(destination)!;
            var (srcContainer, srcPath) = SplitContainerPath(src);
            var (dstContainer, dstPath) = SplitContainerPath(dst);
            if (srcContainer is not null && dstContainer is not null) throw new NotSupportedException("copying between containers is not supported");
            if (srcContainer is null && dstContainer is null) throw new FormatException("must specify at least one container source");
            if (srcContainer is not null) await CopyFromContainerAsync(engine.Containers.Get(srcContainer), srcPath, dst, parse.GetValue(followLink), cancellationToken);
            else await CopyToContainerAsync(engine.Containers.Get(dstContainer!), src, dstPath, parse.GetValue(archive), parse.GetValue(followLink), cancellationToken);
            return 0;
        }, cancellationToken));
        return command;
    }

    // CONTAINER:PATH: a colon before any slash, and not a drive letter
    private static (string? Container, string Path) SplitContainerPath(string text)
    {
        if (text == "-" || text.StartsWith('/') || text.StartsWith('.')) return (null, text);
        int colon = text.IndexOf(':');
        if (colon <= 0) return (null, text);
        int slash = text.IndexOfAny(['/', '\\']);
        if (slash >= 0 && slash < colon) return (null, text);
        if (colon == 1 && text.Length > 2 && text[2] is '\\' or '/') return (null, text);
        string path = text[(colon + 1)..];
        return (text[..colon], path.Length == 0 ? "/" : path);
    }

    private static async Task CopyFromContainerAsync(Container container, string path, string destination, bool followLink, CancellationToken cancellationToken)
    {
        var stat = await container.StatPathAsync(path, cancellationToken);
        if (followLink && stat.LinkTarget is not null)
        {
            // Copy what the link points at, under the link's name (as docker cp -L does)
            string name = stat.Name;
            for (int hops = 0; stat.LinkTarget is { } link; hops++)
            {
                if (hops == 40) throw new IOException($"too many levels of symbolic links: {path}");
                path = link.StartsWith('/') ? link : $"{path[..(path.TrimEnd('/').LastIndexOf('/') + 1)]}{link}";
                stat = await container.StatPathAsync(path, cancellationToken);
            }
            stat = stat with { Name = name };
        }
        await using var tar = await container.CopyFromAsync(path, cancellationToken);
        if (destination == "-")
        {
            await using var stdout = Console.OpenStandardOutput();
            await tar.CopyToAsync(stdout, cancellationToken);
            return;
        }
        string target = Path.GetFullPath(destination);
        // Into an existing directory under the source's name; otherwise as the destination's name
        string directory, rename;
        if (Directory.Exists(target))
        {
            directory = target;
            rename = stat.Name;
        }
        else
        {
            if (destination.EndsWith('/') || destination.EndsWith('\\')) throw new IOException($"destination directory {destination} does not exist");
            directory = Path.GetDirectoryName(target)!;
            if (!Directory.Exists(directory)) throw new IOException($"destination directory {directory} does not exist");
            rename = Path.GetFileName(target);
        }
        await ExtractAsync(tar, directory, stat.Name == "/" ? null : rename, cancellationToken);
    }

    /// <summary>Extracts a tar into a host directory, its top element renamed (null: as it is).</summary>
    private static async Task ExtractAsync(Stream tar, string directory, string? rename, CancellationToken cancellationToken)
    {
        string root = Path.GetFullPath(directory);
        await using var reader = new TarReader(tar);
        while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
        {
            string name = entry.Name.Replace('\\', '/');
            while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            name = name.Trim('/');
            if (name.Length == 0 || name == ".") continue;
            string[] parts = name.Split('/');
            if (parts.Any(p => p is ".." or "")) throw new InvalidDataException($"unsafe path in the archive: {entry.Name}");
            if (rename is not null) parts[0] = rename;
            string path = Path.Combine([root, .. parts]);
            if (!Path.GetFullPath(path).StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException($"unsafe path in the archive: {entry.Name}");
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(path);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    if (File.Exists(path) || new FileInfo(path).LinkTarget is not null) File.Delete(path);
                    await using (var file = File.Create(path))
                        if (entry.DataStream is { } data) await data.CopyToAsync(file, cancellationToken);
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, entry.Mode & (UnixFileMode)0b111_111_111);
                    File.SetLastWriteTimeUtc(path, entry.ModificationTime.UtcDateTime);
                    break;
                case TarEntryType.SymbolicLink:
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    if (File.Exists(path) || new FileInfo(path).LinkTarget is not null) File.Delete(path);
                    File.CreateSymbolicLink(path, entry.LinkName);
                    break;
                case TarEntryType.HardLink:
                    string linked = Path.Combine([root, .. entry.LinkName.Trim('/').Split('/').Select((p, i) => i == 0 && rename is not null ? rename : p)]);
                    if (File.Exists(linked)) File.Copy(linked, path, overwrite: true);
                    break;
                // Devices and FIFOs are left out on the host, as docker cp does for a user that cannot make them
            }
        }
    }

    private static async Task CopyToContainerAsync(Container container, string source, string path, bool keepOwners, bool followLink, CancellationToken cancellationToken)
    {
        if (source == "-")
        {
            await using var stdin = Console.OpenStandardInput();
            await container.CopyToAsync(path, stdin, cancellationToken);
            return;
        }
        string host = Path.GetFullPath(source);
        if (followLink && new FileInfo(host).ResolveLinkTarget(returnFinalTarget: true) is { } resolved) host = resolved.FullName;
        bool isDirectory = Directory.Exists(host) && new DirectoryInfo(host).LinkTarget is null;
        if (!isDirectory && !File.Exists(host) && new FileInfo(host).LinkTarget is null) throw new FileNotFoundException($"no such file or directory: {source}");

        // Into an existing directory under the source's name; else as the destination's name, in its parent
        string directory, name;
        ContainerPathStat? target = null;
        try { target = await container.StatPathAsync(path, cancellationToken); }
        catch (ContainerPathNotFoundException) { }
        if (target is { IsDirectory: true })
        {
            directory = path;
            name = Path.GetFileName(host.TrimEnd(Path.DirectorySeparatorChar));
        }
        else
        {
            if (target is null && path.EndsWith('/')) throw new IOException($"destination directory {path} does not exist in the container");
            if (target is not null && isDirectory) throw new IOException($"cannot copy a directory over the file {path}");
            string trimmed = path.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            directory = slash <= 0 ? "/" : trimmed[..slash];
            name = trimmed[(slash + 1)..];
        }

        var pipe = new Pipe();
        var writing = Task.Run(async () =>
        {
            try
            {
                await using (var stream = pipe.Writer.AsStream())
                await using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
                    await WriteTreeAsync(writer, host, name, keepOwners, cancellationToken);
                await pipe.Writer.CompleteAsync();
            }
            catch (Exception e)
            {
                await pipe.Writer.CompleteAsync(e);
            }
        }, cancellationToken);
        await using (var tar = pipe.Reader.AsStream()) await container.CopyToAsync(directory, tar, cancellationToken);
        await writing;
    }

    private static async Task WriteTreeAsync(TarWriter writer, string path, string name, bool keepOwners, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        bool directory = info.LinkTarget is null && Directory.Exists(path);
        if (keepOwners)
        {
            // The host's own entry: owners, modes, times and links as they are
            await writer.WriteEntryAsync(path, directory ? name + "/" : name, cancellationToken);
        }
        else
        {
            await WriteEntryAsRootAsync(writer, info, path, name, cancellationToken);
        }
        if (directory)
            foreach (string child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
                await WriteTreeAsync(writer, child, name + "/" + Path.GetFileName(child), keepOwners, cancellationToken);
    }

    // An entry owned by root (docker cp without -a)
    private static async Task WriteEntryAsRootAsync(TarWriter writer, FileInfo info, string path, string name, CancellationToken cancellationToken)
    {
        PaxTarEntry entry;
        if (info.LinkTarget is { } link)
            entry = new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = link };
        else if (Directory.Exists(path))
            entry = new PaxTarEntry(TarEntryType.Directory, name + "/");
        else
            entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = File.OpenRead(path) };
        if (!OperatingSystem.IsWindows())
            entry.Mode = info.LinkTarget is not null ? (UnixFileMode)0b111_111_111 : File.GetUnixFileMode(path);
        else if (entry.EntryType == TarEntryType.Directory)
            entry.Mode = (UnixFileMode)0b111_101_101;
        entry.ModificationTime = info.LastWriteTimeUtc;
        await using (entry.DataStream) await writer.WriteEntryAsync(entry, cancellationToken);
    }
}

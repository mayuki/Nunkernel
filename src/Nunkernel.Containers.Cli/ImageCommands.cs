using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nunkernel.Containers.Images;

namespace Nunkernel.Containers.Cli;

/// <summary><c>pull</c>, <c>images</c>, <c>rmi</c>, <c>tag</c>, <c>image ...</c> and image inspection.</summary>
internal static class ImageCommands
{
    public static Command Pull(string name = "pull")
    {
        var image = ImageArgument();
        var quiet = new Option<bool>("--quiet", "-q") { Description = "Print only the image's reference when done" };
        var platform = new Option<string?>("--platform") { Description = "Only linux/arm64 runs (the guest is aarch64)" };
        var command = new Command(name, "Pull an image (its linux/arm64 variant) from a registry") { image, quiet, platform };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            CheckPlatform(parse.GetValue(platform));
            string text = parse.GetValue(image)!;
            var reference = ImageReference.Parse(text);
            bool isQuiet = parse.GetValue(quiet);
            if (!isQuiet && reference.Digest is null && reference.Tag == ImageReference.DefaultTag && !text.EndsWith(":" + ImageReference.DefaultTag, StringComparison.Ordinal))
                Console.WriteLine($"Using default tag: {ImageReference.DefaultTag}");
            var renderer = isQuiet ? null : new PullRenderer(Console.Out, interactive: !Console.IsOutputRedirected);
            var result = await engine.Images.PullAsync(reference, renderer, cancellationToken);
            if (renderer is not null)
            {
                renderer.Finish();
                Console.WriteLine($"Status: {(result.Updated ? "Downloaded newer image" : "Image is up to date")} for {reference.FamiliarString}");
            }
            Console.WriteLine(reference.ToString());
            return 0;
        }, cancellationToken));
        return command;
    }

    internal static void CheckPlatform(string? platform)
    {
        if (platform is not null && !ImagePlatform.IsSupported(platform))
            throw new NotSupportedException($"--platform {platform}: only {ImagePlatform.Name} runs (containers run aarch64 code only)");
    }

    internal static Argument<string> ImageArgument()
    {
        var argument = new Argument<string>("IMAGE") { Description = "The image, e.g. redis:7-alpine or ghcr.io/org/app:tag" };
        argument.Validators.Add(result =>
        {
            if (!ImageReference.TryParse(result.GetValueOrDefault<string>(), out _, out var error))
                result.AddError(error);
        });
        return argument;
    }

    public static Command List(string name = "images")
    {
        var repository = new Argument<string?>("REPOSITORY") { Arity = ArgumentArity.ZeroOrOne, Description = "Only this repository (and tag)" };
        var quiet = new Option<bool>("--quiet", "-q") { Description = "Print only image IDs" };
        var digests = new Option<bool>("--digests") { Description = "Show digests" };
        var noTrunc = new Option<bool>("--no-trunc") { Description = "Do not shorten IDs" };
        var all = new Option<bool>("--all", "-a") { Description = "Show all images (there are no intermediate ones: the same as without)" };
        var filter = new Option<string[]>("--filter", "-f") { Description = "dangling=true|false, reference=PATTERN, label=KEY[=VALUE]" };
        var format = new Option<string?>("--format") { Description = "A Go template per image ({{.Repository}}, {{.Tag}}, {{.ID}}, {{.Digest}}, {{.CreatedSince}}, {{.Size}}), or json" };
        var command = new Command(name, "List images") { repository, quiet, digests, noTrunc, all, filter, format };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            var filters = Filters.Parse(parse.GetValue(filter), "dangling", "reference", "label");
            string? only = parse.GetValue(repository);
            bool full = parse.GetValue(noTrunc);
            var rows = new List<ImageRow>();
            foreach (var image in engine.Images.List())
            {
                if (filters.TryGet("dangling", out var dangling) && dangling.Any(d => d is "true" or "1") != image.IsDangling) continue;
                if (filters.TryGet("label", out var labels))
                {
                    var imageLabels = engine.Images.GetConfig(image).Config?.Labels ?? new Dictionary<string, string>();
                    if (!labels.All(l => Filters.MatchesLabel(imageLabels, l))) continue;
                }
                foreach (var row in ImageRow.For(image, full))
                {
                    if (only is not null && !row.Matches(only)) continue;
                    if (filters.TryGet("reference", out var patterns) && !patterns.Any(p => row.MatchesPattern(p))) continue;
                    rows.Add(row);
                }
            }

            if (parse.GetValue(quiet))
            {
                foreach (string id in rows.Select(r => r.Id).Distinct()) Console.WriteLine(id);
                return Task.FromResult(0);
            }
            if (parse.GetValue(format) is { } template)
            {
                foreach (var row in rows)
                    Console.WriteLine(template == "json" ? row.ToJson().ToJsonString() : Output.Format(template, row.ToJson()));
                return Task.FromResult(0);
            }
            bool withDigests = parse.GetValue(digests);
            string[] header = withDigests
                ? ["REPOSITORY", "TAG", "DIGEST", "IMAGE ID", "CREATED", "SIZE"]
                : ["REPOSITORY", "TAG", "IMAGE ID", "CREATED", "SIZE"];
            Output.Table(Console.Out, header, rows.Select(r => withDigests
                ? (IReadOnlyList<string>)[r.Repository, r.Tag, r.Digest, r.Id, r.CreatedSince, r.Size]
                : [r.Repository, r.Tag, r.Id, r.CreatedSince, r.Size]));
            return Task.FromResult(0);
        }, cancellationToken));
        return command;
    }

    public static Command Remove(string name = "rmi")
    {
        var images = new Argument<string[]>("IMAGE") { Arity = ArgumentArity.OneOrMore };
        var force = new Option<bool>("--force", "-f") { Description = "Remove an image with several tags by its ID, or one a container uses" };
        var command = new Command(name, "Remove images (a tag of an image with others is untagged)") { images, force };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            int status = 0;
            foreach (string image in parse.GetValue(images)!)
            {
                try
                {
                    foreach (var result in await engine.Images.RemoveAsync(image, parse.GetValue(force), cancellationToken))
                        Console.WriteLine(result.Untagged is not null ? $"Untagged: {result.Untagged}" : $"Deleted: {result.Deleted}");
                }
                catch (Exception e) when (e is ImageNotFoundException or ImageConflictException)
                {
                    Cli.Error(e.Message);
                    status = 1;
                }
            }
            return status;
        }, cancellationToken));
        return command;
    }

    public static Command Tag(string name = "tag")
    {
        var source = new Argument<string>("SOURCE_IMAGE");
        var target = new Argument<string>("TARGET_IMAGE");
        var command = new Command(name, "Give an image another tag") { source, target };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            await engine.Images.TagAsync(parse.GetValue(source)!, parse.GetValue(target)!, cancellationToken);
            return 0;
        }, cancellationToken));
        return command;
    }

    public static Command Prune()
    {
        var all = new Option<bool>("--all", "-a") { Description = "Remove every image no container uses, not only those without tags" };
        var force = new Option<bool>("--force", "-f") { Description = "Do not ask" };
        var command = new Command("prune", "Remove images without tags (or, with -a, unused ones) and the blobs no image uses") { all, force };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            bool everything = parse.GetValue(all);
            if (!parse.GetValue(force) && !Cli.Confirm(everything
                ? "WARNING! This will remove all images without at least one container associated to them."
                : "WARNING! This will remove all dangling images."))
                return 0;
            var result = await engine.Images.PruneAsync(everything, cancellationToken);
            if (result.Deleted.Count > 0)
            {
                Console.WriteLine("Deleted Images:");
                foreach (var deleted in result.Deleted)
                    Console.WriteLine(deleted.Untagged is not null ? $"untagged: {deleted.Untagged}" : $"deleted: {deleted.Deleted}");
                Console.WriteLine();
            }
            Console.WriteLine($"Total reclaimed space: {Output.Size(result.SpaceReclaimed)}");
            return 0;
        }, cancellationToken));
        return command;
    }

    public static Command Inspect(string name = "inspect", bool anyType = false) => InspectCommand(name, anyType ? null : "image");

    /// <summary><c>inspect</c> (<paramref name="only"/> null: containers, images, networks, then volumes, as Docker looks), <c>image inspect</c>, <c>container inspect</c>.</summary>
    internal static Command InspectCommand(string name, string? only)
    {
        var names = new Argument<string[]>(only?.ToUpperInvariant() ?? "NAME") { Arity = ArgumentArity.OneOrMore };
        var format = new Option<string?>("--format", "-f") { Description = "A Go template ({{.Id}}, {{json .Config}}, {{index .Config.Labels \"key\"}})" };
        var type = new Option<string?>("--type") { Description = "container, image, network or volume" };
        var command = only is null
            ? new Command(name, "Show details of containers, images, networks and volumes as JSON") { names, format, type }
            : new Command(name, $"Show {only}s' details as JSON") { names, format };
        command.SetAction((parse, cancellationToken) => Cli.RunAsync(engine =>
        {
            string? kind = only ?? parse.GetValue(type);
            if (kind is not (null or "image" or "container" or "network" or "volume"))
                throw new NotSupportedException($"--type {kind}: container, image, network or volume");
            var found = new JsonArray();
            int status = 0;
            foreach (string item in parse.GetValue(names)!)
            {
                if (kind is null or "container" && engine.Containers.Find(item) is { } container)
                    found.Add(DockerShapes.ContainerInspect(container.Info, engine));
                else if (kind is null or "image" && engine.Images.Find(item) is { } image)
                    found.Add(DockerShapes.ImageInspect(image, engine.Images.GetConfig(image)));
                else if (kind is null or "network" && NetworkCommands.Find(engine, item) is { } network)
                    found.Add(network);
                else if (kind is null or "volume" && engine.Volumes.Find(item) is { } volume)
                    found.Add(DockerShapes.VolumeInspect(volume));
                else
                {
                    Cli.Error($"No such {kind ?? "object"}: {item}");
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

    /// <summary>A line of <c>nunc images</c>: an image under one of its tags (or <c>&lt;none&gt;</c>).</summary>
    private sealed record ImageRow(string Repository, string Tag, string Digest, string Id, string CreatedSince, string Size, string CreatedAt)
    {
        public static IEnumerable<ImageRow> For(ContainerImage image, bool full)
        {
            string id = full ? image.Id : image.ShortId;
            string created = Output.Ago(image.Created);
            string size = Output.Size(image.Size);
            string createdAt = image.Created?.ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "";
            var digests = image.RepoDigests.Select(d => ImageReference.Parse(d)).ToList();
            if (image.RepoTags.Count == 0)
            {
                if (digests.Count == 0) yield return new ImageRow("<none>", "<none>", "<none>", id, created, size, createdAt);
                foreach (var digest in digests) yield return new ImageRow(digest.FamiliarName, "<none>", digest.Digest!, id, created, size, createdAt);
                yield break;
            }
            foreach (var tag in image.RepoTags.Select(t => ImageReference.Parse(t)))
            {
                string digest = digests.FirstOrDefault(d => d.Name == tag.Name)?.Digest ?? "<none>";
                yield return new ImageRow(tag.FamiliarName, tag.Tag!, digest, id, created, size, createdAt);
            }
        }

        // nunc images redis, nunc images redis:7
        public bool Matches(string repository)
        {
            if (!ImageReference.TryParse(repository, out var reference)) return false;
            bool hasTag = repository.LastIndexOf(':') > repository.LastIndexOf('/');
            return reference.FamiliarName == Repository && (!hasTag || reference.Tag == Tag);
        }

        // reference=redis*, reference=*/app:1.*
        public bool MatchesPattern(string pattern)
        {
            string name = Tag == "<none>" ? Repository : $"{Repository}:{Tag}";
            return System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: false)
                || System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, Repository, ignoreCase: false);
        }

        public JsonObject ToJson() => new()
        {
            ["Containers"] = "N/A",
            ["CreatedAt"] = CreatedAt,
            ["CreatedSince"] = CreatedSince,
            ["Digest"] = Digest,
            ["ID"] = Id,
            ["Repository"] = Repository,
            ["SharedSize"] = "N/A",
            ["Size"] = Size,
            ["Tag"] = Tag,
            ["UniqueSize"] = "N/A",
            ["VirtualSize"] = Size,
        };
    }
}

/// <summary>
/// Shows a pull as Docker does: a line per layer (<c>4f4fb700ef54: Pull complete</c>); on a terminal the lines are
/// redrawn with progress bars as layers download.
/// </summary>
internal sealed class PullRenderer(TextWriter writer, bool interactive) : IProgress<PullProgress>
{
    private readonly Lock _lock = new();
    private readonly List<string> _order = [];
    private readonly Dictionary<string, string> _lines = [];
    private int _drawn;
    private long _lastDraw;

    public void Report(PullProgress value)
    {
        lock (_lock)
        {
            if (value.Kind == PullProgressKind.Status)
            {
                Draw(force: true);
                _order.Clear();
                _lines.Clear();
                _drawn = 0;
                writer.WriteLine(value.Message);
                return;
            }
            string id = value.Id!;
            if (!_lines.ContainsKey(id)) _order.Add(id);
            string line = value.Kind switch
            {
                PullProgressKind.Waiting => "Pulling fs layer",
                PullProgressKind.AlreadyExists => "Already exists",
                PullProgressKind.Downloading => $"Downloading {Bar(value.Current, value.Total)} {Output.Size(value.Current)}/{Output.Size(value.Total)}",
                PullProgressKind.Verifying => "Download complete",
                PullProgressKind.Extracting => $"Extracting {Bar(value.Current, value.Total)} {Output.Size(value.Current)}/{Output.Size(value.Total)}",
                PullProgressKind.Complete => "Pull complete",
                _ => value.Kind.ToString(),
            };
            _lines[id] = line;
            if (interactive) Draw(force: value.Kind is not (PullProgressKind.Downloading or PullProgressKind.Extracting));
            else if (value.Kind is not (PullProgressKind.Downloading or PullProgressKind.Extracting or PullProgressKind.Waiting)) writer.WriteLine($"{id}: {line}");
        }
    }

    /// <summary>Draws the last state of the layers (call when the pull is done).</summary>
    public void Finish()
    {
        lock (_lock) Draw(force: true);
    }

    private void Draw(bool force)
    {
        if (!interactive || _order.Count == 0) return;
        long now = Environment.TickCount64;
        if (!force && now - _lastDraw < 100) return;
        _lastDraw = now;
        if (_drawn > 0) writer.Write($"\x1b[{_drawn}A");
        foreach (string id in _order) writer.Write($"\x1b[2K{id}: {_lines[id]}\n");
        _drawn = _order.Count;
        writer.Flush();
    }

    private static string Bar(long current, long total)
    {
        const int Width = 50;
        int done = total <= 0 ? 0 : (int)Math.Min(Width, current * Width / total);
        return "[" + new string('=', Math.Max(0, done - 1)) + (done > 0 ? ">" : "") + new string(' ', Width - done) + "]";
    }
}

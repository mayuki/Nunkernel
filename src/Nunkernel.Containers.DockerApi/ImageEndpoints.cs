using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Nunkernel.Containers.Images;

namespace Nunkernel.Containers.DockerApi;

/// <summary><c>/images/...</c>: list, inspect, pull, tag, remove, prune.</summary>
internal static class ImageEndpoints
{
    public static void Map(Router router)
    {
        router.Map("GET", "/images/json", ListAsync);
        router.Map("POST", "/images/create", PullAsync);
        router.Map("POST", "/images/prune", PruneAsync);
        router.Map("GET", "/images/{name*}/json", InspectAsync);
        router.Map("POST", "/images/{name*}/tag", TagAsync);
        router.Map("GET", "/images/{name*}/history", HistoryAsync);
        router.Map("POST", "/images/{name*}/push", c => throw new NotSupportedException("pushing images is not supported yet"));
        router.Map("GET", "/images/{name*}/get", c => throw new NotSupportedException("saving images is not supported yet"));
        router.Map("POST", "/images/load", c => throw new NotSupportedException("loading images is not supported yet"));
        router.Map("POST", "/build", c => throw new NotSupportedException("building images is not supported yet"));
        router.Map("DELETE", "/images/{name*}", RemoveAsync);
    }

    private static Task ListAsync(ApiContext context)
    {
        var filters = context.Filters().Only("dangling", "label", "reference", "before", "since");
        bool manifests = context.QueryBool("manifests");
        var engine = context.Engine;
        var containers = engine.Containers.List(all: true);
        var result = new JsonArray();
        foreach (var image in engine.Images.List())
        {
            var config = engine.Images.GetConfig(image);
            if (filters.Has("dangling") && filters.Get("dangling").Any(d => (d is "true" or "1") != image.IsDangling)) continue;
            if (!filters.MatchesLabels(config.Config?.Labels ?? new Dictionary<string, string>())) continue;
            if (!filters.Accepts("reference", pattern => image.RepoTags.Any(t => MatchesReference(t, pattern)))) continue;
            var users = containers.Where(c => c.ImageId == image.Id).ToList();
            var summary = DockerShapes.ImageSummary(image, config, users.Count);
            // As Docker: with a reference filter, only the tags that match it
            if (filters.Has("reference"))
                summary["RepoTags"] = DockerShapes.Strings(image.RepoTags.Where(t => filters.Get("reference").Any(p => MatchesReference(t, p))).Select(DockerShapes.Familiar));
            if (manifests) summary["Manifests"] = new JsonArray(ManifestSummary(image, users));
            result.Add(summary);
        }
        return context.JsonAsync(result);
    }

    // The one platform's manifest an image of the store has (API 1.47 and later, manifests=1): what docker images shows as its sizes
    private static JsonObject ManifestSummary(ContainerImage image, IReadOnlyList<ContainerInfo> users)
    {
        var platform = new JsonObject { ["architecture"] = image.Architecture, ["os"] = image.Os };
        if (image.Variant is { Length: > 0 } variant) platform["variant"] = variant;
        return new JsonObject
        {
            ["ID"] = image.ManifestDigest,
            ["Descriptor"] = new JsonObject
            {
                ["mediaType"] = "application/vnd.oci.image.manifest.v1+json",
                ["digest"] = image.ManifestDigest,
                ["size"] = 0,
                ["platform"] = platform.DeepClone(),
            },
            ["Available"] = true,
            ["Size"] = new JsonObject { ["Total"] = image.ContentSize + image.Size, ["Content"] = image.ContentSize },
            ["Kind"] = "image",
            ["ImageData"] = new JsonObject
            {
                ["Platform"] = platform,
                ["Containers"] = DockerShapes.Strings(users.Select(c => c.Id)),
                ["Size"] = new JsonObject { ["Unpacked"] = image.Size },
            },
            ["AttestationData"] = null,
        };
    }

    // reference=redis, reference=redis:7*, reference=docker.io/library/redis:*
    private static bool MatchesReference(string tag, string pattern)
    {
        string familiar = DockerShapes.Familiar(tag);
        string withoutTag = familiar.Contains(':') ? familiar[..familiar.LastIndexOf(':')] : familiar;
        var regex = new System.Text.RegularExpressions.Regex("^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$");
        return regex.IsMatch(familiar) || regex.IsMatch(withoutTag) || regex.IsMatch(tag);
    }

    private static Task InspectAsync(ApiContext context)
    {
        string name = context.Route("name");
        if (context.Engine.Images.Find(name) is not { } image)
        {
            // Testcontainers' Ryuk is served by the daemon: its image is there without a pull
            if (ReaperRegistry.IsReaperImage(name)) return context.JsonAsync(ReaperRegistry.ImageInspect(name));
            throw new ImageNotFoundException(name);
        }
        return context.JsonAsync(DockerShapes.ImageInspect(image, context.Engine.Images.GetConfig(image)));
    }

    private static Task HistoryAsync(ApiContext context)
    {
        var image = context.Engine.Images.Get(context.Route("name"));
        var config = context.Engine.Images.GetConfig(image);
        var result = new JsonArray();
        foreach (var entry in (config.History ?? []).AsEnumerable().Reverse())
            result.Add(new JsonObject
            {
                ["Id"] = "<missing>",
                ["Created"] = entry.CreatedTime?.ToUnixTimeSeconds() ?? 0,
                ["CreatedBy"] = entry.CreatedBy ?? "",
                ["Tags"] = null,
                ["Size"] = 0,
                ["Comment"] = entry.Comment ?? "",
            });
        if (result.Count > 0) result[0]!["Id"] = image.Id;
        return context.JsonAsync(result);
    }

    private static async Task PullAsync(ApiContext context)
    {
        if (context.Query("fromSrc") is { Length: > 0 }) throw new NotSupportedException("importing images is not supported");
        string from = context.Query("fromImage") is { Length: > 0 } f ? f : throw new FormatException("fromImage is required");
        string? tag = context.Query("tag");
        string reference = string.IsNullOrEmpty(tag) ? from
            : tag.StartsWith("sha256:", StringComparison.Ordinal) ? $"{from}@{tag}"
            : $"{from}:{tag}";
        var parsed = ImageReference.Parse(reference);
        if (context.Query("platform") is { Length: > 0 } platform && !IsGuestPlatform(platform))
            throw new DockerApiException(400, $"only linux/arm64 images run here (asked for {platform})");
        var credential = context.RegistryAuth();
        if (ReaperRegistry.IsReaperImage(reference) && context.Engine.Images.Find(reference) is null)
        {
            var served = await context.Response.StartStreamAsync(200, "application/json");
            await served.WriteAsync(Encoding.UTF8.GetBytes(new JsonObject { ["status"] = $"Status: Image is up to date for {parsed.FamiliarString} (the daemon serves Ryuk itself)" }.ToJsonString(Json.Output) + "\r\n"), context.Aborted);
            return;
        }

        // Progress goes out as Docker's JSON messages, once the first one is ready (a pull that fails before any is an
        // error status); errors after that go in the stream, as Docker sends them
        var messages = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions { SingleReader = true });
        var progress = new PullMessages(messages.Writer);
        var pull = context.Engine.Images.PullAsync(parsed, credential, progress, context.Aborted);
        _ = pull.ContinueWith(_ => messages.Writer.TryComplete(), TaskScheduler.Default);

        Stream? output = null;
        await foreach (var message in messages.Reader.ReadAllAsync(CancellationToken.None))
        {
            output ??= await context.Response.StartStreamAsync(200, "application/json");
            await output.WriteAsync(Encoding.UTF8.GetBytes(message.ToJsonString(Json.Output) + "\r\n"), context.Aborted);
        }
        PullResult result;
        try
        {
            result = await pull;
        }
        catch (Exception e) when (output is not null && e is not OperationCanceledException)
        {
            string message = DockerApiServer.Describe(e).Message;
            await output.WriteAsync(Encoding.UTF8.GetBytes(new JsonObject { ["errorDetail"] = new JsonObject { ["message"] = message }, ["error"] = message }.ToJsonString(Json.Output) + "\r\n"));
            return;
        }
        output ??= await context.Response.StartStreamAsync(200, "application/json");
        string name = parsed.FamiliarString;
        string status = result.Updated ? $"Status: Downloaded newer image for {name}" : $"Status: Image is up to date for {name}";
        await output.WriteAsync(Encoding.UTF8.GetBytes(new JsonObject { ["status"] = status }.ToJsonString(Json.Output) + "\r\n"), context.Aborted);
        context.State.Events.Publish("image", "pull", name, new Dictionary<string, string> { ["name"] = name });
    }

    internal static bool IsGuestPlatform(string platform)
        => platform.ToLowerInvariant() is "linux/arm64" or "linux/arm64/v8" or "linux/aarch64" or "arm64" or "linux";

    /// <summary>The engine's pull progress as Docker's messages (downloads at most a few times a second per layer).</summary>
    private sealed class PullMessages(ChannelWriter<JsonObject> writer) : IProgress<PullProgress>
    {
        private readonly Dictionary<string, long> _lastDownload = [];

        public void Report(PullProgress value)
        {
            JsonObject message;
            switch (value.Kind)
            {
                case PullProgressKind.Status:
                    string text = value.Message ?? "";
                    int pulling = text.IndexOf(": Pulling from ", StringComparison.Ordinal);
                    message = pulling > 0
                        ? new JsonObject { ["status"] = text[(pulling + 2)..], ["id"] = text[..pulling] }
                        : new JsonObject { ["status"] = text };
                    break;
                case PullProgressKind.Downloading or PullProgressKind.Extracting:
                    long now = Environment.TickCount64;
                    lock (_lastDownload)
                    {
                        if (value.Current < value.Total && _lastDownload.TryGetValue(value.Id ?? "", out long last) && now - last < 200) return;
                        _lastDownload[value.Id ?? ""] = now;
                    }
                    message = Layer(value.Kind == PullProgressKind.Downloading ? "Downloading" : "Extracting", value.Id);
                    message["progressDetail"] = new JsonObject { ["current"] = value.Current, ["total"] = value.Total };
                    message["progress"] = $"{value.Current}/{value.Total}";
                    break;
                default:
                    message = Layer(value.Kind switch
                    {
                        PullProgressKind.Waiting => "Pulling fs layer",
                        PullProgressKind.AlreadyExists => "Already exists",
                        PullProgressKind.Verifying => "Verifying Checksum",
                        PullProgressKind.Complete => "Pull complete",
                        _ => value.Kind.ToString(),
                    }, value.Id);
                    break;
            }
            writer.TryWrite(message);
        }

        private static JsonObject Layer(string status, string? id) => new() { ["status"] = status, ["progressDetail"] = new JsonObject(), ["id"] = id };
    }

    private static async Task TagAsync(ApiContext context)
    {
        string repo = context.Query("repo") is { Length: > 0 } r ? r : throw new FormatException("repo is required");
        string target = context.Query("tag") is { Length: > 0 } tag ? $"{repo}:{tag}" : repo;
        var image = context.Engine.Images.Get(context.Route("name"));
        await context.Engine.Images.TagAsync(image.Id, target, context.Aborted);
        context.State.Events.Publish("image", "tag", image.Id, new Dictionary<string, string> { ["name"] = DockerShapes.Familiar(target) });
        await context.NoContentAsync(201);
    }

    private static async Task RemoveAsync(ApiContext context)
    {
        string name = context.Route("name");
        var results = await context.Engine.Images.RemoveAsync(name, context.QueryBool("force"), context.Aborted);
        var array = new JsonArray();
        foreach (var result in results)
        {
            if (result.Untagged is { } untagged)
            {
                array.Add(new JsonObject { ["Untagged"] = DockerShapes.Familiar(untagged) });
                context.State.Events.Publish("image", "untag", untagged, new Dictionary<string, string> { ["name"] = DockerShapes.Familiar(untagged) });
            }
            if (result.Deleted is { } deleted)
            {
                array.Add(new JsonObject { ["Deleted"] = deleted });
                context.State.Events.Publish("image", "delete", deleted, new Dictionary<string, string> { ["name"] = deleted });
            }
        }
        await context.JsonAsync(array);
    }

    private static async Task PruneAsync(ApiContext context)
    {
        var filters = context.Filters().Only("dangling", "label", "until");
        bool all = filters.Get("dangling").Any(d => d is "false" or "0");
        var result = await context.Engine.Images.PruneAsync(all, context.Aborted);
        var deleted = new JsonArray();
        foreach (var item in result.Deleted)
        {
            if (item.Untagged is { } untagged) deleted.Add(new JsonObject { ["Untagged"] = DockerShapes.Familiar(untagged) });
            if (item.Deleted is { } id) deleted.Add(new JsonObject { ["Deleted"] = id });
        }
        await context.JsonAsync(new JsonObject { ["ImagesDeleted"] = deleted.Count > 0 ? deleted : null, ["SpaceReclaimed"] = result.SpaceReclaimed });
    }
}

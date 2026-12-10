using System.Text.Json.Nodes;
using Nunkernel.Containers.Images;
using Nunkernel.Containers.Registry;

namespace Nunkernel.Containers.Cli;

/// <summary>What the commands share: opening the engine, errors, questions.</summary>
internal static class Cli
{
    /// <summary>Runs a command against the engine, turning the errors a user can act on into a message and exit code 1.</summary>
    public static async Task<int> RunAsync(Func<ContainerEngine, Task<int>> action, CancellationToken cancellationToken)
    {
        try
        {
            await using var engine = await ContainerEngine.OpenAsync(cancellationToken: cancellationToken);
            return await action(engine);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception e) when (e is ImageNotFoundException or ImageConflictException or ImagePlatformException or RegistryException
            or FormatException or NotSupportedException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Error(e.Message);
            return 1;
        }
        catch (HttpRequestException e)
        {
            Error($"cannot reach the registry: {e.Message}");
            return 1;
        }
    }

    public static void Error(string message) => Console.Error.WriteLine($"Error: {message}");

    /// <summary>Asks a yes/no question on the terminal (no answer is no).</summary>
    public static bool Confirm(string warning)
    {
        Console.Write($"{warning}\nAre you sure you want to continue? [y/N] ");
        string? answer = Console.ReadLine();
        return answer?.Trim().ToLowerInvariant() is "y" or "yes";
    }
}

/// <summary>Docker's <c>--filter KEY=VALUE</c>s.</summary>
internal sealed class Filters
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);

    public static Filters Parse(string[]? filters, params string[] known)
    {
        var result = new Filters();
        foreach (string filter in filters ?? [])
        {
            int eq = filter.IndexOf('=');
            if (eq <= 0) throw new FormatException($"bad format of filter (expected name=value): {filter}");
            string key = filter[..eq];
            if (!known.Contains(key)) throw new FormatException($"invalid filter '{key}'");
            if (!result._values.TryGetValue(key, out var list)) result._values[key] = list = [];
            list.Add(filter[(eq + 1)..]);
        }
        return result;
    }

    public bool TryGet(string key, out IReadOnlyList<string> values)
    {
        bool found = _values.TryGetValue(key, out var list);
        values = list ?? [];
        return found;
    }

    /// <summary>Whether labels match a <c>label=</c> filter: <c>KEY</c> (present) or <c>KEY=VALUE</c>.</summary>
    public static bool MatchesLabel(IReadOnlyDictionary<string, string> labels, string filter)
    {
        int eq = filter.IndexOf('=');
        return eq < 0 ? labels.ContainsKey(filter) : labels.TryGetValue(filter[..eq], out var value) && value == filter[(eq + 1)..];
    }
}

/// <summary>The shapes of Docker's JSON (what <c>docker inspect</c> prints), made from the engine's objects.</summary>
internal static class DockerShapes
{
    public static JsonObject ImageInspect(ContainerImage image, ImageConfigFile config)
    {
        var result = new JsonObject
        {
            ["Id"] = image.Id,
            ["RepoTags"] = new JsonArray([.. image.RepoTags.Select(t => (JsonNode)Familiar(t))]),
            ["RepoDigests"] = new JsonArray([.. image.RepoDigests.Select(d => (JsonNode)Familiar(d))]),
            ["Parent"] = "",
            ["Comment"] = config.History?.LastOrDefault()?.Comment ?? "",
            ["Created"] = config.Created ?? "",
            ["DockerVersion"] = "",
            ["Author"] = config.Author ?? "",
            ["Config"] = config.Config is null ? null : JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(config.Config, CliJson.Default.ContainerConfig)),
            ["Architecture"] = config.Architecture,
        };
        if (config.Variant is { Length: > 0 } variant) result["Variant"] = variant;
        result["Os"] = config.Os;
        result["Size"] = image.Size;
        result["GraphDriver"] = new JsonObject { ["Data"] = null, ["Name"] = "nunkernel" };
        result["RootFS"] = new JsonObject
        {
            ["Type"] = "layers",
            ["Layers"] = new JsonArray([.. image.Layers.Select(l => (JsonNode)l.DiffId)]),
        };
        result["Metadata"] = new JsonObject
        {
            ["LastTagTime"] = (image.LastTagTime ?? DateTimeOffset.MinValue).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"),
        };
        return result;
    }

    private static string Familiar(string reference)
        => ImageReference.TryParse(reference, out var parsed) ? parsed.FamiliarString : reference;
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
[System.Text.Json.Serialization.JsonSerializable(typeof(ContainerConfig))]
internal sealed partial class CliJson : System.Text.Json.Serialization.JsonSerializerContext;

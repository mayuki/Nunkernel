using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nunkernel.Containers.Cli;

/// <summary>Docker's ways of writing things: sizes, durations, tables, JSON, <c>--format</c> templates.</summary>
internal static partial class Output
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, IndentSize = 4 };

    /// <summary>A size in decimal units with three significant digits (<c>41.4MB</c>), as Docker shows image sizes.</summary>
    public static string Size(double bytes)
    {
        string[] units = ["B", "kB", "MB", "GB", "TB", "PB"];
        int unit = 0;
        // 999.5 and up shows as 1000 with three digits: the next unit
        while (unit < units.Length - 1 && bytes >= 999.5)
        {
            bytes /= 1000;
            unit++;
        }
        return bytes.ToString("G3", CultureInfo.InvariantCulture) + units[unit];
    }

    /// <summary>How long ago, as Docker says it (<c>About an hour</c>, <c>3 weeks</c>).</summary>
    public static string Duration(TimeSpan span)
    {
        double seconds = span.TotalSeconds;
        int minutes = (int)span.TotalMinutes;
        int hours = (int)(span.TotalHours + 0.5);
        return seconds switch
        {
            < 1 => "Less than a second",
            < 2 => "1 second",
            < 60 => $"{(int)seconds} seconds",
            _ when minutes == 1 => "About a minute",
            _ when minutes < 60 => $"{minutes} minutes",
            _ when hours == 1 => "About an hour",
            _ when hours < 48 => $"{hours} hours",
            _ when hours < 24 * 7 * 2 => $"{hours / 24} days",
            _ when hours < 24 * 30 * 2 => $"{hours / 24 / 7} weeks",
            _ when hours < 24 * 365 * 2 => $"{hours / 24 / 30} months",
            _ => $"{hours / 24 / 365} years",
        };
    }

    public static string Ago(DateTimeOffset? time) => time is { } t ? Duration(DateTimeOffset.UtcNow - t) + " ago" : "N/A";

    /// <summary>Writes rows in columns three spaces apart, as Docker's tables are.</summary>
    public static void Table(TextWriter writer, IReadOnlyList<string> header, IEnumerable<IReadOnlyList<string>> rows)
    {
        var all = rows.Prepend(header).ToList();
        int[] widths = new int[header.Count];
        foreach (var row in all)
            for (int i = 0; i < row.Count; i++) widths[i] = Math.Max(widths[i], row[i].Length);
        var line = new StringBuilder();
        foreach (var row in all)
        {
            line.Clear();
            for (int i = 0; i < row.Count; i++)
            {
                line.Append(row[i]);
                if (i < row.Count - 1) line.Append(' ', widths[i] - row[i].Length + 3);
            }
            writer.WriteLine(line.ToString().TrimEnd());
        }
    }

    /// <summary>JSON indented by four spaces, as <c>docker inspect</c> writes it.</summary>
    public static string Json(JsonNode? node) => node?.ToJsonString(Indented) ?? "null";

    /// <summary>
    /// A Go template of the kind <c>--format</c> takes, for the common cases: <c>{{.Field.Field}}</c>,
    /// <c>{{json .Field}}</c> and <c>{{index .Map "key"}}</c>; anything else is refused.
    /// </summary>
    public static string Format(string template, JsonNode? value)
    {
        template = template.Replace("\\n", "\n").Replace("\\t", "\t");
        return TemplateAction().Replace(template, match =>
        {
            string action = match.Groups[1].Value.Trim();
            bool json = false;
            if (action.StartsWith("json ", StringComparison.Ordinal)) { json = true; action = action[5..].Trim(); }
            JsonNode? node;
            var index = IndexAction().Match(action);
            if (index.Success) node = Navigate(value, index.Groups[1].Value)?[index.Groups[2].Value];
            else if (action == ".") node = value;
            else if (action.StartsWith('.')) node = Navigate(value, action);
            else throw new FormatException($"unsupported template action: {{{{{match.Groups[1].Value}}}}}");
            return json ? node?.ToJsonString() ?? "null" : GoString(node);
        });
    }

    private static JsonNode? Navigate(JsonNode? node, string path)
    {
        foreach (string part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
            node = node is JsonObject obj ? obj[part] : null;
        return node;
    }

    // How Go's text/template prints a value
    private static string GoString(JsonNode? node) => node switch
    {
        null => "<no value>",
        JsonArray array => "[" + string.Join(" ", array.Select(GoString)) + "]",
        JsonObject obj => "map[" + string.Join(" ", obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}:{GoString(p.Value)}")) + "]",
        JsonValue v when v.TryGetValue(out string? s) => s,
        _ => node.ToJsonString(),
    };

    [GeneratedRegex(@"\{\{(.*?)\}\}")]
    private static partial Regex TemplateAction();

    [GeneratedRegex("""^index\s+(\S+)\s+"([^"]*)"$""")]
    private static partial Regex IndexAction();
}

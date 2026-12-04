using System.Text.Json;
using System.Text.Json.Nodes;
using Nunkernel.Runtime.Wasm;

// Inspects the imports, exports, memories, tables and instructions of a Wasm module and prints them as JSON.
// Usage: Nunkernel.Tools.Inspect <module.wasm> [--top N]
if (args.Length < 1)
{
    Console.Error.WriteLine("usage: Nunkernel.Tools.Inspect <module.wasm> [--top N]");
    return 2;
}

int top = 20;
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--top" && i + 1 < args.Length) top = int.Parse(args[++i]);
}

var bytes = File.ReadAllBytes(args[0]);
var module = WasmModule.Parse(bytes);

var root = new JsonObject
{
    ["file"] = Path.GetFileName(args[0]),
    ["size"] = bytes.Length,
    ["sha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
    ["targetFeatures"] = new JsonArray([.. module.GetTargetFeatures().Select(f => (JsonNode)f)]),
    ["types"] = module.Types.Count,
    ["functions"] = new JsonObject
    {
        ["imported"] = module.ImportedFunctionCount,
        ["defined"] = module.FunctionTypeIndices.Count,
    },
};

var imports = new JsonArray();
foreach (var imp in module.Imports)
{
    var o = new JsonObject { ["module"] = imp.Module, ["name"] = imp.Name, ["kind"] = imp.Kind.ToString() };
    switch (imp.Kind)
    {
        case ExternalKind.Function: o["type"] = module.Types[imp.TypeIndex].ToString(); break;
        case ExternalKind.Memory: o["limits"] = LimitsJson(imp.Memory!.Limits); break;
        case ExternalKind.Table: o["elementType"] = imp.Table!.ElementType.ToShortName(); o["limits"] = LimitsJson(imp.Table.Limits); break;
        case ExternalKind.Global: o["type"] = imp.Global!.Type.ToShortName(); o["mutable"] = imp.Global.Mutable; break;
    }
    imports.Add(o);
}
root["imports"] = imports;

var exports = new JsonArray();
foreach (var exp in module.Exports)
{
    var o = new JsonObject { ["name"] = exp.Name, ["kind"] = exp.Kind.ToString(), ["index"] = exp.Index };
    switch (exp.Kind)
    {
        case ExternalKind.Function: o["type"] = module.GetFunctionType(exp.Index).ToString(); break;
        case ExternalKind.Global:
            {
                var gt = module.GetGlobalType(exp.Index);
                o["type"] = gt.Type.ToShortName();
                o["mutable"] = gt.Mutable;
                if (exp.Index >= module.ImportedGlobalCount) o["init"] = module.Globals[exp.Index - module.ImportedGlobalCount].Init.ToString();
                break;
            }
    }
    exports.Add(o);
}
root["exports"] = exports;
root["memories"] = new JsonArray([.. module.Memories.Select(m => (JsonNode)LimitsJson(m.Limits))]);
root["tables"] = new JsonArray([.. module.Tables.Select(t => (JsonNode)new JsonObject { ["elementType"] = t.ElementType.ToShortName(), ["limits"] = LimitsJson(t.Limits) })]);
root["globals"] = new JsonArray([.. module.Globals.Select((g, i) => (JsonNode)new JsonObject
{
    ["index"] = module.ImportedGlobalCount + i,
    ["name"] = module.GlobalNames.GetValueOrDefault(module.ImportedGlobalCount + i),
    ["type"] = g.Type.Type.ToShortName(),
    ["mutable"] = g.Type.Mutable,
    ["init"] = g.Init.ToString(),
})]);
root["start"] = module.StartFunction is { } s ? $"{s} ({module.GetFunctionName(s)})" : null;
root["elements"] = new JsonArray([.. module.Elements.Select(e => (JsonNode)new JsonObject
{
    ["mode"] = e.Mode.ToString(),
    ["table"] = e.TableIndex,
    ["offset"] = e.Mode == SegmentMode.Active ? e.Offset.ToString() : null,
    ["count"] = e.Items.Length,
})]);
root["data"] = new JsonObject
{
    ["count"] = module.Data.Count,
    ["active"] = module.Data.Count(d => d.Mode == SegmentMode.Active),
    ["passive"] = module.Data.Count(d => d.Mode == SegmentMode.Passive),
    ["bytes"] = module.Data.Sum(d => (long)d.Data.Length),
};
root["customSections"] = new JsonArray([.. module.CustomSections.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["size"] = c.Data.Length })]);

// Instruction statistics
var histogram = new Dictionary<ushort, long>();
var sizes = new List<(int Index, int Size, int Locals, int MaxDepth)>();
int multiResultTypes = module.Types.Count(t => t.Results.Length > 1);
long blockTypesWithIndex = 0;
var errors = new JsonArray();
for (int f = 0; f < module.Bodies.Count; f++)
{
    var body = module.Bodies[f];
    var reader = new InstructionReader(body.Code.Span);
    int depth = 0, maxDepth = 0;
    try
    {
        while (reader.Read(out var ins))
        {
            histogram[ins.Opcode] = histogram.GetValueOrDefault(ins.Opcode) + 1;
            if (ins.Opcode is 0x02 or 0x03 or 0x04)
            {
                depth++;
                maxDepth = Math.Max(maxDepth, depth);
                if (ins.BlockType >= 0) blockTypesWithIndex++;
            }
            else if (ins.Opcode == 0x0B) depth--;
        }
    }
    catch (WasmFormatException ex)
    {
        errors.Add($"{module.GetFunctionName(module.ImportedFunctionCount + f)}: {ex.Message}");
    }
    sizes.Add((module.ImportedFunctionCount + f, body.Code.Length, body.Locals.Length, maxDepth));
}

root["code"] = new JsonObject
{
    ["totalBytes"] = sizes.Sum(s => (long)s.Size),
    ["multiResultTypes"] = multiResultTypes,
    ["blockTypesWithTypeIndex"] = blockTypesWithIndex,
    ["maxLocals"] = sizes.Max(s => s.Locals),
    ["maxBlockDepth"] = sizes.Max(s => s.MaxDepth),
    ["decodeErrors"] = errors,
    ["largestFunctions"] = new JsonArray([.. sizes.OrderByDescending(s => s.Size).Take(top).Select(s => (JsonNode)new JsonObject
    {
        ["name"] = module.GetFunctionName(s.Index),
        ["index"] = s.Index,
        ["bytes"] = s.Size,
        ["locals"] = s.Locals,
        ["maxBlockDepth"] = s.MaxDepth,
    })]),
    ["opcodes"] = new JsonObject([.. histogram.OrderBy(kv => kv.Key).Select(kv => KeyValuePair.Create(OpcodeInfo.GetName(kv.Key), (JsonNode?)kv.Value))]),
};

Console.WriteLine(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
return 0;

static JsonObject LimitsJson(Limits l) => new()
{
    ["min"] = l.Min,
    ["max"] = l.Max,
    ["shared"] = l.Shared,
    ["is64"] = l.Is64,
};

using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Nunkernel.Test;

/// <summary>
/// Reads which methods of other assemblies the native code of a ReadyToRun image calls. Such a call goes through an
/// import cell of the image, whose signature names the method (ReadyToRun format: the header's "import sections",
/// each with a table of signatures, a method entry by member reference among them).
/// </summary>
internal static class ReadyToRunImports
{
    private const uint HeaderSignature = 0x00525452; // "RTR\0"
    private const int ImportSections = 101;          // READYTORUN_SECTION_IMPORT_SECTIONS
    private const int ImportSectionSize = 20;        // READYTORUN_IMPORT_SECTION
    private const byte MethodEntryRefToken = 0x15;   // READYTORUN_FIXUP_MethodEntry_RefToken

    /// <summary>The methods (declaring type's full name, method name) that the image's code calls by entry point.</summary>
    public static IReadOnlySet<(string Type, string Method)> CalledMethods(string imagePath)
    {
        using var pe = new PEReader(File.OpenRead(imagePath));
        var metadata = pe.GetMetadataReader();
        var directory = pe.PEHeaders.CorHeader?.ManagedNativeHeaderDirectory ?? default;
        if (directory.Size == 0) throw new InvalidDataException($"{imagePath} has no native code");
        var header = pe.GetSectionData(directory.RelativeVirtualAddress).GetReader();
        if (header.ReadUInt32() != HeaderSignature) throw new InvalidDataException($"{imagePath} is not a ReadyToRun image");
        header.Offset += 8; // version and flags
        int sections = header.ReadInt32();

        var called = new HashSet<(string, string)>();
        for (int i = 0; i < sections; i++)
        {
            int type = header.ReadInt32(), rva = header.ReadInt32(), size = header.ReadInt32();
            if (type != ImportSections) continue;
            var imports = pe.GetSectionData(rva).GetReader(0, size);
            while (imports.RemainingBytes >= ImportSectionSize)
            {
                imports.Offset += 4; // the cells
                int cellsSize = imports.ReadInt32();
                imports.Offset += 3; // flags and type
                int entrySize = imports.ReadByte();
                int signaturesRva = imports.ReadInt32();
                imports.Offset += 4; // auxiliary data
                if (signaturesRva == 0 || entrySize == 0) continue;

                var signatures = pe.GetSectionData(signaturesRva).GetReader(0, cellsSize / entrySize * 4);
                while (signatures.RemainingBytes >= 4)
                {
                    var signature = pe.GetSectionData(signatures.ReadInt32()).GetReader();
                    if (signature.ReadByte() != MethodEntryRefToken) continue;
                    var member = metadata.GetMemberReference(MetadataTokens.MemberReferenceHandle(signature.ReadCompressedInteger()));
                    if (member.Parent.Kind != HandleKind.TypeReference) continue;
                    var owner = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
                    called.Add(($"{metadata.GetString(owner.Namespace)}.{metadata.GetString(owner.Name)}", metadata.GetString(member.Name)));
                }
            }
        }
        return called;
    }
}

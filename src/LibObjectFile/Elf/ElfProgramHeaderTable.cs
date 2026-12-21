// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using LibObjectFile.Diagnostics;

namespace LibObjectFile.Elf;

/// <summary>
/// The program header table.
/// </summary>
public sealed partial class ElfProgramHeaderTable : ElfContentData
{
    private bool _is32;

    public ElfProgramHeaderTable()
    {
    }

    public uint AdditionalEntrySize { get; set; }

    public override unsafe void Read(ElfReader reader)
    {
        var layout = reader.File.Layout;
        var entrySize = _is32 ? sizeof(ElfNative.Elf32_Phdr) : sizeof(ElfNative.Elf64_Phdr);
        if (layout.SizeOfProgramHeaderEntry < entrySize || layout.ProgramHeaderCount == 0)
        {
            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidProgramHeaderSize,
                $"Invalid program header table: {layout.ProgramHeaderCount} entries of {layout.SizeOfProgramHeaderEntry} bytes, expected at least {entrySize} bytes each.");
            return;
        }
        if (!reader.TryValidateRange(Position, (ulong)layout.ProgramHeaderCount * layout.SizeOfProgramHeaderEntry,
            DiagnosticId.ELF_ERR_InvalidProgramHeaderStreamOffset)) return;

        reader.Position = Position;
        AdditionalEntrySize = (uint)(layout.SizeOfProgramHeaderEntry - entrySize);
        if (_is32)
        {
            Read32(reader);
        }
        else
        {
            Read64(reader);
        }

        foreach (var segment in reader.File.Segments)
        {
            if (segment.Type == ElfSegmentTypeCore.Null) continue;
            if (!reader.TryValidateRange(segment.Position, segment.Size, DiagnosticId.ELF_ERR_InvalidSegmentRange)) continue;
            if (segment.SizeInMemory > ulong.MaxValue - segment.VirtualAddress ||
                (_is32 && segment.VirtualAddress + segment.SizeInMemory > 1UL << 32) ||
                (segment.Type == ElfSegmentTypeCore.Load && segment.Size > segment.SizeInMemory))
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSegmentRange,
                    $"Invalid memory range of segment {segment.Index}: address {segment.VirtualAddress}, memory size {segment.SizeInMemory}, file size {segment.Size}.");
            }
        }
    }

    public override void Write(ElfWriter writer)
    {
        if (_is32)
        {
            Write32(writer);
        }
        else
        {
            Write64(writer);
        }
    }


    public override void Verify(ElfVisitorContext context)
    {
        var segments = Parent!.Segments;
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (segment.AdditionalData.Length != AdditionalEntrySize)
            {
                context.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidProgramHeaderAdditionalDataSize, $"Invalid additional data size [{segment.AdditionalData.Length}] for program header #{i}. Expecting [{AdditionalEntrySize}]");
            }
        }
    }

    protected override unsafe void UpdateLayoutCore(ElfVisitorContext context)
    {
        var elf = Parent;
        if (elf != null)
        {
            _is32 = elf.FileClass == ElfFileClass.Is32;
        }
        Size = (ulong)(Parent!.Segments.Count * (AdditionalEntrySize + (_is32 ? sizeof(ElfNative.Elf32_Phdr) : sizeof(ElfNative.Elf64_Phdr))));
    }

    protected override void ValidateParent(ObjectElement parent)
    {
        base.ValidateParent(parent);
        var elf = (ElfFile)parent;
        _is32 = elf.FileClass == ElfFileClass.Is32;
        FileAlignment = _is32 ? 4u : 8u;
    }
}

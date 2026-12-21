// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using LibObjectFile.Collections;
using LibObjectFile.Diagnostics;
using System;
using System.Runtime.InteropServices;

namespace LibObjectFile.Elf;

/// <summary>
/// The section header table.
/// </summary>
public sealed partial class ElfSectionHeaderTable : ElfContentData
{
    private bool _is32;
    private ushort _additionalEntrySize;

    internal ushort EntrySize => (ushort)(EntrySizeOf + _additionalEntrySize);

    public unsafe ElfSectionHeaderTable()
    {
    }

    protected override void UpdateLayoutCore(ElfVisitorContext context)
    {
        Size = (ulong)Parent!.Sections.Count * EntrySize;
    }

    public override unsafe void Read(ElfReader reader)
    {
        var layout = reader.File.Layout;
        var stride = layout.SizeOfSectionHeaderEntry;
        if (stride < EntrySizeOf)
        {
            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionHeaderSize, $"Invalid section header size {stride}; expected at least {EntrySizeOf} bytes.");
            return;
        }

        if (!reader.TryValidateRange(Position, stride, DiagnosticId.ELF_ERR_InvalidSectionHeaderStreamOffset)) return;
        _additionalEntrySize = (ushort)(stride - EntrySizeOf);
        reader.Position = Position;
        using var tempSpan = TempSpan<byte>.Create(stride, out var span);
        var first = ReadSectionTableEntryWrap(reader, 0, span);
        if (reader.Diagnostics.HasErrors) return;

        if (layout.SectionHeaderCount == 0)
        {
            if (first.Size == 0 || first.Size > (ulong)Array.MaxLength)
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionHeaderCount, $"Invalid extended section count {first.Size}.");
                return;
            }

            layout.SectionHeaderCount = (uint)first.Size;
            first.Size = 0;
        }
        if (layout.SectionStringTableIndex == ElfNative.SHN_XINDEX)
        {
            layout.SectionStringTableIndex = (uint)first.Link.SpecialIndex;
            first.Link = default;
        }
        if (layout.ProgramHeaderCount == ushort.MaxValue)
        {
            layout.ProgramHeaderCount = (uint)first.Info.SpecialIndex;
            first.Info = default;
        }

        Size = (ulong)layout.SectionHeaderCount * stride;
        if (!reader.TryValidateRange(Position, Size, DiagnosticId.ELF_ERR_InvalidSectionHeaderStreamOffset)) return;
        reader.File.Content.Add(first);
        for (uint i = 1; i < layout.SectionHeaderCount; i++)
        {
            var section = ReadSectionTableEntryWrap(reader, i, span);
            if (reader.Diagnostics.HasErrors) return;
            if (section.HasContent && !reader.TryValidateRange(section.Position, section.Size)) return;
            if (section is ElfSymbolTable or ElfDynamicLinkingTable or ElfRelocationTable or ElfSymbolTableSectionHeaderIndices)
            {
                var entrySize = section.TableEntrySize;
                if (entrySize == 0 || section.Size % entrySize != 0 || section.Size / entrySize > (ulong)Array.MaxLength)
                {
                    reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionEntrySize,
                        $"Section {i} of size {section.Size} is not a representable table of {entrySize}-byte entries.");
                    return;
                }
            }
            reader.File.Content.Add(section);
        }

        if (layout.SectionStringTableIndex != 0 && reader.File.SectionHeaderStringTable is null)
        {
            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_SectionHeaderStringTableNotFound, $"Invalid section name string table index {layout.SectionStringTableIndex}.");
        }
    }

    private ElfSection ReadSectionTableEntryWrap(ElfReader reader, uint sectionIndex, Span<byte> buffer)
    {
        reader.Stream.ReadExactly(buffer);
        var section = _is32
            ? DecodeSectionTableEntry32(reader, sectionIndex, buffer)
            : DecodeSectionTableEntry64(reader, sectionIndex, buffer);

        if (_additionalEntrySize > 0) section.AdditionalHeaderData = buffer[EntrySizeOf..].ToArray();

        if (sectionIndex == 0 && section.Type != ElfSectionType.Null)
        {
            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidFirstSectionExpectingUndefined, $"Invalid Section [0] {section.Type}. Expecting {ElfSectionType.Null}");
        }

        return section;
    }

    public override unsafe void Write(ElfWriter writer)
    {
        using var tempSpan = TempSpan<byte>.Create(EntrySize, out var span);

        var sections = Parent!.Sections;
        delegate*<ElfWriter, ElfSection, Span<byte>, void> encodeSectionTableEntry = _is32 ? &EncodeSectionTableEntry32 : &EncodeSectionTableEntry64;
        for (int i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            encodeSectionTableEntry(writer, section, span);
            if (_additionalEntrySize > 0)
            {
                var extra = span[EntrySizeOf..];
                extra.Clear();
                sections[i].AdditionalHeaderData?.AsSpan().CopyTo(extra);
            }
            writer.Write(span);
        }
    }

    protected override void ValidateParent(ObjectElement parent)
    {
        base.ValidateParent(parent);
        var elf = (ElfFile)parent;
        _is32 = elf.FileClass == ElfFileClass.Is32;
        FileAlignment = _is32 ? 4u : 8u;
    }

    private static ElfSectionLink DecodeLink(ElfReader reader, uint value)
    {
        if (value <= int.MaxValue) return new ElfSectionLink((int)value);
        reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidResolvedLink, $"Section link or info {value} exceeds the supported range.");
        return default;
    }

    private static ElfSection CreateElfSection(ElfReader reader, uint sectionIndex, ElfSectionType sectionType)
    {
        // Try to offload to a delegate before creating supported sections.
        var section = reader.Options.TryCreateSection?.Invoke(sectionType, reader.Diagnostics);
        if (section != null)
        {
            return section;
        }

        return sectionType switch
        {
            ElfSectionType.Null => new ElfNullSection(),
            ElfSectionType.DynamicLinkerSymbolTable or ElfSectionType.SymbolTable => new ElfSymbolTable(sectionType == ElfSectionType.DynamicLinkerSymbolTable),
            ElfSectionType.StringTable => sectionIndex == reader.File.Layout.SectionStringTableIndex ? new ElfSectionHeaderStringTable(true) : new ElfStringTable(true),
            ElfSectionType.Relocation or ElfSectionType.RelocationAddends => new ElfRelocationTable(sectionType == ElfSectionType.RelocationAddends),
            ElfSectionType.Note => new ElfNoteTable(),
            ElfSectionType.SymbolTableSectionHeaderIndices => new ElfSymbolTableSectionHeaderIndices(),
            ElfSectionType.NoBits => new ElfNoBitsSection(),
            ElfSectionType.DynamicLinking => new ElfDynamicLinkingTable(),
            _ => new ElfStreamSection(sectionType)
        };
    }

    private unsafe int EntrySizeOf => _is32 ? sizeof(ElfNative.Elf32_Shdr) : sizeof(ElfNative.Elf64_Shdr);

    private static unsafe ElfSection DecodeSectionTableEntry32(ElfReader reader, uint sectionIndex, Span<byte> buffer)
    {
        ref var rawSection = ref MemoryMarshal.AsRef<ElfNative.Elf32_Shdr>(buffer);

        var sectionType = (ElfSectionType)reader.Decode(rawSection.sh_type);
        var section = CreateElfSection(reader, sectionIndex, sectionType);

        section.Name = new ElfString(reader.Decode(rawSection.sh_name));
        section.Flags = (ElfSectionFlags)reader.Decode(rawSection.sh_flags);
        section.VirtualAddress = reader.Decode(rawSection.sh_addr);
        section.Position = reader.Decode(rawSection.sh_offset);
        section.VirtualAddressAlignment = reader.Decode(rawSection.sh_addralign);
        section.Link = DecodeLink(reader, reader.Decode(rawSection.sh_link));
        section.Info = DecodeLink(reader, reader.Decode(rawSection.sh_info));
        section.Size = reader.Decode(rawSection.sh_size);
        section.InitializeEntrySizeFromRead(reader.Diagnostics, reader.Decode(rawSection.sh_entsize), true);

        return section;
    }

    private static void EncodeSectionTableEntry32(ElfWriter writer, ElfSection section, Span<byte> buffer)
    {
        ref var rawSection = ref MemoryMarshal.AsRef<ElfNative.Elf32_Shdr>(buffer);
        writer.Encode(out rawSection.sh_name, section.Name.Index);
        writer.Encode(out rawSection.sh_type, (uint)section.Type);
        writer.Encode(out rawSection.sh_flags, (uint)section.Flags);
        writer.Encode(out rawSection.sh_addr, (uint)section.VirtualAddress);
        writer.Encode(out rawSection.sh_offset, (uint)section.Position);
        if (section.SectionIndex == 0 && writer.File.Sections.Count >= ElfNative.SHN_LORESERVE)
        {
            writer.Encode(out rawSection.sh_size, (uint)writer.File.Sections.Count);
            var shstrSectionIndex = (uint)(writer.File.SectionHeaderStringTable?.SectionIndex ?? 0);
            writer.Encode(out rawSection.sh_link, shstrSectionIndex >= ElfNative.SHN_LORESERVE ? shstrSectionIndex : 0);
        }
        else
        {
            writer.Encode(out rawSection.sh_size, (uint)section.Size);
            writer.Encode(out rawSection.sh_link, (uint)section.Link.GetIndex());
        }
        writer.Encode(out rawSection.sh_info, section.SectionIndex == 0 && writer.File.Segments.Count >= ushort.MaxValue
            ? (uint)writer.File.Segments.Count : (uint)section.Info.GetIndex());
        writer.Encode(out rawSection.sh_addralign, (uint)section.VirtualAddressAlignment);
        writer.Encode(out rawSection.sh_entsize, (uint)section.TableEntrySize);
    }

    private static unsafe ElfSection DecodeSectionTableEntry64(ElfReader reader, uint sectionIndex, Span<byte> buffer)
    {
        ref var rawSection = ref MemoryMarshal.AsRef<ElfNative.Elf64_Shdr>(buffer);

        var sectionType = (ElfSectionType)reader.Decode(rawSection.sh_type);
        var section = CreateElfSection(reader, sectionIndex, sectionType);

        section.Name = new ElfString(reader.Decode(rawSection.sh_name));
        section.Flags = (ElfSectionFlags)reader.Decode(rawSection.sh_flags);
        section.VirtualAddress = reader.Decode(rawSection.sh_addr);
        section.Position = reader.Decode(rawSection.sh_offset);
        section.VirtualAddressAlignment = reader.Decode(rawSection.sh_addralign);
        section.Link = DecodeLink(reader, reader.Decode(rawSection.sh_link));
        section.Info = DecodeLink(reader, reader.Decode(rawSection.sh_info));
        section.Size = reader.Decode(rawSection.sh_size);
        section.InitializeEntrySizeFromRead(reader.Diagnostics, reader.Decode(rawSection.sh_entsize), false);

        return section;
    }

    private static unsafe void EncodeSectionTableEntry64(ElfWriter writer, ElfSection section, Span<byte> buffer)
    {
        ref var rawSection = ref MemoryMarshal.AsRef<ElfNative.Elf64_Shdr>(buffer);
        writer.Encode(out rawSection.sh_name, section.Name.Index);
        writer.Encode(out rawSection.sh_type, (uint)section.Type);
        writer.Encode(out rawSection.sh_flags, (uint)section.Flags);
        // sh_addr/sh_offset/sh_size/sh_addralign/sh_entsize are 64-bit in Elf64_Shdr. Casting to
        // uint here truncated any value >= 4 GiB (high load addresses, large NOBITS sections).
        writer.Encode(out rawSection.sh_addr, section.VirtualAddress);
        writer.Encode(out rawSection.sh_offset, section.Position);
        if (section.SectionIndex == 0 && writer.File.Sections.Count >= ElfNative.SHN_LORESERVE)
        {
            writer.Encode(out rawSection.sh_size, (ulong)writer.File.Sections.Count);
            var shstrSectionIndex = (uint)(writer.File.SectionHeaderStringTable?.SectionIndex ?? 0);
            writer.Encode(out rawSection.sh_link, shstrSectionIndex >= ElfNative.SHN_LORESERVE ? shstrSectionIndex : 0);
        }
        else
        {
            writer.Encode(out rawSection.sh_size, section.Size);
            writer.Encode(out rawSection.sh_link, (uint)section.Link.GetIndex());
        }
        writer.Encode(out rawSection.sh_info, section.SectionIndex == 0 && writer.File.Segments.Count >= ushort.MaxValue
            ? (uint)writer.File.Segments.Count : (uint)section.Info.GetIndex());
        writer.Encode(out rawSection.sh_addralign, section.VirtualAddressAlignment);
        writer.Encode(out rawSection.sh_entsize, section.TableEntrySize);
    }
}
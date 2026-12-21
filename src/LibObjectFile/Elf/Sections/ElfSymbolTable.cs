// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LibObjectFile.Diagnostics;
using LibObjectFile.IO;

namespace LibObjectFile.Elf;

/// <summary>
/// A symbol table section with the type <see cref="ElfSectionType.SymbolTable"/> or <see cref="ElfSectionType.DynamicLinkerSymbolTable"/>
/// </summary>
public sealed class ElfSymbolTable : ElfSection
{
    public const string DefaultName = ".symtab";
    private bool _is32;

    public ElfSymbolTable() : this(true)
    {
    }

    public ElfSymbolTable(bool isDynamic) : base(isDynamic ? ElfSectionType.DynamicLinkerSymbolTable : ElfSectionType.SymbolTable)
    {
        Name = DefaultName;
        Entries = [new ElfSymbol()];
    }

    /// <summary>
    /// Gets a list of <see cref="ElfSymbol"/> entries.
    /// </summary>
    public List<ElfSymbol> Entries { get;  }

    public override void Read(ElfReader reader)
    {
        if (!reader.TrySeekTable(this, out var numberOfEntries)) return;
        Entries.Clear();
        var entries = Entries;
        CollectionsMarshal.SetCount(entries, numberOfEntries);

        if (_is32)
        {
            Read32(reader, numberOfEntries);
        }
        else
        {
            Read64(reader, numberOfEntries);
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

    private void Read32(ElfReader reader, int numberOfEntries)
    {
        using var batch = new BatchDataReader<ElfNative.Elf32_Sym>(reader.Stream, numberOfEntries);
        var span = CollectionsMarshal.AsSpan(Entries);
        ref var entry = ref MemoryMarshal.GetReference(span);
        while (batch.HasNext())
        {
            ref var sym = ref batch.Read();

            entry.Name = new ElfString(reader.Decode(sym.st_name));
            entry.Value = reader.Decode(sym.st_value);
            entry.Size = reader.Decode(sym.st_size);

            var st_info = sym.st_info;
            entry.Type = (ElfSymbolType) (st_info & 0xF);
            entry.Bind = (ElfSymbolBind)(st_info >> 4);
            entry.RawOther = sym.st_other;
            entry.SectionLink = new ElfSectionLink(reader.Decode(sym.st_shndx));
            entry = ref Unsafe.Add(ref entry, 1);
        }
    }

    private void Read64(ElfReader reader, int numberOfEntries)
    {
        using var batch = new BatchDataReader<ElfNative.Elf64_Sym>(reader.Stream, numberOfEntries);
        var span = CollectionsMarshal.AsSpan(Entries);
        ref var entry = ref MemoryMarshal.GetReference(span);
        while (batch.HasNext())
        {
            ref var sym = ref batch.Read();

            entry.Name = new ElfString(reader.Decode(sym.st_name));
            entry.Value = reader.Decode(sym.st_value);
            entry.Size = reader.Decode(sym.st_size);

            var st_info = sym.st_info;
            entry.Type = (ElfSymbolType)(st_info & 0xF);
            entry.Bind = (ElfSymbolBind)(st_info >> 4);
            entry.RawOther = sym.st_other;
            entry.SectionLink = new ElfSectionLink(reader.Decode(sym.st_shndx));
            entry = ref Unsafe.Add(ref entry, 1);
        }
    }
    
    private void Write32(ElfWriter writer)
    {
        var stringTable = (ElfStringTable)Link.Section!;

        // Write all entries
        var entries = CollectionsMarshal.AsSpan(Entries);
        using var batch = new BatchDataWriter<ElfNative.Elf32_Sym>(writer.Stream, entries.Length);
        var sym = new ElfNative.Elf32_Sym();
        for (int i = 0; i < entries.Length; i++)
        {
            ref var entry = ref entries[i];

            writer.Encode(out sym.st_name, stringTable.Resolve(entry.Name!).Index);
            writer.Encode(out sym.st_value, (uint)entry.Value);
            writer.Encode(out sym.st_size, (uint)entry.Size);
            sym.st_info = (byte)(((byte) entry.Bind << 4) | (byte) entry.Type);
            sym.st_other = entry.RawOther;
            var sectionIndex = entry.SectionLink.GetIndex();
            writer.Encode(out sym.st_shndx, sectionIndex < ElfNative.SHN_LORESERVE || entry.SectionLink.IsSpecial ? (ElfNative.Elf32_Half)sectionIndex : (ElfNative.Elf32_Half)ElfNative.SHN_XINDEX);

            batch.Write(sym);
        }
    }

    private void Write64(ElfWriter writer)
    {
        var stringTable = (ElfStringTable)Link.Section!;

        // Write all entries
        var entries = CollectionsMarshal.AsSpan(Entries);
        using var batch = new BatchDataWriter<ElfNative.Elf64_Sym>(writer.Stream, entries.Length);
        var sym = new ElfNative.Elf64_Sym();
        for (int i = 0; i < entries.Length; i++)
        {
            ref var entry = ref entries[i];

            writer.Encode(out sym.st_name, stringTable.Resolve(entry.Name!).Index);
            writer.Encode(out sym.st_value, entry.Value);
            writer.Encode(out sym.st_size, entry.Size);
            sym.st_info = (byte)(((byte)entry.Bind << 4) | (byte)entry.Type);
            sym.st_other = entry.RawOther;
            var sectionIndex = entry.SectionLink.GetIndex();
            writer.Encode(out sym.st_shndx, sectionIndex < ElfNative.SHN_LORESERVE || entry.SectionLink.IsSpecial ? (ElfNative.Elf64_Half)sectionIndex : (ElfNative.Elf64_Half)ElfNative.SHN_XINDEX);

            batch.Write(sym);
        }
    }

    protected override void AfterRead(ElfReader reader)
    {
        // Verify that the link is safe and configured as expected
        if (!Link.TryGetSectionSafe<ElfStringTable>(nameof(ElfSymbolTable), nameof(Link), this, reader.Diagnostics, out var stringTable, ElfSectionType.StringTable)) return;

        var entries = CollectionsMarshal.AsSpan(Entries);
        if (entries.IsEmpty || !entries[0].IsEmpty)
        {
            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidFirstSymbolEntryNonNull, $"Symbol table {SectionIndex} must start with an undefined null symbol.");
            return;
        }

        // sh_info is the index of the first non-local symbol, or the symbol count.
        int firstNonLocal = Info.GetIndex();
        for (int i = 0; i < entries.Length; i++)
        {
            ref var entry = ref entries[i];
            if (firstNonLocal > entries.Length || (entry.Bind == ElfSymbolBind.Local) != (i < firstNonLocal))
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSymbolEntryLocalPosition, $"Symbol {i} in table {SectionIndex} is inconsistent with sh_info {firstNonLocal}.");
                return;
            }

            if (!stringTable.TryResolve(entry.Name, out var newEntry))
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSymbolEntryNameIndex, $"Invalid name index [{entry.Name.Index}] for symbol [{i}] in section [{this}]");
                return;
            }
            entry.Name = newEntry;

            if (entry.SectionLink.SpecialIndex == ElfNative.SHN_XINDEX)
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_MissingSectionHeaderIndices, $"Missing extended section index for symbol {i} in section {SectionIndex}.");
                return;
            }

            if (entry.SectionLink.Section is null && entry.SectionLink.SpecialIndex < ElfNative.SHN_LORESERVE)
            {
                var link = entry.SectionLink;
                if (!reader.TryResolveLink(ref link))
                {
                    reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidResolvedLink, $"Invalid link section index [{entry.SectionLink.SpecialIndex}] for symbol table entry [{i}] from symbol table section [{this}]");
                    return;
                }
                else
                {
                    entry.SectionLink = link;
                }
            }
        }
    }

    public override void Verify(ElfVisitorContext context)
    {
        var diagnostics = context.Diagnostics;

        if (Entries.Count == 0 || !Entries[0].IsEmpty)
        {
            diagnostics.Error(DiagnosticId.ELF_ERR_InvalidFirstSymbolEntryNonNull, $"Symbol table {SectionIndex} must start with an undefined null symbol.");
            return;
        }

        bool needsSectionHeaderIndices = false;
        for (int i = 0; i < Entries.Count; i++)
        {
            var entry = Entries[i];

            if (entry.SectionLink.Section != null)
            {
                if (entry.SectionLink.Section.Parent != Parent)
                {
                    diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSymbolEntrySectionParent, $"Invalid section for the symbol entry #{i} in the {nameof(ElfSymbolTable)} section [{Index}]. The section of the entry `{entry}` must the same than this symbol table section");
                }

                needsSectionHeaderIndices |= entry.SectionLink.GetIndex() >= ElfNative.SHN_LORESERVE;
            }
        }

        if (needsSectionHeaderIndices)
        {
            bool foundSectionHeaderIndices = false;
            foreach (ElfSection otherSection in Parent!.Sections)
            {
                if (otherSection is ElfSymbolTableSectionHeaderIndices && otherSection.Link.Section == this)
                {
                    foundSectionHeaderIndices = true;
                    break;
                }
            }

            if (!foundSectionHeaderIndices)
            {
                diagnostics.Error(DiagnosticId.ELF_ERR_MissingSectionHeaderIndices, $"Symbol table [{Name.Value}] references section indexes higher than SHN_LORESERVE and accompanying {nameof(ElfSymbolTableSectionHeaderIndices)} section is missing");
            }
        }
    }

    protected override unsafe void UpdateLayoutCore(ElfVisitorContext context)
    {
        var diagnostics = context.Diagnostics;

        // Verify that the link is safe and configured as expected
        if (!Link.TryGetSectionSafe<ElfStringTable>(nameof(ElfSymbolTable), nameof(Link), this, diagnostics, out var stringTable, ElfSectionType.StringTable))
        {
            return;
        }

        bool isAllowingLocal = true;

        var entries = CollectionsMarshal.AsSpan(Entries);
        for (int i = 0; i < entries.Length; i++)
        {
            ref var entry = ref entries[i];
            entry.Name = stringTable.Resolve(entry.Name);
            
            // Update the last local index
            if (entry.Bind == ElfSymbolBind.Local)
            {
                // + 1 For the plus one
                Info = new ElfSectionLink(i + 1);
                if (!isAllowingLocal)
                {
                    diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSymbolEntryLocalPosition,
                        $"Invalid position for the LOCAL symbol entry #{i} in the {nameof(ElfSymbolTable)} section [{Index}]. A LOCAL symbol entry must be before any other symbol entry");
                }
            }
            else
            {
                isAllowingLocal = false;
            }
        }


        Size = (uint)entries.Length * TableEntrySize;
    }

    protected override unsafe void ValidateParent(ObjectElement parent)
    {
        base.ValidateParent(parent);
        var elf = (ElfFile)parent;
        _is32 = elf.FileClass == ElfFileClass.Is32;

        BaseTableEntrySize = (uint)(_is32 ? sizeof(ElfNative.Elf32_Sym) : sizeof(ElfNative.Elf64_Sym));
        AdditionalTableEntrySize = 0;
    }

    internal override unsafe void InitializeEntrySizeFromRead(DiagnosticBag diagnostics, ulong entrySize, bool is32)
    {
        _is32 = is32;

        if (is32)
        {
            if (entrySize != (ulong)sizeof(ElfNative.Elf32_Sym))
            {
                diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionEntrySize, $"Invalid size [{entrySize}] for symbol entry. Expecting to be equal to [{sizeof(ElfNative.Elf32_Sym)}] bytes");
            }
            else
            {
                BaseTableEntrySize = (uint)sizeof(ElfNative.Elf32_Sym);
                AdditionalTableEntrySize = 0;
            }
        }
        else
        {
            if (entrySize != (ulong)sizeof(ElfNative.Elf64_Sym))
            {
                diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionEntrySize, $"Invalid size [{entrySize}] for symbol entry. Expecting to be equal to [{sizeof(ElfNative.Elf64_Sym)}] bytes");
            }
            else
            {
                BaseTableEntrySize = (uint)sizeof(ElfNative.Elf64_Sym);
                AdditionalTableEntrySize = 0;
            }
        }
    }
}
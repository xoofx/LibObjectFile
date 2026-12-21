// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using LibObjectFile.Diagnostics;

namespace LibObjectFile.Elf;

/// <summary>
/// A section with the type <see cref="ElfSectionType.SymbolTableSectionHeaderIndices"/>
/// </summary>
public sealed class ElfSymbolTableSectionHeaderIndices : ElfSection
{
    public const string DefaultName = ".symtab_shndx";

    private readonly List<uint> _entries;

    public ElfSymbolTableSectionHeaderIndices() : base(ElfSectionType.SymbolTableSectionHeaderIndices)
    {
        Name = DefaultName;
        _entries = new List<uint>();
        BaseTableEntrySize = sizeof(uint);
    }

    public override void Read(ElfReader reader)
    {
        if (!reader.TrySeekTable(this, out var numberOfEntries)) return;
        _entries.Clear();
        _entries.Capacity = numberOfEntries;
        for (int i = 0; i < numberOfEntries; i++)
        {
            _entries.Add(reader.ReadU32());
        }
    }

    public override void Write(ElfWriter writer)
    {
        // Use the final header order, not the indices before layout sorted the sections.
        if (Link.Section is not ElfSymbolTable symbolTable) return;
        foreach (ref readonly var symbol in CollectionsMarshal.AsSpan(symbolTable.Entries))
        {
            var section = symbol.SectionLink.Section;
            writer.WriteU32(section is { SectionIndex: >= (int)ElfNative.SHN_LORESERVE } ? (uint)section.SectionIndex : 0);
        }
    }

    protected override void AfterRead(ElfReader reader)
    {
        // Verify that the link is safe and configured as expected
        Link.TryGetSectionSafe<ElfSymbolTable>(nameof(ElfSymbolTableSectionHeaderIndices), nameof(Link), this, reader.Diagnostics, out var symbolTable, ElfSectionType.SymbolTable, ElfSectionType.DynamicLinkerSymbolTable);

        if (symbolTable is null)
        {
            return;
        }

        var symbolEntries = CollectionsMarshal.AsSpan(symbolTable.Entries);
        if (_entries.Count != symbolEntries.Length)
        {
            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionEntrySize, $"Expected one section index per symbol ({symbolEntries.Length}), found {_entries.Count}.");
            return;
        }
        for (int i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (entry >= reader.File.Sections.Count ||
                (entry != 0 && (entry < ElfNative.SHN_LORESERVE || symbolEntries[i].SectionLink.SpecialIndex != ElfNative.SHN_XINDEX)))
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidResolvedLink, $"Invalid extended section index {entry} for symbol {i}.");
                return;
            }
            if (entry != 0)
            {
                symbolEntries[i].SectionLink = reader.File.Sections[(int)entry];
            }
        }
    }

    public override void Verify(ElfVisitorContext context)
    {
        // Verify that the link is safe and configured as expected
        if (!Link.TryGetSectionSafe<ElfSymbolTable>(nameof(ElfSymbolTableSectionHeaderIndices), nameof(Link), this, context.Diagnostics, out var symbolTable, ElfSectionType.SymbolTable, ElfSectionType.DynamicLinkerSymbolTable))
        {
            return;
        }
    }

    protected override void UpdateLayoutCore(ElfVisitorContext context)
    {
        // Verify that the link is safe and configured as expected
        Link.TryGetSectionSafe<ElfSymbolTable>(nameof(ElfSymbolTableSectionHeaderIndices), nameof(Link), this, context.Diagnostics, out var symbolTable, ElfSectionType.SymbolTable, ElfSectionType.DynamicLinkerSymbolTable);

        Size = (ulong)(symbolTable?.Entries.Count ?? 0) * sizeof(uint);
    }

    internal override void InitializeEntrySizeFromRead(DiagnosticBag diagnostics, ulong entrySize, bool is32)
    {
        if (entrySize != sizeof(uint))
        {
            diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionEntrySize, $"Invalid entry size `{entrySize}` for section [{this}]. The entry size must be exactly `{sizeof(uint)}`");
            return;
        }

        BaseTableEntrySize = sizeof(uint);
        AdditionalTableEntrySize = 0;
    }
}
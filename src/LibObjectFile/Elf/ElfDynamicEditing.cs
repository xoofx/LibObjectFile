// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Text;
using LibObjectFile.Diagnostics;
using LibObjectFile.Utils;

namespace LibObjectFile.Elf;

/// <summary>
/// Address-preserving edits of a dynamically-linked <see cref="ElfFile"/>.
/// </summary>
/// <remarks>
/// Only <c>.dynamic</c> and <c>.dynstr</c> move. A dedicated trailing <c>PT_LOAD</c> maps them
/// without growing the program-header table.
/// </remarks>
public static class ElfDynamicEditing
{
    private const uint PageSize = 0x1000;

    /// <summary>
    /// Injects a <c>DT_NEEDED</c> dependency on <paramref name="libraryName"/> into an existing dynamically-linked
    /// image, so the dynamic loader loads that library at startup. The <c>.dynamic</c> and <c>.dynstr</c> sections
    /// are relocated (as sections, kept consistent with <c>PT_DYNAMIC</c> and <c>DT_STRTAB</c>), while every other
    /// section keeps its byte offset. The vacated space is backfilled so no existing reference shifts.
    /// </summary>
    /// <remarks>Subsequent additions reuse the dedicated trailing load, including after writing and re-reading.</remarks>
    /// <exception cref="ArgumentNullException">The file or library name is null.</exception>
    /// <exception cref="ArgumentException">The library name is empty or contains NUL.</exception>
    /// <exception cref="InvalidOperationException">The image is incomplete, the loader and section tables disagree,
    /// the address space is insufficient, or no suitable segment is available.</exception>
    /// <exception cref="ObjectFileException">The edited layout is invalid.</exception>
    public static void AddNeededLibrary(this ElfFile elf, string libraryName)
    {
        ArgumentNullException.ThrowIfNull(elf);
        ArgumentException.ThrowIfNullOrEmpty(libraryName);
        if (elf.ReadMode != ElfReadMode.Full) throw new InvalidOperationException("Editing requires a full ELF read.");

        var dynamicSection = elf.Sections.OfType<ElfDynamicLinkingTable>().FirstOrDefault()
            ?? throw new InvalidOperationException("The ELF file has no dynamic section (.dynamic); it is not dynamically linked.");
        var stringSection = dynamicSection.StringTable
            ?? throw new InvalidOperationException("The dynamic section is not linked to a string table (.dynstr).");
        var dynamicSegment = elf.Segments.FirstOrDefault(s => s.Type == ElfSegmentTypeCore.Dynamic)
            ?? throw new InvalidOperationException("The ELF file has no PT_DYNAMIC segment.");
        var entries = dynamicSection.Entries;
        int end = entries.FindIndex(static e => e.Tag == ElfNative.DT_NULL);
        int strTab = entries.FindIndex(static e => e.Tag == ElfNative.DT_STRTAB);
        int strSz = entries.FindIndex(static e => e.Tag == ElfNative.DT_STRSZ);
        if (strTab < 0 || strTab >= end || strSz < 0 || strSz >= end ||
            dynamicSection.Position != dynamicSegment.Position || dynamicSection.Size != dynamicSegment.Size ||
            dynamicSection.VirtualAddress != dynamicSegment.VirtualAddress ||
            entries[strTab].Value != stringSection.VirtualAddress || entries[strSz].Value != stringSection.Size ||
            !elf.TryMapVirtualAddressToFileOffset(stringSection.VirtualAddress, stringSection.Size, out var offset) ||
            offset != stringSection.Position)
        {
            throw new InvalidOperationException("The editable dynamic and string tables must match PT_DYNAMIC, DT_STRTAB and DT_STRSZ.");
        }

        // Grow in place only when these two sections own the entire last load and the tail of the file.
        var lastLoad = elf.Segments.Last(s => s.Type == ElfSegmentTypeCore.Load);
        bool reuse = dynamicSection.Index == elf.Content.Count - 2 && stringSection.Index == elf.Content.Count - 1 &&
            lastLoad.Position == dynamicSection.Position && lastLoad.VirtualAddress == dynamicSection.VirtualAddress &&
            lastLoad.Size == lastLoad.SizeInMemory && lastLoad.Position + lastLoad.Size == stringSection.Position + stringSection.Size &&
            (lastLoad.Flags.Value & ElfNative.PF_W) != 0;
        var load = reuse ? lastLoad : elf.Segments.FirstOrDefault(s => s.Index > lastLoad.Index && s.Type == ElfSegmentTypeCore.Note)
            ?? throw new InvalidOperationException("No PT_NOTE after the last PT_LOAD is available for the relocated tables.");

        var baseAddress = reuse ? load.VirtualAddress : AlignHelper.AlignUp(MaxLoadedVirtualAddressEnd(elf), PageSize);
        var maxAddress = elf.FileClass == ElfFileClass.Is32 ? uint.MaxValue : ulong.MaxValue;
        var maxSize = (ulong)(entries.Count + 1) * dynamicSection.TableEntrySize + stringSection.Size + (uint)Encoding.UTF8.GetByteCount(libraryName) + 1;
        if (baseAddress == 0 || baseAddress > maxAddress || maxSize > maxAddress - baseAddress ||
            (elf.FileClass == ElfFileClass.Is32 && elf.Layout.TotalSize + PageSize + maxSize > uint.MaxValue))
            throw new InvalidOperationException("Insufficient address space for the relocated dynamic tables.");

        var oldDynamicAddress = dynamicSection.VirtualAddress;
        var oldStringAddress = stringSection.VirtualAddress;
        dynamicSection.AddNeededLibrary(libraryName);
        if (!reuse)
        {
            RelocateToEnd(elf, dynamicSection, PageSize);
            RelocateToEnd(elf, stringSection, 1);
        }

        var diagnostics = new DiagnosticBag();
        elf.UpdateLayout(diagnostics);
        if (diagnostics.HasErrors)
        {
            throw new ObjectFileException("Failed to update the ELF layout while adding a dependency.", diagnostics);
        }

        dynamicSection.VirtualAddress = baseAddress;
        stringSection.VirtualAddress = baseAddress + (stringSection.Position - dynamicSection.Position);
        entries[strTab] = entries[strTab] with { Value = stringSection.VirtualAddress };
        entries[strSz] = entries[strSz] with { Value = stringSection.Size };
        RelocateSymbols(elf, dynamicSection, oldDynamicAddress);
        RelocateSymbols(elf, stringSection, oldStringAddress);

        if (!reuse)
        {
            load.Type = ElfSegmentTypeCore.Load;
            load.Flags = ElfSegmentFlagsCore.Readable | ElfSegmentFlagsCore.Writable;
            load.VirtualAddressAlignment = PageSize;
        }
        load.Range = new ElfContentRange(dynamicSection, 0, stringSection, 0);
        load.Position = dynamicSection.Position;
        load.VirtualAddress = load.PhysicalAddress = baseAddress;
        load.Size = load.SizeInMemory = load.Range.Size;

        dynamicSegment.Range = new ElfContentRange(dynamicSection);
        dynamicSegment.Position = dynamicSection.Position;
        dynamicSegment.VirtualAddress = dynamicSegment.PhysicalAddress = baseAddress;
        dynamicSegment.Size = dynamicSegment.SizeInMemory = dynamicSection.Size;
    }

    /// <summary>
    /// Moves <paramref name="section"/> to the end of the content list and backfills the space it vacated with a
    /// zero-filled shadow content of the same size and alignment, so every following section keeps its byte offset.
    /// The section header keeps its index (driven by <see cref="ElfSection.OrderInSectionHeaderTable"/>), only its
    /// file offset moves.
    /// </summary>
    private static void RelocateToEnd(ElfFile elf, ElfSection section, uint appendAlignment)
    {
        // RemoveAt (not Remove) is required: only RemoveAt fires the content hooks that keep the section list
        // in sync, otherwise the section would be registered twice and produce a duplicate section header.
        int index = elf.Content.IndexOf(section);
        elf.Content.RemoveAt(index);
        var padding = new ElfStreamContentData(new MemoryStream(new byte[section.Size]))
        {
            FileAlignment = section.FileAlignment,
        };
        elf.Content.Insert(index, padding);
        // Existing loads and RELRO still cover the original bytes, not the moved sections.
        foreach (var segment in elf.Segments)
        {
            var range = segment.Range;
            if (range.BeginContent is null || range.EndContent is null ||
                (range.BeginContent != section && range.EndContent != section)) continue;
            segment.Range = new ElfContentRange(range.BeginContent == section ? padding : range.BeginContent,
                range.BeginOffset, range.EndContent == section ? padding : range.EndContent, range.OffsetFromEnd);
        }
        section.FileAlignment = appendAlignment;
        elf.Content.Add(section);
    }

    private static void RelocateSymbols(ElfFile elf, ElfSection section, ulong oldVirtualAddress)
    {
        ulong newVirtualAddress = section.VirtualAddress;
        if (newVirtualAddress == oldVirtualAddress) return;

        foreach (var symbolTable in elf.Sections.OfType<ElfSymbolTable>())
        {
            var entries = symbolTable.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (ReferenceEquals(entry.SectionLink.Section, section))
                {
                    entry.Value = newVirtualAddress + (entry.Value - oldVirtualAddress);
                    entries[i] = entry;
                }
            }
        }
    }

    private static ulong MaxLoadedVirtualAddressEnd(ElfFile elf)
    {
        ulong max = 0;
        foreach (var segment in elf.Segments)
        {
            if (segment.SizeInMemory == 0) continue;
            max = Math.Max(max, segment.VirtualAddress + segment.SizeInMemory);
        }
        foreach (var section in elf.Sections)
        {
            if ((section.Flags & ElfSectionFlags.Alloc) == 0) continue;
            max = Math.Max(max, section.VirtualAddress + section.Size);
        }
        return max;
    }
}

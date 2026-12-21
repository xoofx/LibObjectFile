// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Collections.Generic;
using LibObjectFile.Diagnostics;

namespace LibObjectFile.Elf;

partial class ElfFile
{
    public override void Read(ElfReader reader)
    {
        ReadMode = reader.Options.ReadMode;
        Content[0].Read(reader);
        if (reader.Diagnostics.HasErrors) return;
        Layout.TotalSize = reader.Length;

        // Section zero carries the extended section count, name table index and PN_XNUM.
        if (Layout.OffsetOfSectionHeaderTable != 0)
        {
            var table = new ElfSectionHeaderTable { Position = Layout.OffsetOfSectionHeaderTable };
            Content.Add(table);
            table.Read(reader);
            if (reader.Diagnostics.HasErrors) return;
        }
        else if (Layout.SectionHeaderCount != 0 || Layout.SectionStringTableIndex != 0 || Layout.ProgramHeaderCount == ushort.MaxValue)
        {
            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionHeaderStreamOffset, "Missing section header table for section count, string table index or PN_XNUM.");
            return;
        }

        if (Layout.OffsetOfProgramHeaderTable != 0)
        {
            var table = new ElfProgramHeaderTable { Position = Layout.OffsetOfProgramHeaderTable };
            Content.Add(table);
            table.Read(reader);
            if (reader.Diagnostics.HasErrors) return;
        }
        else if (Layout.ProgramHeaderCount != 0)
        {
            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidProgramHeaderStreamOffset, "Nonzero program header count without a program header table.");
            return;
        }

        VerifyAndFixProgramHeadersAndSections(reader);
    }

    private void SelectMetadataSections()
    {
        bool hasDynamicSegment = false;
        foreach (var segment in Segments)
        {
            if (segment.Type == ElfSegmentTypeCore.Dynamic) hasDynamicSegment = true;
        }

        foreach (var section in Sections)
        {
            section.IsContentSkipped = section.HasContent && section != SectionHeaderStringTable;
        }

        foreach (var section in Sections)
        {
            if ((section is ElfDynamicLinkingTable && !hasDynamicSegment) ||
                (ReadMode == ElfReadMode.MetadataAndDynamicSymbols && section.Type == ElfSectionType.DynamicLinkerSymbolTable))
            {
                section.IsContentSkipped = false;
                if (section.Link.Section is ElfStringTable strings) strings.IsContentSkipped = false;
            }
            else if (ReadMode == ElfReadMode.MetadataAndDynamicSymbols && section is ElfSymbolTableSectionHeaderIndices &&
                     section.Link.Section?.Type == ElfSectionType.DynamicLinkerSymbolTable)
            {
                section.IsContentSkipped = false;
            }
            else if (section is ElfSymbolTable symbols)
            {
                // Constructors seed a null symbol for editing, not for unparsed tables.
                symbols.Entries.Clear();
            }
        }
    }

    private void VerifyAndFixProgramHeadersAndSections(ElfReader reader)
    {
        // Check for overlapping payloads before allocating or decoding any of them.
        var contentList = Content.UnsafeList;
        contentList.Sort(static (left, right) =>
        {
            var order = left.Position.CompareTo(right.Position);
            if (order != 0) return order;
            // Keep the ELF header first. Empty sections at the start of another
            // payload must be laid out before it, regardless of section index.
            if (left.Index != 0 && right.Index != 0 && (left.Size == 0) != (right.Size == 0))
                return left.Size == 0 ? -1 : 1;
            return left.Index.CompareTo(right.Index);
        });
        ulong previousEnd = 0;
        for (int i = 0; i < contentList.Count; i++)
        {
            var part = contentList[i];
            part.Index = i;
            if (part.Size == 0 || part is ElfSection { HasContent: false }) continue;
            if (part.Position < previousEnd)
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidOverlappingSections, $"ELF content at offset {part.Position} overlaps previous content ending at {previousEnd}.");
                return;
            }
            previousEnd = part.Position + part.Size;
        }

        // Read the section header string table before reading the sections
        if (SectionHeaderStringTable is not null)
        {
            SectionHeaderStringTable.Read(reader);
            if (reader.Diagnostics.HasErrors) return;
        }

        for (var i = 0; i < Sections.Count; i++)
        {
            var section = Sections[i];
            section.OrderInSectionHeaderTable = (uint)i;

            if (section is ElfNullSection) continue;

            // Resolve the name of the section
            if (section.Name.Index != 0)
            {
                if (SectionHeaderStringTable is null)
                {
                    reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidStringIndexMissingStringHeaderTable, $"Section {i} uses name index {section.Name.Index} without a section name table.");
                    return;
                }
                if (!SectionHeaderStringTable.TryGetString(section.Name.Index, out var sectionName))
                {
                    reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidStringIndex, $"Invalid name index {section.Name.Index} for section {i}.");
                    return;
                }
                section.Name = new(sectionName, section.Name.Index);
            }

            // Connect section Link instance
            var link = section.Link;
            if (!reader.TryResolveLink(ref link))
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidResolvedLink, $"Invalid section Link [{link.SpecialIndex}] for section [{i}]");
            }
            else
            {
                section.Link = link;
            }

            // Connect section Info instance
            if (section.Type != ElfSectionType.DynamicLinkerSymbolTable && section.Type != ElfSectionType.SymbolTable && (section.Flags & ElfSectionFlags.InfoLink) != 0)
            {
                link = section.Info;
                if (!reader.TryResolveLink(ref link))
                {
                    reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidResolvedLink, $"Invalid section Info [{link.SpecialIndex}] for section [{i}]");
                }
                else
                {
                    section.Info = link;
                }
            }

            if (reader.Diagnostics.HasErrors) return;
        }

        if (ReadMode != ElfReadMode.Full) SelectMetadataSections();

        foreach (var section in Sections)
        {
            if (section != SectionHeaderStringTable && section.HasContent && !section.IsContentSkipped)
            {
                section.Read(reader);
                if (reader.Diagnostics.HasErrors) return;
            }
        }

        // Resolve SHN_XINDEX before symbol names and ordinary section links, even
        // when the companion section follows its symbol table on disk.
        foreach (var section in Sections)
        {
            if (section is not ElfSymbolTableSectionHeaderIndices || section.IsContentSkipped) continue;
            section.AfterReadInternal(reader);
            if (reader.Diagnostics.HasErrors) return;
        }

        foreach (var section in Sections)
        {
            if (section.IsContentSkipped || section is ElfSymbolTableSectionHeaderIndices) continue;
            section.AfterReadInternal(reader);
            if (reader.Diagnostics.HasErrors) return;
        }

        ReadLoaderInfo(reader);
        if (reader.Diagnostics.HasErrors || ReadMode != ElfReadMode.Full) return;

        FillContentGaps(reader);
        if (reader.Diagnostics.HasErrors || Segments.Count == 0) return;

        // Only nonempty, file-backed content can own an endpoint. SHT_NOBITS has
        // a conceptual file offset that can lie inside an unrelated payload.
        var fileParts = contentList.FindAll(static part => part.Size != 0 && part is not ElfSection { HasContent: false });
        foreach (var segment in Segments)
        {
            if (segment.Type == ElfSegmentTypeCore.Null || segment.Size == 0) continue;

            var end = segment.Position + segment.Size;
            var first = FindFilePart(fileParts, segment.Position);
            var last = FindFilePart(fileParts, end - 1);
            if (first is null || last is null)
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSegmentRange, $"Unable to find the range of content for segment [{segment.Index}]");
                return;
            }

            segment.Range = new ElfContentRange(first, segment.Position - first.Position, last, last.Size - (end - last.Position));
        }
    }

    private void FillContentGaps(ElfReader reader)
    {
        // Snapshot the sorted input only if an internal gap exists. Append through
        // Content to attach each new item, then place it in order without repeatedly
        // shifting and reindexing all following sections.
        var parts = Content.UnsafeList;
        var count = parts.Count;
        ElfContent[]? original = null;
        ulong position = 0;
        int next = 0;
        for (int i = 0; i < count; i++)
        {
            var part = original is null ? parts[i] : original[i];
            if (part is ElfSection { HasContent: false })
            {
                if (next > 0 && part is ElfNoBitsSection noBits)
                    noBits.PositionOffsetFromPreviousContent = part.Position - parts[next - 1].Position;
            }
            else
            {
                if (part.Position > position)
                {
                    original ??= parts.ToArray();
                    var gap = ReadGap(reader, position, part.Position - position);
                    if (reader.Diagnostics.HasErrors) return;
                    Content.Add(gap);
                    gap.Index = next;
                    parts[next++] = gap;
                }
                position = Math.Max(position, part.Position + part.Size);
            }

            if (original is not null)
            {
                part.Index = next;
                parts[next] = part;
            }
            next++;
        }

        if (position < reader.Length) Content.Add(ReadGap(reader, position, reader.Length - position));
    }

    private static ElfStreamContentData ReadGap(ElfReader reader, ulong position, ulong size)
    {
        var gap = new ElfStreamContentData(true) { Position = position, Size = size };
        gap.Read(reader);
        return gap;
    }

    private static ElfContent? FindFilePart(List<ElfContent> parts, ulong position)
    {
        int low = 0, high = parts.Count - 1;
        while (low <= high)
        {
            int mid = low + ((high - low) >> 1);
            var part = parts[mid];
            if (position < part.Position) high = mid - 1;
            else if (position - part.Position >= part.Size) low = mid + 1;
            else return part;
        }
        return null;
    }
}
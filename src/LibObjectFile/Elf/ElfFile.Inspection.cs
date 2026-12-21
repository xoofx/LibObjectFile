// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Diagnostics.CodeAnalysis;
using LibObjectFile.Diagnostics;
using LibObjectFile.IO;

namespace LibObjectFile.Elf;

partial class ElfFile
{
    /// <summary>Interpreter path read from PT_INTERP, or null if absent.</summary>
    public string? Interpreter { get; private set; }

    /// <summary>Gets the PT_INTERP path captured when the file was read.</summary>
    public bool TryGetInterpreter([NotNullWhen(true)] out string? interpreter)
    {
        interpreter = Interpreter;
        return interpreter is not null;
    }

    /// <summary>
    /// Dynamic linking information captured at read time, or null if absent.
    /// Uses SHT_DYNAMIC only when there is no PT_DYNAMIC. Re-read after editing.
    /// </summary>
    public ElfDynamicInfo? DynamicInfo { get; private set; }

    /// <summary>
    /// Maps a complete virtual range to bytes in one PT_LOAD segment. Returns false
    /// for zero-fill memory, conflicting mappings or a range that crosses a segment boundary.
    /// </summary>
    public bool TryMapVirtualAddressToFileOffset(ulong virtualAddress, ulong size, out ulong fileOffset)
    {
        fileOffset = 0;
        if (size > ulong.MaxValue - virtualAddress) return false;

        ulong? mapped = null;
        foreach (var segment in Segments)
        {
            if (segment.Type != ElfSegmentTypeCore.Load || virtualAddress < segment.VirtualAddress) continue;
            var delta = virtualAddress - segment.VirtualAddress;
            if (delta > segment.Size || size > segment.Size - delta) continue;
            if (segment.Size > ulong.MaxValue - segment.Position) return false;

            var offset = segment.Position + delta;
            if (mapped.HasValue && offset != mapped.Value) return false;
            mapped = offset;
        }
        if (!mapped.HasValue) return false;

        // A shorter PT_LOAD may still replace part of the range with different bytes or BSS.
        if (size != 0)
        {
            var end = virtualAddress + size;
            foreach (var segment in Segments)
            {
                if (segment.Type != ElfSegmentTypeCore.Load || segment.VirtualAddress >= end) continue;
                var start = Math.Max(virtualAddress, segment.VirtualAddress);
                var delta = start - segment.VirtualAddress;
                if (delta >= segment.SizeInMemory) continue;
                var overlap = Math.Min(end - start, segment.SizeInMemory - delta);
                if (delta >= segment.Size || overlap > segment.Size - delta ||
                    segment.Position > ulong.MaxValue - delta ||
                    segment.Position + delta != mapped.Value + (start - virtualAddress)) return false;
            }
        }

        fileOffset = mapped.Value;
        return true;
    }

    private void ReadLoaderInfo(ElfReader reader)
    {
        ElfSegment? dynamicSegment = null;
        foreach (var segment in Segments)
        {
            if (segment.Type == ElfSegmentTypeCore.Dynamic)
            {
                if (dynamicSegment is not null)
                {
                    reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, "Multiple PT_DYNAMIC segments.");
                    return;
                }
                dynamicSegment = segment;
            }
            else if (segment.Type == ElfSegmentTypeCore.Interpreter)
            {
                if (Interpreter is not null || segment.Size < 2)
                {
                    reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidInterpreter, "Duplicate or empty PT_INTERP.");
                    return;
                }

                // Disposing a SubStream also disposes the caller-owned input.
                var payload = new SubStream(reader.Stream, (long)segment.Position, (long)segment.Size);
                payload.Position = payload.Length - 1;
                var terminated = payload.ReadByte() == 0;
                payload.Position = 0;
                if (!terminated || !payload.TryReadStringUTF8NullTerminated(out var path) || path.Length == 0)
                {
                    reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidInterpreter, "Expected a nonempty NUL-terminated PT_INTERP path.");
                    return;
                }
                Interpreter = path;
            }
        }

        if (dynamicSegment is not null)
        {
            ReadDynamicSegment(reader, dynamicSegment);
            return;
        }

        foreach (var section in Sections)
        {
            if (section is not ElfDynamicLinkingTable table) continue;
            if (DynamicInfo is not null)
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, "Multiple SHT_DYNAMIC sections without PT_DYNAMIC.");
                return;
            }
            int end = table.Entries.FindIndex(static entry => entry.Tag == ElfNative.DT_NULL);
            if (end < 0)
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, "Missing DT_NULL in SHT_DYNAMIC.");
                return;
            }
            DynamicInfo = new ElfDynamicInfo(table.Position, table.Entries.GetRange(0, end + 1));
            DynamicInfo.Resolve(table.StringTable, reader.Diagnostics);
        }
    }

    private void ReadDynamicSegment(ElfReader reader, ElfSegment segment)
    {
        var entries = ElfDynamicLinkingTable.ReadSegmentEntries(reader, segment);
        if (entries is null) return;

        ulong? address = null;
        ulong? size = null;
        foreach (var entry in entries)
        {
            if (entry.Tag == ElfNative.DT_STRTAB)
            {
                if (address.HasValue)
                {
                    reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, "Multiple DT_STRTAB entries.");
                    return;
                }
                address = entry.Value;
            }
            else if (entry.Tag == ElfNative.DT_STRSZ)
            {
                if (size.HasValue)
                {
                    reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, "Multiple DT_STRSZ entries.");
                    return;
                }
                size = entry.Value;
            }
        }

        ElfStringTable? strings = null;
        if (address.HasValue || size.HasValue)
        {
            if (!address.HasValue || !size.HasValue || !TryMapVirtualAddressToFileOffset(address.Value, size.Value, out var offset))
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, "DT_STRTAB and DT_STRSZ must describe a file-backed PT_LOAD range.");
                return;
            }

            // Resolve just the referenced strings. The snapshot doesn't retain the stream.
            strings = new ElfStringTable(true) { Position = offset, Size = size.Value };
            strings.Read(reader, useSubStream: true);
            if (reader.Diagnostics.HasErrors) return;
        }
        DynamicInfo = new ElfDynamicInfo(segment.Position, entries);
        DynamicInfo.Resolve(strings, reader.Diagnostics);
    }
}

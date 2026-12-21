// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using LibObjectFile.Diagnostics;

namespace LibObjectFile.Elf;

/// <summary>
/// Snapshot of the dynamic linking information at read time. Addresses and string offsets
/// come from PT_DYNAMIC when present, independently of any editable section headers.
/// </summary>
public sealed class ElfDynamicInfo
{
    private readonly Dictionary<ulong, string> _strings = new();
    private readonly List<string> _needed = new();

    internal ElfDynamicInfo(ulong position, List<ElfDynamic> entries)
    {
        Position = position;
        Entries = entries.AsReadOnly();
        NeededLibraries = _needed.AsReadOnly();
    }

    /// <summary>File offset of the dynamic table.</summary>
    public ulong Position { get; }

    /// <summary>Entries up to and including the first DT_NULL.</summary>
    public IReadOnlyList<ElfDynamic> Entries { get; }

    /// <summary>DT_NEEDED library names in table order, including repetitions.</summary>
    public IReadOnlyList<string> NeededLibraries { get; }

    /// <summary>DT_SONAME, or null if absent.</summary>
    public string? Soname { get; private set; }

    /// <summary>DT_RPATH as stored, without path expansion, or null if absent.</summary>
    public string? RPath { get; private set; }

    /// <summary>DT_RUNPATH as stored, without path expansion, or null if absent.</summary>
    public string? RunPath { get; private set; }

    /// <summary>DT_FLAGS, or null if absent.</summary>
    public ulong? Flags { get; private set; }

    /// <summary>DT_FLAGS_1, or null if absent.</summary>
    public ulong? Flags1 { get; private set; }

    /// <summary>Resolves a string-valued entry from this snapshot, including audit and filter tags.</summary>
    public bool TryGetString(ElfDynamic entry, [NotNullWhen(true)] out string? value)
    {
        value = null;
        return entry.Tag is >= 0 and <= uint.MaxValue && ElfDynamicLinkingTable.IsStringValueTag(entry.TagType) && _strings.TryGetValue(entry.Value, out value);
    }

    internal void Resolve(ElfStringTable? strings, DiagnosticBag diagnostics)
    {
        foreach (var entry in Entries)
        {
            if (entry.Tag is < 0 or > uint.MaxValue) continue;
            var tag = entry.TagType;
            if (tag == ElfDynamicTag.Flags) Flags = entry.Value;
            if (tag == ElfDynamicTag.Flags1) Flags1 = entry.Value;
            if (!ElfDynamicLinkingTable.IsStringValueTag(tag)) continue;

            if (strings is null || entry.Value >= strings.Size || entry.Value > uint.MaxValue ||
                !strings.TryGetString((uint)entry.Value, out var value))
            {
                diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, $"Invalid {tag} string offset {entry.Value} at dynamic table offset {Position}.");
                return;
            }

            _strings[entry.Value] = value;
            switch (tag)
            {
                case ElfDynamicTag.Needed: _needed.Add(value); break;
                case ElfDynamicTag.SoName: Soname = value; break;
                case ElfDynamicTag.RPath: RPath = value; break;
                case ElfDynamicTag.RunPath: RunPath = value; break;
            }
        }
    }
}

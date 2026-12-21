// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

namespace LibObjectFile.Elf;

/// <summary>Controls how much of an ELF image to materialize.</summary>
public enum ElfReadMode
{
    /// <summary>Read all sections and build a complete, writable content layout.</summary>
    Full,

    /// <summary>Read headers, section names and loader information only. Not writable.</summary>
    MetadataOnly,

    /// <summary>Also read SHT_DYNSYM and its linked string and extended index tables. Not writable.</summary>
    MetadataAndDynamicSymbols
}

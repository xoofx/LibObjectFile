// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using LibObjectFile.Diagnostics;

namespace LibObjectFile.Elf;

/// <summary>
/// Options used by <see cref="ElfFile.Read"/> and <see cref="ElfFile.TryRead"/>
/// </summary>
public class ElfReaderOptions
{
    /// <summary>
    /// Selects full editing (default) or read-only metadata inspection.
    /// </summary>
    public ElfReadMode ReadMode { get; set; }

    /// <summary>
    /// Keep stream-backed section data as slices of the input instead of copying it.
    /// Keep the input open while accessing those sections. Loader snapshots do not require it.
    /// </summary>
    public bool UseSubStream { get; set; }

    /// <summary>
    /// Gets or sets a delegate that can be used to replace the creation of <see cref="ElfNote"/> when
    /// reading from a Stream.
    /// </summary>
    public TryCreateNoteDelegate? TryCreateNote { get; set; }
        
    /// <summary>
    /// Gets or sets a delegate that can be used to replace the creation of <see cref="ElfSection"/> when
    /// reading from a Stream.
    /// </summary>
    public TryCreateSectionDelegate? TryCreateSection { get; set; }

    /// <summary>
    /// Tries to create a section instance from the specified type. Might return null.
    /// </summary>
    /// <param name="sectionType">Type of the section to create.</param>
    /// <param name="diagnostics">The diagnostics</param>
    /// <returns><c>null</c> if the section is not supported or an instance of <see cref="ElfSection"/> for the specified type.</returns>
    public delegate ElfSection TryCreateSectionDelegate(ElfSectionType sectionType, DiagnosticBag diagnostics);
        
    /// <summary>
    /// Tries to create a note instance from the specified name and type. Might return null.
    /// </summary>
    /// <param name="noteName">Name of the note.</param>
    /// <param name="noteType">Type of the note</param>
    /// <returns><c>null</c> if the note is not supported or an instance of <see cref="ElfNote"/> for the specified name and type.</returns>
    public delegate ElfNote TryCreateNoteDelegate(string noteName, ElfNoteType noteType);

}
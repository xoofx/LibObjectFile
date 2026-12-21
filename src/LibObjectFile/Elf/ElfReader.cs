// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.IO;
using LibObjectFile.Diagnostics;

namespace LibObjectFile.Elf;

/// <summary>
/// Base class for reading and building an <see cref="ElfFile"/> from a <see cref="Stream"/>.
/// </summary>
public abstract class ElfReader : ObjectFileReaderWriter, IElfDecoder
{
    private protected ElfReader(ElfFile file, Stream stream, ElfReaderOptions readerOptions) : base(file, stream)
    {
        IsLittleEndian = file.Encoding == ElfEncoding.Lsb;
        Options = readerOptions;
        VisitorContext = new ElfVisitorContext(file, Diagnostics);
    }

    public new ElfFile File => (ElfFile)base.File;

    public ElfVisitorContext VisitorContext { get; }

    /// <summary>
    /// Gets the <see cref="ElfReaderOptions"/> used for reading the <see cref="ElfFile"/>
    /// </summary>
    public ElfReaderOptions Options { get; }

    public override bool KeepOriginalStreamForSubStreams => Options.UseSubStream;

    internal bool TryValidateRange(ulong offset, ulong size, DiagnosticId id = DiagnosticId.ELF_ERR_InvalidFileRange)
    {
        var length = Length;
        if (offset <= length && size <= length - offset) return true;

        Diagnostics.Error(id, $"ELF range at offset {offset} of size {size} exceeds file length {length}.");
        return false;
    }

    internal bool TrySeek(ulong offset, ulong size, DiagnosticId id = DiagnosticId.ELF_ERR_InvalidFileRange)
    {
        if (!TryValidateRange(offset, size, id)) return false;
        Position = offset;
        return true;
    }

    internal bool TryGetTableEntryCount(ElfSection section, out int count)
    {
        var stride = section.TableEntrySize;
        if (stride == 0 || section.AdditionalTableEntrySize != 0 ||
            section.Size % stride != 0 || section.Size / stride > (ulong)Array.MaxLength)
        {
            Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionEntrySize,
                $"Invalid {section.Type} table at offset {section.Position}: {section.Size} bytes with entry size {stride}.");
            count = 0;
            return false;
        }
        count = (int)(section.Size / stride);
        return true;
    }

    internal bool TrySeekTable(ElfSection section, out int count)
        => TryGetTableEntryCount(section, out count) && TrySeek(section.Position, section.Size);

    public bool TryResolveLink(ref ElfSectionLink link)
    {
        if (!link.IsEmpty)
        {
            if (link.SpecialIndex >= File.Sections.Count)
            {
                return false;
            }

            link = new ElfSectionLink(File.Sections[link.SpecialIndex]);
        }
        return true;
    }

    internal static ElfReader Create(ElfFile file, Stream stream, ElfReaderOptions options)
    {
        var thisComputerEncoding = BitConverter.IsLittleEndian ? ElfEncoding.Lsb : ElfEncoding.Msb;
        return file.Encoding == thisComputerEncoding ? (ElfReader) new ElfReaderDirect(file, stream, options) : new ElfReaderSwap(file, stream, options);
    }

    public abstract ushort Decode(ElfNative.Elf32_Half src);
    public abstract ushort Decode(ElfNative.Elf64_Half src);
    public abstract uint Decode(ElfNative.Elf32_Word src);
    public abstract uint Decode(ElfNative.Elf64_Word src);
    public abstract int Decode(ElfNative.Elf32_Sword src);
    public abstract int Decode(ElfNative.Elf64_Sword src);
    public abstract ulong Decode(ElfNative.Elf32_Xword src);
    public abstract long Decode(ElfNative.Elf32_Sxword src);
    public abstract ulong Decode(ElfNative.Elf64_Xword src);
    public abstract long Decode(ElfNative.Elf64_Sxword src);
    public abstract uint Decode(ElfNative.Elf32_Addr src);
    public abstract ulong Decode(ElfNative.Elf64_Addr src);
    public abstract uint Decode(ElfNative.Elf32_Off src);
    public abstract ulong Decode(ElfNative.Elf64_Off src);
    public abstract ushort Decode(ElfNative.Elf32_Section src);
    public abstract ushort Decode(ElfNative.Elf64_Section src);
    public abstract ushort Decode(ElfNative.Elf32_Versym src);
    public abstract ushort Decode(ElfNative.Elf64_Versym src);

    public static implicit operator ElfVisitorContext(ElfReader reader) => reader.VisitorContext;
}
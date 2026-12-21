// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using LibObjectFile.Diagnostics;
using LibObjectFile.Elf;

namespace LibObjectFile.Tests.Elf;

[TestClass]
public class ElfValidationTests : ElfTestBase
{
    // Offsets and indices from llvm-readelf -h -l -S Elf/helloworld (ELF64 LSB).
    private const int SectionHeaders = 0x36a0;
    private const int Load = 64 + 2 * 56;
    private const int DynSym = SectionHeaders + 6 * 64;
    private const int Rela = SectionHeaders + 10 * 64;
    private const int Dynamic = SectionHeaders + 23 * 64;
    private const int SymTab = SectionHeaders + 28 * 64;

    private byte[] Sample() => File.ReadAllBytes(GetFile("helloworld"));

    private static void Reject(byte[] data)
    {
        foreach (var useSubStream in new[] { false, true })
        {
            using var stream = new MemoryStream(data);
            Assert.IsFalse(ElfFile.TryRead(stream, out _, out var diagnostics, new ElfReaderOptions { UseSubStream = useSubStream }));
            Assert.IsTrue(diagnostics.HasErrors);
        }
    }

    [TestMethod]
    public void TruncatedHeaders()
    {
        var data = Sample();
        for (var length = 0; length < 64; length++) Reject(data[..length]);
        Reject(data[..^1]);
        data.AsSpan(40, 8).Clear();
        data.AsSpan(60, 4).Clear();
        Reject(data[..(64 + 13 * 56 - 1)]);
    }

    [TestMethod]
    [DataRow(4, 0)]
    [DataRow(4, 3)]
    [DataRow(5, 0)]
    [DataRow(5, 3)]
    [DataRow(6, 0)]
    [DataRow(6, 2)]
    [DataRow(20, 0)]
    [DataRow(20, 2)]
    [DataRow(52, 63)]
    [DataRow(52, 65535)]
    [DataRow(54, 0)]
    [DataRow(54, 55)]
    [DataRow(58, 0)]
    [DataRow(58, 63)]
    [DataRow(62, 31)]
    [DataRow(62, 1)]
    public void InvalidHeader(int offset, int value)
    {
        var data = Sample();
        if (offset < 16) data[offset] = (byte)value;
        else BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), (ushort)value);
        Reject(data);
    }

    [TestMethod]
    [DataRow(32, -1)]
    [DataRow(40, -1)]
    [DataRow(32, 0)]
    [DataRow(40, 0)]
    [DataRow(32, SectionHeaders + 30 * 64)]
    [DataRow(40, SectionHeaders + 1)]
    [DataRow(Load + 8, -1)]
    [DataRow(Load + 8, SectionHeaders + 30 * 64)]
    [DataRow(Load + 16, -1)]
    [DataRow(Load + 32, -1)]
    [DataRow(Load + 40, 0)]
    [DataRow(Load + 40, 1)]
    [DataRow(DynSym + 24, -1)]
    [DataRow(DynSym + 32, 167)]
    [DataRow(DynSym + 56, 1)]
    [DataRow(DynSym + 56, 0)]
    [DataRow(DynSym + 40, -1)]
    [DataRow(SymTab + 32, 25)]
    [DataRow(SymTab + 56, 0)]
    [DataRow(Rela + 32, -1)]
    [DataRow(Rela + 32, 191)]
    [DataRow(Rela + 56, 16)]
    [DataRow(Dynamic + 32, 495)]
    [DataRow(Dynamic + 32, -1)]
    [DataRow(Dynamic + 56, 1)]
    public void InvalidRangeOrTable(int offset, int value)
    {
        var data = Sample();
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(offset), value);
        Reject(data);
    }

    [TestMethod]
    [DataRow(0x480)] // leading NUL
    [DataRow(0x50c)] // trailing NUL
    public void CorruptDynamicStringTable(int offset)
    {
        var data = Sample();
        data[offset] = 1;
        Reject(data);
    }

    [TestMethod]
    [DataRow(6)]  // SHT_DYNSYM
    [DataRow(10)] // SHT_RELA
    [DataRow(23)] // SHT_DYNAMIC
    [DataRow(28)] // SHT_SYMTAB
    public void DirectTableReadsCheckBoundsBeforeSeeking(int sectionIndex)
    {
        var bytes = Sample();
        using var stream = new MemoryStream(bytes);
        var elf = ElfFile.Read(stream);
        var reader = ElfReader.Create(elf, stream, new ElfReaderOptions());
        var section = elf.Sections[sectionIndex];
        var size = section.Size;
        stream.Position = 1;

        section.Size = size + 1;
        section.Read(reader);
        Assert.IsTrue(reader.Diagnostics.HasErrors);
        Assert.AreEqual(DiagnosticId.ELF_ERR_InvalidSectionEntrySize, reader.Diagnostics.Messages[0].Id);
        Assert.AreEqual(1L, stream.Position);

        section.Size = size;
        foreach (var offset in new[] { ulong.MaxValue, (ulong)bytes.Length - size + 1 })
        {
            reader.Diagnostics.Clear();
            section.Position = offset;
            section.Read(reader);
            Assert.IsTrue(reader.Diagnostics.HasErrors);
            Assert.AreEqual(DiagnosticId.ELF_ERR_InvalidFileRange, reader.Diagnostics.Messages[0].Id);
            Assert.AreEqual(1L, stream.Position);
        }
    }

    [TestMethod]
    [DataRow(ElfArch.I386, ElfEncoding.Lsb, 8)]
    [DataRow(ElfArch.X86_64, ElfEncoding.Msb, 16)]
    public void StandaloneDynamicTableRequiresWholeTerminatedEntries(ElfArch arch, ElfEncoding encoding, int stride)
    {
        var elf = new ElfFile(arch) { Encoding = encoding };
        var table = new ElfDynamicLinkingTable();
        elf.Add(table);
        var bytes = new byte[2 * stride];
        bytes[encoding == ElfEncoding.Lsb ? 0 : stride / 2 - 1] = 1; // DT_NEEDED
        Assert.ThrowsExactly<InvalidDataException>(() => table.Read(new MemoryStream(bytes[..^1])));
        Assert.ThrowsExactly<InvalidDataException>(() => table.Read(new MemoryStream(bytes[..stride])));
        Assert.ThrowsExactly<InvalidDataException>(() => table.Read(new MemoryStream()));
        table.Read(new MemoryStream(bytes));
        Assert.AreEqual(2, table.Entries.Count);
        Assert.AreEqual(ElfDynamicTag.Needed, table.Entries[0].TagType);
        Assert.AreEqual(ElfDynamicTag.Null, table.Entries[1].TagType);
    }

    [TestMethod]
    public void UninitializedRelocationsDoNotDivideByZero()
    {
        var elf = new ElfFile(ElfArch.X86_64);
        var table = new ElfRelocationTable(false);
        elf.Add(table);
        using var stream = new MemoryStream();
        var reader = ElfReader.Create(elf, stream, new ElfReaderOptions());
        table.Read(reader);
        Assert.IsTrue(reader.Diagnostics.HasErrors);
        Assert.AreEqual(DiagnosticId.ELF_ERR_InvalidSectionEntrySize, reader.Diagnostics.Messages[0].Id);
    }

    [TestMethod]
    public void ExtendedProgramCountCannotResolveToZero()
    {
        var data = Sample();
        data.AsSpan(32, 8).Clear();
        data[56] = data[57] = 0xff;
        // The first section's sh_info is zero. It must not bypass the missing e_phoff check.
        Reject(data);
    }

    [TestMethod]
    public void InvalidRelTable()
    {
        var data = Sample();
        data[Rela + 4] = (byte)ElfSectionType.Relocation;
        data[Rela + 56] = 16;
        data[Rela + 32] = 17;
        Reject(data);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(Rela + 32), 0x40000000);
        Reject(data);
    }

    [TestMethod]
    [DataRow(ElfArch.I386, ElfEncoding.Msb, 65535)]
    [DataRow(ElfArch.X86_64, ElfEncoding.Lsb, 65536)]
    public void ExtendedProgramCountRoundTrips(ElfArch arch, ElfEncoding encoding, int count)
    {
        var elf = new ElfFile(arch) { Encoding = encoding };
        for (int i = 0; i < count; i++) elf.Segments.Add(new ElfSegment());
        elf.Add(new ElfSectionHeaderTable());
        using var output = new MemoryStream();
        elf.Write(output);
        var bytes = output.ToArray();
        int offset = arch == ElfArch.I386 ? 44 : 56;
        Assert.AreEqual(ushort.MaxValue, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset)));
        var result = ElfFile.Read(new MemoryStream(bytes));
        Assert.AreEqual(count, result.Segments.Count);
        Assert.AreEqual((uint)count, result.Layout.ProgramHeaderCount);
        Assert.IsTrue(result.Sections[0].Info.IsEmpty);
    }

    [TestMethod]
    public void ExtendedCounts()
    {
        var data = Sample();
        data[60] = 0;
        data[SectionHeaders + 32] = 31;
        data[62] = data[63] = 0xff;
        data[SectionHeaders + 40] = 30;
        data[56] = data[57] = 0xff;
        data[SectionHeaders + 44] = 13;
        var elf = ElfFile.Read(new MemoryStream(data));
        Assert.AreEqual(31, elf.Sections.Count);
        Assert.AreEqual(13, elf.Segments.Count);
        Assert.AreEqual(".dynsym", elf.Sections[6].Name.Value);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(SectionHeaders + 32), int.MaxValue);
        Reject(data);
        data.AsSpan(40, 8).Clear();
        data.AsSpan(60, 4).Clear();
        Reject(data);
    }

    [TestMethod]
    [DataRow(0x338, -1)]
    [DataRow(0x33c, -1)]
    [DataRow(0x390, 0)]
    [DataRow(0x390, 15)]
    public void InvalidNote(int offset, int value)
    {
        var data = Sample();
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);
        Reject(data);
    }

    [TestMethod]
    [DataRow(4, false)]
    [DataRow(4, true)]
    [DataRow(8, false)]
    [DataRow(8, true)]
    public void NoteNamesAlignmentAndPadding(int alignment, bool useSubStream)
    {
        var bytes = Sample();
        // Two distinct note owners: no name (namesz=0) and an empty string (namesz=1).
        // The 8-byte layout and descriptors match llvm-readelf -n on llvm-mc output.
        var notes = alignment == 8
            ? Convert.FromHexString("00000000 01000000 07000000 fe0fdcba 7f555555 55555555 01000000 04000000 08000000 00111111 2a000000 33333333".Replace(" ", ""))
            : Convert.FromHexString("00000000 01000000 07000000 7f555555 01000000 04000000 08000000 00111111 2a000000".Replace(" ", ""));
        notes.CopyTo(bytes, 0x338);
        var header = SectionHeaders + 2 * 64;
        bytes[header + 32] = (byte)notes.Length;
        bytes[header + 48] = (byte)alignment;
        var elf = ElfFile.Read(bytes, new ElfReaderOptions { UseSubStream = useSubStream });
        var table = (ElfNoteTable)elf.Sections[2];
        Assert.AreEqual(2, table.Entries.Count);
        Assert.AreEqual(0x7f, ((ElfCustomNote)table.Entries[0]).Descriptor!.ReadByte());
        Assert.AreEqual(42, ((ElfCustomNote)table.Entries[1]).Descriptor!.ReadByte());
        using var output = new MemoryStream();
        elf.Write(output);
        ByteArrayAssert.AreEqual(bytes, output.ToArray());
        bytes[header + 32]--;
        Reject(bytes);
    }

    [TestMethod]
    public void ExtendedSectionHeaderStrideRoundTrips()
    {
        var input = Sample();
        using var extended = new MemoryStream();
        input[58] = 72;
        extended.Write(input.AsSpan(0, SectionHeaders));
        for (int i = 0; i < 31; i++)
        {
            extended.Write(input.AsSpan(SectionHeaders + i * 64, 64));
            extended.Write(BitConverter.GetBytes((long)i));
        }
        extended.Position = 0;
        var elf = ElfFile.Read(extended);
        using var output = new MemoryStream();
        elf.Write(output);
        CollectionAssert.AreEqual(extended.ToArray(), output.ToArray());
    }

    [TestMethod]
    public void OverlappingSections()
    {
        var data = Sample();
        // Move .rela.dyn into .dynsym without changing either table's stride.
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(Rela + 24), 0x3d8);
        Reject(data);
    }

    [TestMethod]
    [DataRow(ElfEncoding.Lsb)]
    [DataRow(ElfEncoding.Msb)]
    public void SymbolAndRelocationWidths(ElfEncoding encoding)
    {
        var elf = new ElfFile(ElfArch.I386) { Encoding = encoding };
        var strings = new ElfStringTable();
        strings.GetOrCreateString(new string('x', 65536));
        var symbols = new ElfSymbolTable(false) { Link = strings };
        symbols.Entries.Add(new ElfSymbol { Name = "large-index", Bind = ElfSymbolBind.Global });
        elf.Add(strings);
        elf.Add(symbols);
        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());
        using var output = new MemoryStream();
        elf.Write(output);
        output.Position = 0;
        var entry = ElfFile.Read(output).Sections.OfType<ElfSymbolTable>().Single().Entries[1];
        Assert.AreEqual(65538u, entry.Name.Index);
        Assert.AreEqual("large-index", entry.Name.Value);

        elf = new ElfFile(ElfArch.X86_64) { Encoding = encoding };
        strings = new ElfStringTable();
        symbols = new ElfSymbolTable(false) { Link = strings };
        var relocations = new ElfRelocationTable(false) { Link = symbols, Name = ".rel" };
        relocations.Entries.Add(new ElfRelocation(0x1_0000_0040, new ElfRelocationType(elf.Arch, 1), 0, 0));
        elf.Add(strings);
        elf.Add(symbols);
        elf.Add(relocations);
        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());
        output.SetLength(0);
        elf.Write(output);
        output.Position = 0;
        var relocation = ElfFile.Read(output).Sections.OfType<ElfRelocationTable>().Single().Entries.Single();
        Assert.AreEqual(0x1_0000_0040UL, relocation.Offset);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ManyAlignedSectionsAndGapsRoundTrip(bool useSubStream)
    {
        var elf = new ElfFile(ElfArch.X86_64);
        for (int i = 0; i < 2048; i++)
        {
            var section = new ElfStreamSection(ElfSectionType.ProgBits, new MemoryStream([(byte)i])) { FileAlignment = 16 };
            elf.Add(section);
            if (i % 16 == 0) elf.Segments.Add(new ElfSegment { Type = ElfSegmentTypeCore.Load, Range = section, SizeInMemory = 1 });
        }
        elf.Add(new ElfSectionHeaderTable());
        using var output = new MemoryStream();
        elf.Write(output);
        var bytes = output.ToArray();
        // Non-zero alignment bytes are part of the image, not disposable zero fill.
        for (int i = 2; i < elf.Sections.Count; i++) bytes[(int)elf.Sections[i].Position - 1] = (byte)i;
        var copy = ElfFile.Read(bytes, new ElfReaderOptions { UseSubStream = useSubStream });
        Assert.IsTrue(copy.Content.OfType<ElfStreamContentData>().Count() >= 2047);
        for (int i = 0; i < copy.Content.Count; i++)
        {
            Assert.AreEqual(i, copy.Content[i].Index);
            Assert.AreSame(copy, copy.Content[i].Parent);
        }
        for (int i = 0; i < copy.Segments.Count; i++)
        {
            var range = copy.Segments[i].Range;
            Assert.AreSame(copy.Sections[i * 16 + 1], range.BeginContent);
            Assert.AreSame(range.BeginContent, range.EndContent);
        }
        output.SetLength(0);
        copy.Write(output);
        ByteArrayAssert.AreEqual(bytes, output.ToArray());
    }

    [TestMethod]
    public void SegmentRangesUseFileDataRatherThanNobits()
    {
        var data = Sample();
        // .bss has a conceptual offset; it must never own .data's file bytes.
        var bss = SectionHeaders + 26 * 64;
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(bss + 24), 0x2ff0);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(bss + 32), 0x200);
        var elf = ElfFile.Read(data);
        foreach (var segment in elf.Segments.Where(s => s.Size > 0))
        {
            Assert.IsFalse(segment.Range.BeginContent is ElfNoBitsSection);
            Assert.IsFalse(segment.Range.EndContent is ElfNoBitsSection);
        }
        using var output = new MemoryStream();
        elf.Write(output);
        ByteArrayAssert.AreEqual(data, output.ToArray());
    }

    [TestMethod]
    public void EmptySectionCanShareTheNextSectionsOffset()
    {
        var data = Sample();
        // Like Clang's empty .llvm_addrsig sharing .strtab's file offset
        // despite coming later in the section header table.
        var comment = SectionHeaders + 27 * 64;
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(comment + 24), 0x3000);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(comment + 32), 0);
        var elf = ElfFile.Read(new MemoryStream(data));
        using var output = new MemoryStream();
        elf.Write(output);
        ByteArrayAssert.AreEqual(data, output.ToArray());
    }

    [TestMethod]
    public void InvalidSymbolAndNameIndices()
    {
        var data = Sample();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x550 + 12), 7); // .dynsym count is 7
        Reject(data);
        data = Sample();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(DynSym), uint.MaxValue);
        Reject(data);
        data = Sample();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x3d8 + 24 + 6), ushort.MaxValue);
        Reject(data); // SHN_XINDEX without a companion table
    }

    [TestMethod]
    [DataRow(ElfArch.I386, ElfEncoding.Lsb)]
    [DataRow(ElfArch.I386, ElfEncoding.Msb)]
    [DataRow(ElfArch.X86_64, ElfEncoding.Lsb)]
    [DataRow(ElfArch.X86_64, ElfEncoding.Msb)]
    public void SymbolVisibilityPreservesProcessorBits(ElfArch arch, ElfEncoding encoding)
    {
        var elf = new ElfFile(arch) { Encoding = encoding };
        var strings = new ElfStringTable();
        var symbols = new ElfSymbolTable(false) { Link = strings };
        symbols.Entries.Add(new ElfSymbol { Name = "test", Bind = ElfSymbolBind.Global });
        elf.Add(strings);
        elf.Add(symbols);
        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());
        using var output = new MemoryStream();
        elf.Write(output);
        var bytes = output.ToArray();
        // st_other as emitted by llvm-mc for .variant_pcs and .variant_cc.
        int other = (int)symbols.Position + (arch == ElfArch.I386 ? 16 + 13 : 24 + 5);
        bytes[other] = 0x80;
        var copy = ElfFile.Read(bytes);
        var table = copy.Sections.OfType<ElfSymbolTable>().Single();
        var symbol = table.Entries[1];
        Assert.AreEqual(ElfSymbolVisibility.Default, symbol.Visibility);
        output.SetLength(0);
        copy.Write(output);
        ByteArrayAssert.AreEqual(bytes, output.ToArray());

        symbol.Visibility = ElfSymbolVisibility.Hidden;
        table.Entries[1] = symbol;
        output.SetLength(0);
        copy.Write(output);
        bytes[other] = 0x82;
        ByteArrayAssert.AreEqual(bytes, output.ToArray());
    }

    [TestMethod]
    public void PreservesFullWidthSectionFlags()
    {
        var bytes = Sample();
        bytes[DynSym + 15] = 0x81;
        var elf = ElfFile.Read(bytes);
        elf.Sections[6].Flags |= ElfSectionFlags.Write;
        using var output = new MemoryStream();
        elf.Write(output);
        bytes[DynSym + 8] |= 1;
        ByteArrayAssert.AreEqual(bytes, output.ToArray());
    }

    [TestMethod]
    public void SectionsWithoutANameTableRoundTrip()
    {
        var bytes = Sample();
        bytes.AsSpan(62, 2).Clear();
        for (int i = SectionHeaders; i < bytes.Length; i += 64) bytes.AsSpan(i, 4).Clear();
        Assert.IsTrue(ElfFile.TryRead(bytes, out var elf, out var diagnostics));
        Assert.IsNull(elf.SectionHeaderStringTable);
        Assert.IsFalse(diagnostics!.Messages.Any(d => d.Id == DiagnosticId.ELF_ERR_InvalidStringIndexMissingStringHeaderTable));
        using var output = new MemoryStream();
        elf.Write(output);
        ByteArrayAssert.AreEqual(bytes, output.ToArray());

        bytes[DynSym] = 1;
        Reject(bytes);
    }

    [TestMethod]
    [DataRow(0x3d8, 1)] // STN_UNDEF must be empty
    [DataRow(0x3d8 + 5, 128)]
    [DataRow(0x3d8 + 24 + 4, 2)] // local after first nonlocal index
    [DataRow(DynSym + 44, 2)] // sh_info includes a global symbol
    [DataRow(DynSym + 44, 8)] // sh_info exceeds symbol count
    public void InvalidSymbolTable(int offset, int value)
    {
        var bytes = Sample();
        bytes[offset] = (byte)value;
        Reject(bytes);
        Assert.IsFalse(ElfFile.TryRead(bytes, out _, out _, new ElfReaderOptions { ReadMode = ElfReadMode.MetadataAndDynamicSymbols }));
    }

    [TestMethod]
    public void ExtendedIndicesHaveOneWordPerSymbol()
    {
        var bytes = Sample();
        // Reuse .comment's storage for a seven-word SHT_SYMTAB_SHNDX, all SHN_UNDEF.
        var header = bytes.AsSpan(SectionHeaders + 27 * 64, 64);
        header[4] = (byte)ElfSectionType.SymbolTableSectionHeaderIndices;
        header[8] = 0;
        header[32] = 7 * 4;
        header[40] = 6;
        header[48] = header[56] = 4;
        bytes.AsSpan(0x3010, 7 * 4).Clear();
        var elf = ElfFile.Read(bytes);
        using var output = new MemoryStream();
        elf.Write(output);
        ByteArrayAssert.AreEqual(bytes, output.ToArray());
        header[32] = 6 * 4;
        Reject(bytes);
        header[32] = 8 * 4;
        Reject(bytes);
    }

    [TestMethod]
    public void OnePastLastRelocationSymbol()
    {
        var elf = LoadElf("helloworld");
        var table = elf.Sections.OfType<ElfRelocationTable>().First();
        var symbolCount = ((ElfSymbolTable)table.Link.Section!).Entries.Count;
        var relocation = table.Entries[0];
        relocation.SymbolIndex = (uint)symbolCount;
        table.Entries[0] = relocation;
        var diagnostics = new DiagnosticBag();
        elf.Verify(diagnostics);
        Assert.IsTrue(diagnostics.Messages.Any(m => m.Id == DiagnosticId.ELF_ERR_InvalidRelocationSymbolIndex));
    }
}

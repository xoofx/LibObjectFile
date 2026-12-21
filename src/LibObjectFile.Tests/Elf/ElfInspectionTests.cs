// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using LibObjectFile.Elf;

namespace LibObjectFile.Tests.Elf;

[TestClass]
public class ElfInspectionTests : ElfTestBase
{
    private const int Dynamic = 0x180;
    private const int Strings = 0x240;
    private const int Interpreter = 0x140;
    private const int DynamicHeader = 64 + 56;
    private const int InterpHeader = 64 + 2 * 56;
    private const int StackHeader = 64 + 3 * 56;
    private const int BaseAddress = 0x400000;

    // Independent wire-format fixture, without using the library's encoder or section model.
    private static byte[] Image(bool is32 = false, bool bigEndian = false)
    {
        var data = new byte[0x300];
        var word = is32 ? 4 : 8;
        var header = is32 ? 52 : 64;
        var stride = is32 ? 32 : 56;
        void Put(int offset, int width, ulong value)
        {
            for (int i = 0; i < width; i++)
                data[offset + (bigEndian ? width - 1 - i : i)] = (byte)(value >> (8 * i));
        }

        "\u007fELF"u8.CopyTo(data);
        data[4] = (byte)(is32 ? 1 : 2);
        data[5] = (byte)(bigEndian ? 2 : 1);
        data[6] = 1;
        Put(16, 2, 3);
        Put(18, 2, is32 ? 3u : 62u);
        Put(20, 4, 1);
        Put(24 + word, word, (ulong)header);
        Put(header - 12, 2, (ulong)header);
        Put(header - 10, 2, (ulong)stride);
        Put(header - 8, 2, 4);

        void Segment(int index, uint type, int offset, int size, int memorySize, int flags)
        {
            int p = header + stride * index;
            Put(p, 4, type);
            Put(p + (is32 ? 24 : 4), 4, (ulong)flags);
            Put(p + word, word, (ulong)offset);
            Put(p + 2 * word, word, (ulong)(BaseAddress + offset));
            Put(p + 4 * word, word, (ulong)size);
            Put(p + 5 * word, word, (ulong)memorySize);
            Put(p + stride - word, word, 1);
        }

        var path = "/lib/ld-musl-x86_64.so.1\0"u8;
        path.CopyTo(data.AsSpan(Interpreter));
        var strings = "\0liba.so\0libb.so\0self.so\0/old\0$new\0"u8;
        strings.CopyTo(data.AsSpan(Strings));
        Segment(0, 1, 0, data.Length, data.Length + 16, 4);
        Segment(1, 2, Dynamic, 22 * word, 22 * word, 6);
        Segment(2, 3, Interpreter, path.Length, path.Length, 4);
        Segment(3, 0x6474e551, 0, 0, 0, 6);

        var cursor = Dynamic;
        void Tag(uint tag, ulong value)
        {
            Put(cursor, word, tag);
            Put(cursor + word, word, value);
            cursor += 2 * word;
        }
        Tag(1, 1);
        Tag(1, 9);
        Tag(5, BaseAddress + Strings);
        Tag(10, (ulong)strings.Length);
        Tag(14, 17);
        Tag(15, 25);
        Tag(29, 30);
        Tag(30, 8);
        Tag(0x6ffffffb, 0x08000001);
        Tag(0, 0);
        Tag(1, 999); // ignored padding after DT_NULL
        return data;
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void SectionlessImage(bool is32, bool bigEndian)
    {
        var data = Image(is32, bigEndian);
        using var stream = new MemoryStream(data);
        var elf = ElfFile.Read(stream);
        Assert.IsTrue(stream.CanRead);
        Assert.AreEqual(0, elf.Sections.Count);
        Assert.IsTrue(elf.TryGetInterpreter(out var path));
        Assert.AreEqual("/lib/ld-musl-x86_64.so.1", path);
        var info = elf.DynamicInfo;
        Assert.IsNotNull(info);
        Assert.AreEqual(10, info.Entries.Count);
        using var printed = new StringWriter();
        ElfPrinter.PrintDynamicSections(elf, printed);
        StringAssert.Contains(printed.ToString(), "Shared library: [liba.so]");
        CollectionAssert.AreEqual(new[] { "liba.so", "libb.so" }, info.NeededLibraries.ToArray());
        Assert.AreEqual("self.so", info.Soname);
        Assert.AreEqual("/old", info.RPath);
        Assert.AreEqual("$new", info.RunPath);
        Assert.AreEqual(8UL, info.Flags);
        Assert.AreEqual(0x08000001UL, info.Flags1);
        Assert.AreEqual(ElfSegmentType.GnuStack, elf.Segments[3].Type);
        Assert.AreEqual("GNU_STACK", elf.Segments[3].Type.ToString());
        Assert.IsTrue(elf.TryMapVirtualAddressToFileOffset(BaseAddress + Strings, 35, out var offset));
        Assert.AreEqual((ulong)Strings, offset);
        Assert.IsTrue(elf.TryMapVirtualAddressToFileOffset(BaseAddress + 0x300, 0, out _));
        Assert.IsFalse(elf.TryMapVirtualAddressToFileOffset(BaseAddress + 0x300, 1, out _));
        Assert.IsFalse(elf.TryMapVirtualAddressToFileOffset(BaseAddress - 1, 1, out _));
        Assert.IsFalse(elf.TryMapVirtualAddressToFileOffset(BaseAddress + 1, ulong.MaxValue, out _));
        Assert.IsFalse(elf.TryMapVirtualAddressToFileOffset(ulong.MaxValue, 1, out _));
        using var output = new MemoryStream();
        elf.Write(output);
        CollectionAssert.AreEqual(data, output.ToArray());
    }

    [TestMethod]
    [DataRow(StackHeader, 2)]
    [DataRow(StackHeader, 3)]
    [DataRow(DynamicHeader + 32, 0)]
    [DataRow(DynamicHeader + 32, 175)]
    [DataRow(DynamicHeader + 32, 144)] // DT_NULL outside segment
    [DataRow(Dynamic + 8, 35)] // offset equal to DT_STRSZ
    [DataRow(Dynamic + 8, -1)]
    [DataRow(Dynamic + 32, 12)] // missing DT_STRTAB
    [DataRow(Dynamic + 40, -1)]
    [DataRow(Dynamic + 40, BaseAddress + 0x2ff)]
    [DataRow(Dynamic + 48, 12)] // missing DT_STRSZ
    [DataRow(Dynamic + 56, 0)]
    [DataRow(Dynamic + 56, -1)]
    [DataRow(Dynamic + 64, 5)] // ambiguous DT_STRTAB
    [DataRow(InterpHeader + 32, 0)]
    [DataRow(InterpHeader + 32, 1)]
    [DataRow(InterpHeader + 32, 24)] // missing terminator
    [DataRow(Interpreter, 0)]
    [DataRow(Strings, 1)]
    [DataRow(Strings + 34, 1)]
    public void InvalidLoaderMetadata(int offset, int value)
    {
        var data = Image();
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(offset), value);
        foreach (var mode in Enum.GetValues<ElfReadMode>())
        {
            Assert.IsFalse(ElfFile.TryRead(data, out _, out var diagnostics, new ElfReaderOptions { ReadMode = mode }));
            Assert.IsTrue(diagnostics.HasErrors);
        }
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public void RejectTruncatedOrMisalignedTables(bool is32, bool bigEndian)
    {
        var data = Image(is32, bigEndian);
        int size = is32 ? 52 : 64;
        int word = is32 ? 4 : 8;
        int stride = is32 ? 32 : 56;
        foreach (var length in new[] { size - 1, size + 4 * stride - 1, data.Length - 1 })
        {
            Assert.IsFalse(ElfFile.TryRead(data.AsMemory(0, length), out _, out var diagnostics));
            Assert.IsTrue(diagnostics.HasErrors);
        }
        data[size + stride + 4 * word + (bigEndian ? word - 1 : 0)]--;
        Assert.IsFalse(ElfFile.TryRead(data, out _, out var errors));
        Assert.IsTrue(errors.HasErrors);
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(0, 8)]
    [DataRow(1, 0)]
    [DataRow(1, 8)]
    public void PartialLoadConflictsAreNotFileBacked(int order, int size)
    {
        var data = Image();
        data.AsSpan(64, 56).CopyTo(data.AsSpan(StackHeader));
        // A second load overlaps just the middle of DT_STRTAB with BSS or different bytes.
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(StackHeader + 16), BaseAddress + Strings + 4);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(StackHeader + 32), size);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(StackHeader + 40), 8);
        if (order != 0)
        {
            var temp = data.AsSpan(64, 56).ToArray();
            data.AsSpan(StackHeader, 56).CopyTo(data.AsSpan(64));
            temp.CopyTo(data.AsSpan(StackHeader));
        }
        foreach (var mode in Enum.GetValues<ElfReadMode>())
        {
            Assert.IsFalse(ElfFile.TryRead(data, out _, out var diagnostics, new ElfReaderOptions { ReadMode = mode }));
            Assert.IsTrue(diagnostics.HasErrors);
        }
    }

    [TestMethod]
    public void EquivalentPartialMappingsAreAllowed()
    {
        var elf = ElfFile.Read(Image());
        var segment = elf.Segments[3];
        segment.Type = ElfSegmentTypeCore.Load;
        segment.Position = Strings + 2;
        segment.VirtualAddress = BaseAddress + segment.Position;
        segment.Size = segment.SizeInMemory = 6;
        Assert.IsTrue(elf.TryMapVirtualAddressToFileOffset(BaseAddress + Strings, 35, out var offset));
        Assert.AreEqual((ulong)Strings, offset);
        segment.SizeInMemory++;
        Assert.IsFalse(elf.TryMapVirtualAddressToFileOffset(BaseAddress + Strings, 35, out offset));
        Assert.AreEqual(0UL, offset);
    }

    [TestMethod]
    [DataRow(1, 0)] // p_align = 0 on a non-empty segment
    [DataRow(3, 144)] // nonzero p_offset on an empty segment
    public void PreservesSegmentFields(int index, int value)
    {
        var bytes = Image();
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(64 + index * 56 + (index == 1 ? 48 : 8)), value);
        var elf = ElfFile.Read(bytes);
        using var output = new MemoryStream();
        elf.Write(output);
        ByteArrayAssert.AreEqual(bytes, output.ToArray());
    }

    [TestMethod]
    public void SegmentFlagsIncludeReadPermission()
    {
        var flags = new ElfSegmentFlags(ElfSegmentFlagsCore.Executable | ElfSegmentFlagsCore.Readable);
        StringAssert.Contains(flags.ToString(), "Readable");
    }

    [TestMethod]
    public void AmbiguousAddressMapping()
    {
        var data = Image();
        data.AsSpan(64, 56).CopyTo(data.AsSpan(StackHeader));
        // A second PT_LOAD maps the same virtual bytes to a different file range.
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(StackHeader + 8), 1);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(StackHeader + 32), data.Length - 1);
        Assert.IsFalse(ElfFile.TryRead(data, out _, out var diagnostics));
        Assert.IsTrue(diagnostics.HasErrors);
    }

    [TestMethod]
    public void AllTruncatedSectionlessPrefixesFail()
    {
        foreach (var is32 in new[] { false, true })
        {
            var data = Image(is32);
            for (int length = 0; length < data.Length; length++)
            {
                Assert.IsFalse(ElfFile.TryRead(data.AsMemory(0, length), out _, out var diagnostics));
                Assert.IsTrue(diagnostics.HasErrors);
            }
        }
    }

    [TestMethod]
    public void StrictDynamicStringsAndTagWidths()
    {
        var data = Image();
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(Dynamic + 8), 0x1_0000_0001);
        Assert.IsFalse(ElfFile.TryRead(data, out _, out _));
        data = Image();
        // An unknown 64-bit tag must not alias DT_NULL or DT_NEEDED through a 32-bit cast.
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(Dynamic), 0x1_0000_0001);
        var info = ElfFile.Read(data).DynamicInfo;
        Assert.IsNotNull(info);
        Assert.AreEqual("libb.so", info.NeededLibraries.Single());
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(Dynamic + 144), 0x1_0000_0000);
        Assert.IsFalse(ElfFile.TryRead(data, out _, out _));
    }

    [TestMethod]
    public void AuxiliaryAndFilterNamesSurviveStreamClosure()
    {
        var data = Image();
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(Dynamic), 0x7ffffffd);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(Dynamic + 16), 0x7fffffff);
        ElfFile elf;
        using (var stream = new MemoryStream(data))
        {
            elf = ElfFile.Read(stream, new ElfReaderOptions { UseSubStream = true });
        }
        var info = elf.DynamicInfo;
        Assert.IsNotNull(info);
        Assert.AreEqual(0, info.NeededLibraries.Count);
        Assert.IsTrue(info.TryGetString(info.Entries[0], out var auxiliary));
        Assert.AreEqual("liba.so", auxiliary);
        Assert.IsTrue(info.TryGetString(info.Entries[1], out var filter));
        Assert.AreEqual("libb.so", filter);
    }

    [TestMethod]
    public void SectionFallbackValidatesNamesAndTerminator()
    {
        var data = File.ReadAllBytes(GetFile("helloworld"));
        data[64 + 6 * 56] = 0; // PT_NULL in place of PT_DYNAMIC
        foreach (var mode in Enum.GetValues<ElfReadMode>())
        {
            var options = new ElfReaderOptions { ReadMode = mode };
            Assert.AreEqual("libc.so.6", ElfFile.Read(data, options).DynamicInfo!.NeededLibraries.Single());
            var invalid = data.ToArray();
            invalid[0x2dc8 + 8] = 141;
            Assert.IsFalse(ElfFile.TryRead(invalid, out _, out _, options));
            invalid = data.ToArray();
            // The final five records are DT_NULL, including padding.
            for (int i = 26; i < 31; i++) invalid[0x2dc8 + i * 16] = 12;
            Assert.IsFalse(ElfFile.TryRead(invalid, out _, out _, options));
        }
    }

    [TestMethod]
    public void SectionAccessorsStopAtFirstNull()
    {
        var table = new ElfDynamicLinkingTable { Link = new ElfStringTable() };
        var strings = table.StringTable!;
        table.Entries.Add(new() { Tag = 14, Value = strings.GetOrCreateString("x.so") });
        table.Entries.Add(new() { Tag = 15, Value = strings.GetOrCreateString("/old") });
        table.Entries.Add(new() { Tag = 29, Value = strings.GetOrCreateString("/new") });
        table.Entries.Add(new() { Tag = 30, Value = 0 });
        table.Entries.Add(default);
        table.Entries.Add(new() { Tag = 0x6ffffffb, Value = 1 });
        table.AddNeededLibrary("other.so");
        Assert.IsTrue(table.TryGetSoname(out var name));
        Assert.AreEqual("x.so", name);
        Assert.IsTrue(table.TryGetRPath(out var rpath));
        Assert.AreEqual("/old", rpath);
        Assert.IsTrue(table.TryGetRunPath(out var runpath));
        Assert.AreEqual("/new", runpath);
        Assert.IsTrue(table.TryGetFlags(out var flags));
        Assert.AreEqual(0UL, flags);
        Assert.IsFalse(table.TryGetFlags1(out _));
        Assert.AreEqual("other.so", table.GetNeededLibraries().Single());
    }

    [TestMethod]
    public void EditableTableRequiresATerminatorWhenWriting()
    {
        var elf = new ElfFile(ElfArch.X86_64);
        var strings = new ElfStringTable();
        var table = new ElfDynamicLinkingTable { Link = strings };
        elf.Add(strings);
        elf.Add(table);
        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());
        table.AddNeededLibrary("other.so");
        using var output = new MemoryStream();
        Assert.ThrowsExactly<InvalidDataException>(() => table.Write(output));
        Assert.IsFalse(elf.TryWrite(output, out var diagnostics));
        Assert.IsTrue(diagnostics.HasErrors);
        Assert.AreEqual(0L, output.Length);
        table.Entries.Add(default);
        elf.Write(output);
        Assert.AreEqual("other.so", ElfFile.Read(output).DynamicInfo!.NeededLibraries.Single());
    }

    [TestMethod]
    public void PreferProgramHeadersToDifferentSection()
    {
        var data = File.ReadAllBytes(GetFile("helloworld"));
        var copy = data.Length;
        Array.Resize(ref data, copy + 0x1f0);
        data.AsSpan(0x2dc8, 0x1f0).CopyTo(data.AsSpan(copy));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(0x36a0 + 23 * 64 + 24), copy);
        data[copy + 8] = 0x22; // .dynstr "puts" instead of "libc.so.6"
        var elf = ElfFile.Read(new MemoryStream(data));
        Assert.AreEqual("puts", elf.Sections.OfType<ElfDynamicLinkingTable>().Single().GetNeededLibraries().Single());
        Assert.IsNotNull(elf.DynamicInfo);
        Assert.AreEqual("libc.so.6", elf.DynamicInfo.NeededLibraries.Single());
        Assert.AreEqual("/lib64/ld-linux-x86-64.so.2", elf.Interpreter);
        Assert.AreEqual(8UL, elf.DynamicInfo.Flags);
        Assert.AreEqual(0x08000001UL, elf.DynamicInfo.Flags1);
        Assert.IsTrue(elf.Segments.Any(s => s.Type == ElfSegmentType.GnuRelRo));
        Assert.IsTrue(elf.Segments.Any(s => s.Type == ElfSegmentType.GnuEhFrame));
        Assert.IsTrue(elf.Segments.Any(s => s.Type == ElfSegmentType.GnuProperty));
        // A usable SHT_DYNAMIC must not mask a broken PT_DYNAMIC.
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x2dc8 + 8 * 16 + 8), ulong.MaxValue);
        Assert.IsFalse(ElfFile.TryRead(data, out _, out _));
    }

    [TestMethod]
    public void SharedLibraryAndStaticObject()
    {
        // Expected names and order from llvm-readelf -d Elf/libstdc++.so.
        var elf = LoadElf("libstdc++.so");
        Assert.IsFalse(elf.TryGetInterpreter(out _));
        var info = elf.DynamicInfo;
        Assert.IsNotNull(info);
        Assert.AreEqual("libstdc++.so.6", info.Soname);
        CollectionAssert.AreEqual(new[] { "libm.so.6", "libc.so.6", "ld-linux-x86-64.so.2", "libgcc_s.so.1" }, info.NeededLibraries.ToArray());
        Assert.IsNull(info.RunPath);
        Assert.IsNull(info.Flags);
        Assert.IsNull(LoadElf("small_debug.o").DynamicInfo);
    }
}

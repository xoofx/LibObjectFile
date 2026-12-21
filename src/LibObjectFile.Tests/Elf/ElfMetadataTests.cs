// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using LibObjectFile.Elf;
using LibObjectFile.IO;

namespace LibObjectFile.Tests.Elf;

[TestClass]
public class ElfMetadataTests : ElfTestBase
{
    [TestMethod]
    [DataRow(ElfReadMode.MetadataOnly)]
    [DataRow(ElfReadMode.MetadataAndDynamicSymbols)]
    public void MetadataMatchesFullRead(ElfReadMode mode)
    {
        var full = LoadElf("libstdc++.so", out var data);
        using var stream = new CountingStream(data);
        var elf = ElfFile.Read(stream, new ElfReaderOptions { ReadMode = mode });
        Assert.AreEqual(mode, elf.ReadMode);
        Assert.AreEqual(full.Sections.Count, elf.Sections.Count);
        Assert.AreEqual(full.Segments.Count, elf.Segments.Count);
        Assert.AreEqual(full.DynamicInfo!.Soname, elf.DynamicInfo!.Soname);
        CollectionAssert.AreEqual(full.DynamicInfo.NeededLibraries.ToArray(), elf.DynamicInfo.NeededLibraries.ToArray());
        Assert.IsFalse(elf.Content.OfType<ElfStreamContentData>().Any());
        Assert.IsTrue(elf.Segments.All(segment => segment.Range.IsEmpty));
        Assert.IsTrue(elf.Sections.OfType<ElfRelocationTable>().All(table => table.Entries.Count == 0));
        Assert.IsTrue(elf.Sections.OfType<ElfNoteTable>().All(table => table.Entries.Count == 0));
        var symbols = elf.Sections.OfType<ElfSymbolTable>().Single(table => table.Type == ElfSectionType.DynamicLinkerSymbolTable);
        if (mode == ElfReadMode.MetadataOnly)
        {
            Assert.AreEqual(0, symbols.Entries.Count);
            Assert.IsLessThan(32768L, stream.BytesRead);
        }
        else
        {
            var expected = full.Sections.OfType<ElfSymbolTable>().Single(table => table.Type == ElfSectionType.DynamicLinkerSymbolTable);
            Assert.AreEqual(expected.Entries.Count, symbols.Entries.Count);
            for (int i = 0; i < symbols.Entries.Count; i++)
            {
                Assert.AreEqual(expected.Entries[i].Name, symbols.Entries[i].Name);
                Assert.AreEqual(expected.Entries[i].Value, symbols.Entries[i].Value);
            }
        }
        using var output = new MemoryStream();
        Assert.IsFalse(elf.TryWrite(output, out var diagnostics));
        Assert.IsTrue(diagnostics.HasErrors);
        Assert.AreEqual(0L, output.Length);
    }

    [TestMethod]
    public void SkipsOnlyUnrequestedBodies()
    {
        var data = File.ReadAllBytes(GetFile("helloworld"));
        data[0x338] = 0xff; // invalid note name size
        Assert.IsFalse(ElfFile.TryRead(data, out _, out _));
        var metadata = ElfFile.Read(data, new ElfReaderOptions { ReadMode = ElfReadMode.MetadataOnly });
        Assert.IsTrue(metadata.Sections.Single(s => s.Name.Value == ".text").IsContentSkipped);
        Assert.IsTrue(metadata.Sections.Single(s => s.Name.Value == ".symtab").IsContentSkipped);
        Assert.IsFalse(metadata.SectionHeaderStringTable!.IsContentSkipped);
        Assert.ThrowsExactly<InvalidOperationException>(() => metadata.AddNeededLibrary("other.so"));
        using var printed = new StringWriter();
        metadata.Print(printed);
        StringAssert.Contains(printed.ToString(), "Shared library: [libc.so.6]");
        Assert.IsFalse(printed.ToString().Contains("contains 0 entry", StringComparison.Ordinal));
        data[0x3d8 + 24] = 0xff; // invalid dynamic symbol name
        Assert.IsTrue(ElfFile.TryRead(data, out _, out _, new ElfReaderOptions { ReadMode = ElfReadMode.MetadataOnly }));
        Assert.IsFalse(ElfFile.TryRead(data, out _, out _, new ElfReaderOptions { ReadMode = ElfReadMode.MetadataAndDynamicSymbols }));
    }

    [TestMethod]
    [DataRow(ElfReadMode.Full)]
    [DataRow(ElfReadMode.MetadataOnly)]
    [DataRow(ElfReadMode.MetadataAndDynamicSymbols)]
    public void EmbeddedImageHonorsSliceBoundaries(ElfReadMode mode)
    {
        var bytes = File.ReadAllBytes(GetFile("helloworld"));
        var padded = new byte[bytes.Length + 16];
        bytes.CopyTo(padded, 9);
        using var source = new MemoryStream(padded);
        using var slice = new SubStream(source, 9, bytes.Length);
        var options = new ElfReaderOptions { ReadMode = mode, UseSubStream = true };
        var file = ElfFile.Read(slice, options);
        Assert.AreEqual("libc.so.6", file.DynamicInfo!.NeededLibraries.Single());
        Assert.AreEqual("/lib64/ld-linux-x86-64.so.2", file.Interpreter);
        Assert.AreEqual(bytes.Length - 1L, slice.Seek(-1, SeekOrigin.End));
        Assert.AreEqual((int)bytes[^1], slice.ReadByte());
        Assert.AreEqual(-1, slice.ReadByte());

        using var truncated = new SubStream(source, 9, bytes.Length - 1);
        Assert.IsFalse(ElfFile.TryRead(truncated, out _, out var diagnostics, options));
        Assert.IsTrue(diagnostics.HasErrors);
    }

    [TestMethod]
    public void ArraySliceIsAnIndependentImage()
    {
        var bytes = File.ReadAllBytes(GetFile("helloworld"));
        var padded = new byte[bytes.Length + 15];
        bytes.CopyTo(padded, 9);
        var memory = padded.AsMemory(9, bytes.Length);
        var options = new ElfReaderOptions { ReadMode = ElfReadMode.MetadataOnly };
        Assert.IsTrue(ElfFile.TryRead(memory, out var elf, out _, options));
        Assert.AreEqual("libc.so.6", elf.DynamicInfo!.NeededLibraries.Single());
        Assert.AreEqual("/lib64/ld-linux-x86-64.so.2", elf.Interpreter);
        Assert.IsFalse(ElfFile.TryRead(memory[..^1], out _, out var diagnostics, options));
        Assert.IsTrue(diagnostics.HasErrors);
    }

    [TestMethod]
    public void LargeImageDoesNotCopyTrailingData()
    {
        var data = File.ReadAllBytes(GetFile("helloworld"));
        using var stream = new CountingStream(data, 180L << 20);
        var options = new ElfReaderOptions { ReadMode = ElfReadMode.MetadataOnly };
        ElfFile.Read(stream, options);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var elf = ElfFile.Read(stream, options);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual("libc.so.6", elf.DynamicInfo!.NeededLibraries.Single());
        Assert.IsLessThan(128 * 1024L, allocated);
        Assert.IsLessThan(32768L, stream.BytesRead);
    }

    private sealed class CountingStream(byte[] data, long? length = null) : MemoryStream(data)
    {
        public long BytesRead { get; private set; }
        public override long Length => length ?? base.Length;

        public override int Read(Span<byte> buffer)
        {
            var read = base.Read(buffer);
            BytesRead += read;
            return read;
        }
    }
}

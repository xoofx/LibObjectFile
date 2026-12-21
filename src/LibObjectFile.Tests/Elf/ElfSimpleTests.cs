// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using LibObjectFile.Diagnostics;
using LibObjectFile.Elf;
using VerifyMSTest;

namespace LibObjectFile.Tests.Elf;

[TestClass]
public class ElfSimpleTests : ElfTestBase
{
    [TestMethod]
    [DynamicData(nameof(GetLinuxBins))]
    public void TestLinuxFile(string file)
    {
        if (string.IsNullOrEmpty(file))
        {
            Assert.Inconclusive("This test can only run on Linux or on Windows with WSL");
            return;
        }

        using var stream = File.OpenRead(file);
        if (!ElfFile.IsElf(stream)) return;

        var elf = ElfFile.Read(stream);
        stream.Position = 0;
        var elfOriginal = ElfFile.Read(stream); // elfOriginal is not written back, so it's layout is not updated

        var originalBuffer = File.ReadAllBytes(file);

        var copyStream = new MemoryStream();
        elf.Write(copyStream);
        
        for (var i = 0; i < elfOriginal.Content.Count; i++)
        {
            var content = elf.Content[i];
            var contentOriginal = elfOriginal.Content[i];
            Assert.AreEqual(contentOriginal.Position, content.Position, $"Invalid position for content {content}");
            Assert.AreEqual(contentOriginal.Size, content.Size, $"Invalid size for content {content}");
        }
        
        for (var i = 0; i < elfOriginal.Segments.Count; i++)
        {
            var segment = elf.Segments[i];
            var segmentOriginal = elfOriginal.Segments[i];
            Assert.AreEqual(segmentOriginal.Position, segment.Position, $"Invalid position for segment {segment}");
            Assert.AreEqual(segmentOriginal.Size, segment.Size, $"Invalid size for segment {segment}");
        }
        
        ByteArrayAssert.AreEqual(originalBuffer, copyStream.ToArray());
    }

    [TestMethod]
    public void TestWriteFlushesOutputStream()
    {
        var elf = LoadElf("helloworld");
        using var output = new FlushTrackingStream();

        elf.Write(output);

        Assert.IsTrue(output.WasFlushed);
    }

    public static IEnumerable<object[]> GetLinuxBins()
    {
        var wslDirectory = @"\\wsl$\Ubuntu\usr\bin";
        if (OperatingSystem.IsLinux())
        {
            foreach (var file in Directory.EnumerateFiles(@"/usr/bin"))
            {
                yield return new object[] { file };
            }
        }
        else if (OperatingSystem.IsWindows() && Directory.Exists(wslDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(wslDirectory))
            {
                var fileInfo = new FileInfo(file);
                // Skip symbolic links as loading them will fail
                if ((fileInfo.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    yield return new object[] { file };
                }
            }
        }
        else
        {
            yield return new object[] { string.Empty };
        }
    }

    [TestMethod]
    public void TryReadThrows()
    {
        static void CheckInvalidLib(TestContext testContext, bool isReadOnly)
        {
            testContext.WriteLine($"TestThrows ReadOnly: {isReadOnly}");
            using var stream = File.OpenRead("TestFiles/cmnlib.b00");
            Assert.IsFalse(ElfFile.TryRead(stream, out var elf, out var diagnostics, new ElfReaderOptions() { UseSubStream = isReadOnly }));
            Assert.IsNotNull(elf);
            foreach (var message in diagnostics.Messages)
            {
                testContext.WriteLine(message.ToString());
            }

            Assert.AreEqual(3, diagnostics.Messages.Count, "Invalid number of error messages found");
            for (int i = 0; i < diagnostics.Messages.Count; i++)
            {
                Assert.AreEqual(DiagnosticId.ELF_ERR_InvalidSegmentRange, diagnostics.Messages[i].Id);
            }
        }

        CheckInvalidLib(this.TestContext, false);
        CheckInvalidLib(this.TestContext, true);
    }

    [TestMethod]
    public void TryReadFailed()
    {
        using var stream = File.OpenRead(typeof(ElfSimpleTests).Assembly.Location);

        Assert.IsFalse(ElfFile.TryRead(stream, out var elfObjectFile, out var diagnostics));
        Assert.IsTrue(diagnostics.HasErrors);
        Assert.AreEqual(1, diagnostics.Messages.Count);
        Assert.AreEqual(DiagnosticId.ELF_ERR_InvalidHeaderMagic, diagnostics.Messages[0].Id);
    }


    [TestMethod]
    public async Task SimpleEmptyWithDefaultSections()
    {
        var elf = new ElfFile(ElfArch.X86_64);
        elf.Add(new ElfSectionHeaderTable());
        await AssertReadElf(elf, "empty_default.elf");
    }

    [TestMethod]
    public async Task SimpleEmpty()
    {
        var elf = new ElfFile(ElfArch.X86_64);
        for (int i = elf.Content.Count - 1; i >= 1; i--)
        {
            elf.Content.RemoveAt(i);
        }
        await AssertReadElf(elf, "empty.elf");
    }

    [TestMethod]
    public async Task SimpleCodeSection()
    {
        var elf = new ElfFile(ElfArch.X86_64);

        var codeStream = new MemoryStream();
        codeStream.Write(Encoding.UTF8.GetBytes("This is a text"));
        codeStream.Position = 0;

        var codeSection = new ElfStreamSection(ElfSectionSpecialType.Text, codeStream);
        elf.Add(codeSection);
        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());

        await AssertReadElf(elf, "test.elf");
    }

    [TestMethod]
    public async Task TestBss()
    {
        var elf = new ElfFile(ElfArch.X86_64);

        var stream = new MemoryStream();
        stream.Write(new byte[] { 1, 2, 3, 4 });
        stream.Position = 0;

        var codeSection = elf.Add(new ElfStreamSection(ElfSectionSpecialType.Text, stream));
        var bssSection = elf.Add(new ElfStreamSection(ElfSectionSpecialType.Bss)
        {
            FileAlignment = 1024
        });

        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());

        var diagnostics = new DiagnosticBag();
        elf.UpdateLayout(diagnostics);
        Assert.IsFalse(diagnostics.HasErrors);

        Assert.AreEqual(1024U, bssSection.Position);

        await AssertReadElf(elf, "test_bss.elf");
    }

    [TestMethod]
    public async Task SimpleCodeSectionAndSymbolSection()
    {
        var elf = new ElfFile(ElfArch.X86_64);

        var codeStream = new MemoryStream();
        codeStream.Write(Encoding.UTF8.GetBytes("This is a text"));
        codeStream.Position = 0;

        var codeSection = new ElfStreamSection(ElfSectionSpecialType.Text, codeStream);
        elf.Add(codeSection);

        var stringSection = new ElfStringTable();
        elf.Add(stringSection);

        var symbolSection = new ElfSymbolTable()
        {
            Link = stringSection,

            Entries =
            {
                new ElfSymbol()
                {
                    Name = "local_symbol",
                    Bind = ElfSymbolBind.Local,
                    SectionLink = codeSection,
                    Size = 16,
                    Type = ElfSymbolType.Function,
                    Visibility = ElfSymbolVisibility.Protected,
                    Value = 0x7896
                },
                new ElfSymbol()
                {
                    Name = "GlobalSymbol",
                    Bind = ElfSymbolBind.Global,
                    SectionLink = codeSection,
                    Size = 4,
                    Type = ElfSymbolType.Function,
                    Value = 0x12345
                }
            }
        };
        elf.Add(symbolSection);
        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());

        await AssertReadElf(elf, "test2.elf");
    }

    [TestMethod]
    public async Task SimpleProgramHeaderAndCodeSectionAndSymbolSection()
    {
        var elf = new ElfFile(ElfArch.X86_64);

        var codeStream = new MemoryStream();
        codeStream.Write(new byte[4096]);

        var codeSection = new ElfStreamSection(ElfSectionSpecialType.Text, codeStream)
        {
            VirtualAddress = 0x1000,
            VirtualAddressAlignment = 4096
        };
        elf.Add(codeSection);

        var dataStream = new MemoryStream();
        dataStream.Write(new byte[1024]);

        var dataSection = new ElfStreamSection(ElfSectionSpecialType.ReadOnlyData, dataStream)
        {
            VirtualAddress = 0x2000,
            VirtualAddressAlignment = 4096
        };
        elf.Add(dataSection);

        var stringSection = new ElfStringTable();
        elf.Add(stringSection);

        var symbolSection = new ElfSymbolTable()
        {
            Link = stringSection,

            Entries =
            {
                new ElfSymbol()
                {
                    Name = "local_symbol",
                    Bind = ElfSymbolBind.Local,
                    SectionLink = codeSection,
                    Size = 16,
                    Type = ElfSymbolType.Function,
                    Visibility = ElfSymbolVisibility.Protected,
                    Value = 0x7896
                },
                new ElfSymbol()
                {
                    Name = "GlobalSymbol",
                    Bind = ElfSymbolBind.Global,
                    SectionLink = codeSection,
                    Size = 4,
                    Type = ElfSymbolType.Function,
                    Value = 0x12345
                }
            }
        };
        elf.Add(symbolSection);

        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());

        elf.Segments.Add(new ElfSegment()
        {
            Type = ElfSegmentTypeCore.Load,
            Range = codeSection,
            VirtualAddress = 0x1000,
            PhysicalAddress = 0x1000,
            Flags = ElfSegmentFlagsCore.Readable|ElfSegmentFlagsCore.Executable,
            Size = 4096,
            SizeInMemory = 4096,
            VirtualAddressAlignment = 4096,
        });

        elf.Segments.Add(new ElfSegment()
        {
            Type = ElfSegmentTypeCore.Load,
            Range = dataSection,
            VirtualAddress = 0x2000,
            PhysicalAddress = 0x2000,
            Flags = ElfSegmentFlagsCore.Readable | ElfSegmentFlagsCore.Writable,
            Size = 1024,
            SizeInMemory = 1024,
            VirtualAddressAlignment = 4096,
        });

        await AssertReadElf(elf, "test3.elf");
    }


    [TestMethod]
    public async Task SimpleProgramHeaderAndCodeSectionAndSymbolSectionAndRelocation()
    {
        var elf = new ElfFile(ElfArch.X86_64);

        var codeStream = new MemoryStream();
        codeStream.Write(new byte[4096]);

        var codeSection = new ElfStreamSection(ElfSectionSpecialType.Text, codeStream)
        {
            VirtualAddress = 0x1000,
            VirtualAddressAlignment = 4096
        };
        elf.Add(codeSection);

        var dataStream = new MemoryStream();
        dataStream.Write(new byte[1024]);

        var dataSection = new ElfStreamSection(ElfSectionSpecialType.ReadOnlyData, dataStream)
        {
            VirtualAddress = 0x2000,
            VirtualAddressAlignment = 4096
        };
        elf.Add(dataSection);

        var stringSection = new ElfStringTable();
        elf.Add(stringSection);

        var symbolSection = new ElfSymbolTable()
        {
            Link = stringSection,

            Entries =
            {
                new ElfSymbol()
                {
                    Name = "local_symbol",
                    Bind = ElfSymbolBind.Local,
                    SectionLink = codeSection,
                    Size = 16,
                    Type = ElfSymbolType.Function,
                    Visibility = ElfSymbolVisibility.Protected,
                    Value = 0x7896
                },
                new ElfSymbol()
                {
                    Name = "GlobalSymbol",
                    Bind = ElfSymbolBind.Global,
                    SectionLink = codeSection,
                    Size = 4,
                    Type = ElfSymbolType.Function,
                    Value = 0x12345
                }
            }
        };
        elf.Add(symbolSection);

        elf.Segments.Add(
            new ElfSegment()
            {
                Type = ElfSegmentTypeCore.Load,
                Range = codeSection,
                VirtualAddress = 0x1000,
                PhysicalAddress = 0x1000,
                Flags = ElfSegmentFlagsCore.Readable | ElfSegmentFlagsCore.Executable,
                Size = 4096,
                SizeInMemory = 4096,
                VirtualAddressAlignment = 4096,
            }
        );

        elf.Segments.Add(
            new ElfSegment()
            {
                Type = ElfSegmentTypeCore.Load,
                Range = dataSection,
                VirtualAddress = 0x2000,
                PhysicalAddress = 0x2000,
                Flags = ElfSegmentFlagsCore.Readable | ElfSegmentFlagsCore.Writable,
                Size = 1024,
                SizeInMemory = 1024,
                VirtualAddressAlignment = 4096,
            }
        );

        var relocTable = new ElfRelocationTable
        {
            Name = ".rela.text",
            Link = symbolSection,
            Info = codeSection,
            Entries =
            {
                new ElfRelocation()
                {
                    SymbolIndex = 1,
                    Type = ElfRelocationType.R_X86_64_32,
                    Offset = 0
                },
                new ElfRelocation()
                {
                    SymbolIndex = 2,
                    Type = ElfRelocationType.R_X86_64_8,
                    Offset = 0
                }
            }
        };
        elf.Add(relocTable);

        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());

        await AssertReadElf(elf, "test4.elf");
    }


    [TestMethod]
    public async Task SimpleDynamicSection()
    {
        var elf = new ElfFile(ElfArch.X86_64);

        var dynstr = new ElfStringTable() { Name = ".dynstr" };
        elf.Add(dynstr);

        var dynamic = new ElfDynamicLinkingTable() { Link = dynstr };
        dynamic.AddNeededLibrary("libc.so.6");
        dynamic.AddNeededLibrary("libm.so.6");
        dynamic.Entries.Add(new ElfDynamic { Tag = (long)ElfDynamicTag.Flags1, Value = 0x08000001 });
        dynamic.Entries.Add(new ElfDynamic { Tag = (long)ElfDynamicTag.Null });
        elf.Add(dynamic);

        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());

        // The read helpers resolve DT_NEEDED offsets through the linked .dynstr.
        CollectionAssert.AreEqual(new[] { "libc.so.6", "libm.so.6" }, dynamic.GetNeededLibraries().ToList());

        await AssertReadElf(elf, "test_dynamic.elf");

        // Round-trip the entries and confirm the resolved library names survive write -> read.
        var memoryStream = new MemoryStream();
        elf.Write(memoryStream);
        memoryStream.Position = 0;
        var roundTrip = ElfFile.Read(memoryStream);
        var roundTripDynamic = roundTrip.Sections.OfType<ElfDynamicLinkingTable>().Single();
        Assert.AreEqual(dynamic.Entries.Count, roundTripDynamic.Entries.Count);
        Assert.IsNotNull(roundTrip.DynamicInfo);
        CollectionAssert.AreEqual(new[] { "libc.so.6", "libm.so.6" }, roundTrip.DynamicInfo.NeededLibraries.ToArray());
        Assert.AreEqual(0x08000001UL, roundTrip.DynamicInfo.Flags1);
        CollectionAssert.AreEqual(new[] { "libc.so.6", "libm.so.6" }, roundTripDynamic.GetNeededLibraries().ToList());
    }

    [TestMethod]
    public void DynamicSectionStreamRoundTrip()
    {
        var elf = new ElfFile(ElfArch.X86_64);
        var dynstr = new ElfStringTable() { Name = ".dynstr" };
        elf.Add(dynstr);

        var dynamic = new ElfDynamicLinkingTable() { Link = dynstr };
        dynamic.AddNeededLibrary("libc.so.6");
        dynamic.Entries.Add(new ElfDynamic { Tag = (long)ElfDynamicTag.Flags1, Value = 0x08000001 });
        dynamic.Entries.Add(new ElfDynamic { Tag = (long)ElfDynamicTag.Null });
        elf.Add(dynamic);

        // Serialize just the .dynamic entries to a standalone stream (64-bit -> 16 bytes each).
        var stream = new MemoryStream();
        dynamic.Write(stream);
        Assert.AreEqual(dynamic.Entries.Count * 16, stream.Length);

        // Read them back into a fresh table attached to another file and confirm value equality.
        var elf2 = new ElfFile(ElfArch.X86_64);
        var dynamic2 = new ElfDynamicLinkingTable();
        elf2.Add(dynamic2);
        stream.Position = 0;
        dynamic2.Read(stream);

        CollectionAssert.AreEqual(dynamic.Entries, dynamic2.Entries);
    }

    [TestMethod]
    public void DynamicSection32Bit()
    {
        var elf = new ElfFile(ElfArch.I386);
        var dynstr = new ElfStringTable() { Name = ".dynstr" };
        elf.Add(dynstr);

        var dynamic = new ElfDynamicLinkingTable() { Link = dynstr };
        dynamic.AddNeededLibrary("libc.so.6");
        dynamic.Entries.Add(new ElfDynamic { Tag = (long)ElfDynamicTag.Flags, Value = 0x8 }); // DF_BIND_NOW
        dynamic.Entries.Add(new ElfDynamic { Tag = (long)ElfDynamicTag.Null });
        elf.Add(dynamic);

        // The printer uses 8-digit tag hex for 32-bit files.
        var writer = new StringWriter();
        ElfPrinter.PrintDynamicSections(elf, writer);
        var text = writer.ToString();
        StringAssert.Contains(text, " 0x00000001 (NEEDED)");
        StringAssert.Contains(text, "Shared library: [libc.so.6]");
        StringAssert.Contains(text, " 0x0000001e (FLAGS)");
        StringAssert.Contains(text, "BIND_NOW");

        // The Read32/Write32 path uses 8-byte Elf32_Dyn records.
        var stream = new MemoryStream();
        dynamic.Write(stream);
        Assert.AreEqual(dynamic.Entries.Count * 8, stream.Length);

        var elf2 = new ElfFile(ElfArch.I386);
        var dynamic2 = new ElfDynamicLinkingTable();
        elf2.Add(dynamic2);
        stream.Position = 0;
        dynamic2.Read(stream);

        CollectionAssert.AreEqual(dynamic.Entries, dynamic2.Entries);
    }

    [TestMethod]
    public void SectionHeader64BitFieldsNotTruncated()
    {
        // Regression: the 64-bit section header writer cast sh_addr/sh_offset/sh_size/etc. to uint,
        // truncating any value >= 4 GiB. A NOBITS section declares a huge address/size with no file bytes.
        var elf = new ElfFile(ElfArch.X86_64);

        var bss = new ElfNoBitsSection
        {
            Name = ".hugebss",
            VirtualAddress = 0x1_0000_2000UL, // > 4 GiB
            Size = 0x2_0000_1000UL,           // > 4 GiB
            VirtualAddressAlignment = 0x1000,
        };
        elf.Add(bss);
        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());

        var stream = new MemoryStream();
        elf.Write(stream);
        stream.Position = 0;
        var roundTrip = ElfFile.Read(stream);

        var bss2 = roundTrip.Sections.OfType<ElfNoBitsSection>().Single();
        Assert.AreEqual(0x1_0000_2000UL, bss2.VirtualAddress);
        Assert.AreEqual(0x2_0000_1000UL, bss2.Size);
    }

    [TestMethod]
    public async Task TestAlignedSection()
    {
        var elf = new ElfFile(ElfArch.X86_64);

        // By default 0x1000
        var codeStream = new MemoryStream();
        codeStream.Write(Encoding.UTF8.GetBytes("This is a text"));
        codeStream.Position = 0;

        var codeSection = new ElfStreamSection(ElfSectionSpecialType.Text, codeStream)
        {
            FileAlignment = 0x1000,
        };
        elf.Add(codeSection);

        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());

        var diagnostics = elf.Verify();
        Assert.IsFalse(diagnostics.HasErrors);

        elf.UpdateLayout(diagnostics);
        Assert.IsFalse(diagnostics.HasErrors);

        Assert.AreEqual(0x1000ul, codeSection.Position, "Invalid alignment");

        await VerifyElf(elf);
    }

    [TestMethod]
    [DataRow(ElfEncoding.Lsb)]
    [DataRow(ElfEncoding.Msb)]
    public void TestManySections(ElfEncoding encoding)
    {
        var elf = new ElfFile(ElfArch.X86_64) { Encoding = encoding };
        var stringTable = new ElfStringTable();
        var symbolTable = new ElfSymbolTable { Link = stringTable };

        for (int i = 0; i < ushort.MaxValue; i++)
        {
            var section = new ElfStreamSection(ElfSectionSpecialType.Data) { Name = $".section{i}" };
            elf.Add(section);
            symbolTable.Entries.Add(new ElfSymbol { Type = ElfSymbolType.Section, SectionLink = section });
        }

        elf.Add(stringTable);
        elf.Add(symbolTable);
        elf.Add(new ElfSectionHeaderStringTable());
        elf.Add(new ElfSectionHeaderTable());

        var diagnostics = elf.Verify();
        Assert.IsTrue(diagnostics.HasErrors);
        Assert.AreEqual(DiagnosticId.ELF_ERR_MissingSectionHeaderIndices, diagnostics.Messages[0].Id);

        // Trailing undefined symbols still require corresponding zero words in SHT_SYMTAB_SHNDX.
        symbolTable.Entries.Add(new ElfSymbol { Name = "external", Bind = ElfSymbolBind.Global });
        var indices = new ElfSymbolTableSectionHeaderIndices { Link = symbolTable };
        elf.Add(indices);
        diagnostics = elf.Verify();
        Assert.IsFalse(diagnostics.HasErrors);

        int visibleSectionCount = elf.Sections.Count;

        using var stream = new MemoryStream();
        elf.Write(stream);
        Assert.AreEqual((ulong)symbolTable.Entries.Count * sizeof(uint), indices.Size);
        Assert.AreEqual((uint)visibleSectionCount, elf.Layout.SectionHeaderCount);
        Assert.AreEqual((uint)elf.SectionHeaderStringTable!.SectionIndex, elf.Layout.SectionStringTableIndex);
        stream.Position = 0;
        elf = ElfFile.Read(stream);

        Assert.AreEqual(visibleSectionCount, elf.Sections.Count);
        Assert.IsTrue(elf.Content[1] is ElfNullSection);

        for (int i = 0; i < ushort.MaxValue; i++)
        {
            var section = elf.Sections[i + 1];
            Assert.IsInstanceOfType<ElfStreamSection>(section, $"Invalid section at index {i}");
            Assert.AreEqual($".section{i}", section.Name.Value);
        }

        symbolTable = elf.Sections.ToList().OfType<ElfSymbolTable>().FirstOrDefault();
        Assert.IsNotNull(symbolTable);
        for (int i = 0; i < ushort.MaxValue; i++)
        {
            Assert.AreEqual($".section{i}", symbolTable.Entries[i + 1].SectionLink.Section!.Name.Value);
        }
    }

    [TestMethod]
    [DataRow("helloworld")]
    [DataRow("libstdc++.so")]
    [DataRow("helloworld_debug")]
    [DataRow("lib_debug.so")]
    [DataRow("multiple_functions_debug.o")]
    [DataRow("small_debug.o")]
    public async Task TestElf(string name)
    {
        await LoadAndVerifyElf(name);
    }
}

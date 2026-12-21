// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using LibObjectFile.Elf;

namespace LibObjectFile.Tests.Elf;

[TestClass]
public class ElfReferenceTests : ElfTestBase
{
    // Optional real-world comparison: no dependency on LLVM in the normal test suite.
    [TestMethod]
    public async Task CompareWithLlvmReadElf()
    {
        var tool = Environment.GetEnvironmentVariable("LIBOBJECTFILE_LLVM_READELF");
        if (string.IsNullOrEmpty(tool))
        {
            Assert.Inconclusive("Set LIBOBJECTFILE_LLVM_READELF to the path to llvm-readelf for independent ELF validation.");
        }

        string[] fixtures = ["helloworld", "helloworld_debug", "lib_debug.so", "libstdc++.so", "helloworld.o", "small_debug.o"];
        var files = fixtures.Select(GetFile);
        var corpus = Environment.GetEnvironmentVariable("LIBOBJECTFILE_ELF_CORPUS");
        if (!string.IsNullOrEmpty(corpus))
        {
            files = files.Concat(Directory.EnumerateFiles(corpus).Where(IsElf));
        }

        int count = 0;
        // Keep the JSON working set bounded when the corpus contains symbol-rich binaries.
        foreach (var batch in files.Chunk(8))
        {
            var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add("--elf-output-style=JSON");
            start.ArgumentList.Add("-h");
            start.ArgumentList.Add("-S");
            start.ArgumentList.Add("-l");
            start.ArgumentList.Add("-d");
            start.ArgumentList.Add("-s");
            start.ArgumentList.Add("--dyn-syms");
            foreach (var path in batch) start.ArgumentList.Add(Path.GetFullPath(path));
            using var process = Process.Start(start);
            Assert.IsNotNull(process);
            using var json = await JsonDocument.ParseAsync(process.StandardOutput.BaseStream);
            await process.WaitForExitAsync();
            Assert.AreEqual(0, process.ExitCode);
            Assert.AreEqual(batch.Length, json.RootElement.GetArrayLength());
            foreach (var item in json.RootElement.EnumerateArray())
            {
                var path = item.GetProperty("FileSummary").GetProperty("File").GetString();
                Assert.IsNotNull(path);
                CompareFile(path, item);
                count++;
            }
        }
        TestContext.WriteLine($"Compared {count} ELF files with llvm-readelf.");
    }

    private static bool IsElf(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        using var stream = File.OpenRead(path);
        return ElfFile.IsElf(stream);
    }

    private static void CompareFile(string path, JsonElement reference)
    {
        using var input = File.OpenRead(path);
        var elf = ElfFile.Read(input, new ElfReaderOptions { ReadMode = ElfReadMode.MetadataOnly });
        // Full reads must agree, including for ELF32, big-endian and sectionless files.
        var full = ElfFile.Read(input, new ElfReaderOptions { UseSubStream = true });
        Assert.AreEqual(full.Interpreter, elf.Interpreter, path);
        Assert.AreEqual(full.DynamicInfo?.Soname, elf.DynamicInfo?.Soname, path);
        Assert.AreEqual(full.DynamicInfo?.RunPath, elf.DynamicInfo?.RunPath, path);
        if (full.DynamicInfo is { } dynamicInfo)
        {
            Assert.IsNotNull(elf.DynamicInfo, path);
            CollectionAssert.AreEqual(dynamicInfo.NeededLibraries.ToArray(), elf.DynamicInfo.NeededLibraries.ToArray(), path);
        }
        using var output = new MemoryStream();
        full.Write(output);
        ByteArrayAssert.AreEqual(File.ReadAllBytes(path), output.ToArray(), path);

        var header = reference.GetProperty("ElfHeader");
        var ident = header.GetProperty("Ident");
        Assert.AreEqual(ident.GetProperty("Class").GetProperty("Value").GetByte(), (byte)elf.FileClass, path);
        Assert.AreEqual(ident.GetProperty("DataEncoding").GetProperty("Value").GetByte(), (byte)elf.Encoding, path);
        Assert.AreEqual(header.GetProperty("Machine").GetProperty("Value").GetUInt16(), (ushort)elf.Arch.Value, path);
        Assert.AreEqual(header.GetProperty("Entry").GetUInt64(), elf.EntryPointAddress, path);
        Assert.AreEqual(header.GetProperty("Flags").GetProperty("Value").GetUInt32(), elf.Flags.Value, path);
        Assert.AreEqual(header.GetProperty("ProgramHeaderOffset").GetUInt64(), elf.Layout.OffsetOfProgramHeaderTable, path);
        Assert.AreEqual(header.GetProperty("SectionHeaderOffset").GetUInt64(), elf.Layout.OffsetOfSectionHeaderTable, path);

        var sections = reference.GetProperty("Sections");
        Assert.AreEqual(sections.GetArrayLength(), elf.Sections.Count, path);
        foreach (var item in sections.EnumerateArray())
        {
            var expected = item.GetProperty("Section");
            var section = elf.Sections[expected.GetProperty("Index").GetInt32()];
            Assert.AreEqual(expected.GetProperty("Type").GetProperty("Value").GetUInt32(), (uint)section.Type, path);
            if (section.SectionIndex == 0) continue; // extended counts are decoded into Layout
            Assert.AreEqual(expected.GetProperty("Name").GetProperty("Name").GetString(), section.Name.Value, path);
            Assert.AreEqual(expected.GetProperty("Flags").GetProperty("Value").GetUInt64(), section.RawFlags, path);
            Assert.AreEqual(expected.GetProperty("Address").GetUInt64(), section.VirtualAddress, path);
            Assert.AreEqual(expected.GetProperty("Offset").GetUInt64(), section.Position, path);
            Assert.AreEqual(expected.GetProperty("Size").GetUInt64(), section.Size, path);
            Assert.AreEqual(expected.GetProperty("EntrySize").GetUInt64(), section.TableEntrySize, path);
            Assert.AreEqual(expected.GetProperty("AddressAlignment").GetUInt64(), section.VirtualAddressAlignment, path);
            Assert.AreEqual(expected.GetProperty("Link").GetInt32(), section.Link.GetIndex(), path);
            Assert.AreEqual(expected.GetProperty("Info").GetInt32(), section.Info.GetIndex(), path);
        }

        CompareSymbols(path, full, reference.GetProperty("Symbols"), ElfSectionType.SymbolTable);
        if (elf.Sections.Count != 0)
        {
            // LLVM can also synthesize symbols without section headers; this mode only reads SHT_DYNSYM.
            var withSymbols = ElfFile.Read(input, new ElfReaderOptions { ReadMode = ElfReadMode.MetadataAndDynamicSymbols });
            CompareSymbols(path, withSymbols, reference.GetProperty("DynamicSymbols"), ElfSectionType.DynamicLinkerSymbolTable);
        }

        var headers = reference.GetProperty("ProgramHeaders");
        Assert.AreEqual(headers.GetArrayLength(), elf.Segments.Count, path);
        for (int i = 0; i < elf.Segments.Count; i++)
        {
            var expected = headers[i].GetProperty("ProgramHeader");
            var segment = elf.Segments[i];
            Assert.AreEqual(expected.GetProperty("Type").GetProperty("Value").GetUInt32(), segment.Type.Value, path);
            Assert.AreEqual(expected.GetProperty("Flags").GetProperty("Value").GetUInt32(), segment.Flags.Value, path);
            Assert.AreEqual(expected.GetProperty("Offset").GetUInt64(), segment.Position, path);
            Assert.AreEqual(expected.GetProperty("VirtualAddress").GetUInt64(), segment.VirtualAddress, path);
            Assert.AreEqual(expected.GetProperty("PhysicalAddress").GetUInt64(), segment.PhysicalAddress, path);
            Assert.AreEqual(expected.GetProperty("Alignment").GetUInt64(), segment.VirtualAddressAlignment, path);
            Assert.AreEqual(expected.GetProperty("FileSize").GetUInt64(), segment.Size, path);
            Assert.AreEqual(expected.GetProperty("MemSize").GetUInt64(), segment.SizeInMemory, path);
        }

        var dynamic = reference.GetProperty("DynamicSection");
        Assert.AreEqual(dynamic.GetArrayLength(), elf.DynamicInfo?.Entries.Count ?? 0, path);
        if (elf.DynamicInfo is not { } info) return;

        var libraries = new List<string>();
        for (int i = 0; i < info.Entries.Count; i++)
        {
            var expected = dynamic[i];
            Assert.AreEqual(expected.GetProperty("Tag").GetInt64(), info.Entries[i].Tag, path);
            Assert.AreEqual(expected.GetProperty("Value").GetUInt64(), info.Entries[i].Value, path);
            switch (expected.GetProperty("Type").GetString())
            {
                case "NEEDED":
                    var library = expected.GetProperty("Library").GetString();
                    Assert.IsNotNull(library);
                    libraries.Add(library);
                    break;
                case "RPATH":
                    Assert.AreEqual(string.Join(":", expected.GetProperty("Path").EnumerateArray().Select(p => p.GetString())), info.RPath, path);
                    break;
                case "RUNPATH":
                    Assert.AreEqual(string.Join(":", expected.GetProperty("Path").EnumerateArray().Select(p => p.GetString())), info.RunPath, path);
                    break;
                case "SONAME": Assert.AreEqual(expected.GetProperty("Name").GetString(), info.Soname, path); break;
            }
        }
        CollectionAssert.AreEqual(libraries, info.NeededLibraries.ToArray(), path);
    }

    private static void CompareSymbols(string path, ElfFile file, JsonElement symbols, ElfSectionType type)
    {
        var table = file.Sections.OfType<ElfSymbolTable>().SingleOrDefault(t => t.Type == type);
        Assert.AreEqual(symbols.GetArrayLength(), table?.Entries.Count ?? 0, path);
        if (table is null) return;

        int index = 0;
        foreach (var item in symbols.EnumerateArray())
        {
            var expected = item.GetProperty("Symbol");
            var symbol = table.Entries[index++];
            // Compare the raw offset: LLVM's printed name may include a version suffix.
            Assert.AreEqual(expected.GetProperty("Name").GetProperty("Value").GetUInt32(), symbol.Name.Index, path);
            Assert.AreEqual(expected.GetProperty("Value").GetUInt64(), symbol.Value, path);
            Assert.AreEqual(expected.GetProperty("Size").GetUInt64(), symbol.Size, path);
            Assert.AreEqual(expected.GetProperty("Binding").GetProperty("Value").GetByte(), (byte)symbol.Bind, path);
            Assert.AreEqual(expected.GetProperty("Type").GetProperty("Value").GetByte(), (byte)symbol.Type, path);
            Assert.AreEqual(expected.GetProperty("Other").GetProperty("Value").GetByte(), symbol.RawOther, path);
            Assert.AreEqual(expected.GetProperty("Section").GetProperty("Value").GetInt32(), symbol.SectionLink.GetIndex(), path);
        }
    }
}

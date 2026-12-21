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
        foreach (var batch in files.Chunk(32))
        {
            var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add("--elf-output-style=JSON");
            start.ArgumentList.Add("-l");
            start.ArgumentList.Add("-d");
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
                case "RUNPATH":
                    Assert.AreEqual(string.Join(":", expected.GetProperty("Path").EnumerateArray().Select(p => p.GetString())), info.RunPath, path);
                    break;
                case "SONAME": Assert.AreEqual(expected.GetProperty("Name").GetString(), info.Soname, path); break;
            }
        }
        CollectionAssert.AreEqual(libraries, info.NeededLibraries.ToArray(), path);
    }
}

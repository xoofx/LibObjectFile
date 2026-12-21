// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.IO;
using LibObjectFile.Diagnostics;
using LibObjectFile.Elf;
using LibObjectFile.IO;

namespace LibObjectFile.Tests.IO;

[TestClass]
public class TestStreamExtensions
{
    [TestMethod]
    public void InvalidSeekDoesNotWrap()
    {
        using var source = new MemoryStream([1]);
        var reader = ElfReader.Create(new ElfFile(ElfArch.X86_64), source, new ElfReaderOptions());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => reader.Position = ulong.MaxValue);
        Assert.AreEqual(0L, source.Position);
    }

    [TestMethod]
    public void SeekFromEndUsesTheSliceBoundary()
    {
        using var source = new MemoryStream([10, 20, 30, 40, 50]);
        using var slice = new SubStream(source, 1, 3);
        Assert.AreEqual(2L, slice.Seek(-1, SeekOrigin.End));
        Assert.AreEqual(3L, source.Position);
        Assert.AreEqual(40, slice.ReadByte());
        Assert.AreEqual(0L, slice.Seek(-3, SeekOrigin.End));
        Assert.AreEqual(20, slice.ReadByte());
        Assert.AreEqual(3L, slice.Seek(0, SeekOrigin.End));
        Assert.AreEqual(4L, source.Position);
        Assert.AreEqual(-1, slice.ReadByte());
    }

    [TestMethod]
    [DataRow(1L, SeekOrigin.End)]
    [DataRow(-4L, SeekOrigin.End)]
    [DataRow(long.MaxValue, SeekOrigin.End)]
    [DataRow(long.MinValue, SeekOrigin.End)]
    [DataRow(long.MaxValue, SeekOrigin.Current)]
    [DataRow(long.MinValue, SeekOrigin.Current)]
    public void InvalidSeekLeavesBothPositionsUnchanged(long offset, SeekOrigin origin)
    {
        using var source = new MemoryStream([10, 20, 30, 40, 50]);
        using var slice = new SubStream(source, 1, 3);
        slice.Position = 1;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => slice.Seek(offset, origin));
        Assert.AreEqual(1L, slice.Position);
        Assert.AreEqual(2L, source.Position);
        Assert.AreEqual(30, slice.ReadByte());
    }

    [TestMethod]
    public void EmptySliceOnlyAllowsSeekingToItsStart()
    {
        using var source = new MemoryStream([10, 20]);
        using var slice = new SubStream(source, 1, 0);
        Assert.AreEqual(0L, slice.Seek(0, SeekOrigin.End));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => slice.Seek(-1, SeekOrigin.End));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => slice.Seek(1, SeekOrigin.End));
        Assert.AreEqual(1L, source.Position);
    }

    [TestMethod]
    public void ReadAsSubStreamClampsWithoutOverflow()
    {
        using var source = new MemoryStream([1, 2, 3]) { Position = 1 };
        var diagnostics = new DiagnosticBag();
        var slice = source.ReadAsSubStream(ulong.MaxValue, diagnostics);
        Assert.AreEqual(2L, slice.Length);
        Assert.AreEqual(1L, source.Position);
        Assert.IsTrue(diagnostics.HasErrors);
        StringAssert.Contains(diagnostics.Messages[0].Message, ulong.MaxValue.ToString());
        StringAssert.Contains(diagnostics.Messages[0].Message, "remaining length is 2");
    }

    [TestMethod]
    public void SubStreamRejectsOverflowingEnd()
    {
        using var source = new MemoryStream([1]);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new SubStream(source, 1, long.MaxValue));
    }

    [TestMethod]
    public void ReadAsMemoryStreamRejectsUnrepresentableSize()
    {
        using var source = new MemoryStream([1]);
        var diagnostics = new DiagnosticBag();
        using var result = source.ReadAsMemoryStream(ulong.MaxValue, diagnostics);
        Assert.AreEqual(0L, result.Length);
        Assert.IsTrue(diagnostics.HasErrors);
    }

    [TestMethod]
    public void ReadAsMemoryStreamDoesNotPadTruncatedInput()
    {
        using var source = new MemoryStream([1, 2, 3]) { Position = 1 };
        var diagnostics = new DiagnosticBag();
        using var result = source.ReadAsMemoryStream(32, diagnostics);
        Assert.IsTrue(diagnostics.HasErrors);
        Assert.AreEqual(2L, result.Length);
        Assert.AreEqual(2, result.Capacity);
        Assert.AreEqual(0L, result.Position);
        Assert.AreEqual(3L, source.Position);
    }

    [TestMethod]
    public void ReadAsMemoryStreamBoundsAllocationWithoutSeeking()
    {
        using var source = new NonSeekableStream([1, 2, 3]);
        var diagnostics = new DiagnosticBag();
        using var result = source.ReadAsMemoryStream(1024 * 1024, diagnostics);
        Assert.IsTrue(diagnostics.HasErrors);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, result.ToArray());
        Assert.IsTrue(result.Capacity < 1024 * 1024);
        Assert.AreEqual(0L, result.Position);
    }

    [TestMethod]
    public void ReadAsMemoryStreamGrowsWithoutSeeking()
    {
        var bytes = new byte[100000];
        bytes[^1] = 42;
        using var source = new NonSeekableStream(bytes);
        var diagnostics = new DiagnosticBag();
        using var result = source.ReadAsMemoryStream((ulong)bytes.Length, diagnostics);
        Assert.IsFalse(diagnostics.HasErrors);
        CollectionAssert.AreEqual(bytes, result.ToArray());
    }

    [TestMethod]
    public void ReadAsMemoryStreamHandlesShortReads()
    {
        using var source = new ShortReadStream([1, 2, 3]);
        var diagnostics = new DiagnosticBag();
        using var result = source.ReadAsMemoryStream(2, diagnostics);
        Assert.IsFalse(diagnostics.HasErrors);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, result.ToArray());
        Assert.AreEqual(3, source.ReadByte());
    }

    [TestMethod]
    public void FixedSizeReadsHandleShortReadsAndDetectEof()
    {
        using var source = new ShortReadStream([1, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0]);
        Assert.AreEqual(1U, source.ReadU32(true));
        Assert.AreEqual(2UL, source.ReadU64(true));
        source.Position = 0;
        Assert.IsTrue(source.TryReadData(4, out uint value));
        Assert.AreEqual(BitConverter.IsLittleEndian ? 1U : 0x01000000U, value);
        Assert.IsTrue(source.TryReadData(7, out byte first));
        Assert.AreEqual((byte)2, first);
        Assert.IsFalse(source.TryReadData(2, out ushort _));
        Assert.ThrowsExactly<EndOfStreamException>(() => source.ReadU32(true));
    }

    [TestMethod]
    public void SharedStringReadersRemainPermissive()
    {
        using var source = new ShortReadStream("a\0b\0tail"u8.ToArray());
        Assert.AreEqual("a\0b", source.ReadStringUTF8NullTerminated(4));
        Assert.AreEqual("tail", source.ReadStringUTF8NullTerminated());
        source.Position = 4;
        Assert.AreEqual("tail", source.ReadStringUTF8NullTerminated(4));
        Assert.ThrowsExactly<EndOfStreamException>(() => source.ReadStringUTF8NullTerminated(1));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ElfStringTableChecksBothBoundariesOnRead(bool useSubStream)
    {
        using var source = new ShortReadStream("!\0abc\0"u8.ToArray());
        var reader = ElfReader.Create(new ElfFile(ElfArch.X86_64), source, new ElfReaderOptions { UseSubStream = useSubStream });
        var table = new ElfStringTable { Size = 2 };
        table.Read(reader);
        Assert.IsTrue(reader.Diagnostics.HasErrors);
        Assert.IsFalse(table.TryGetString(0, out _));

        reader.Diagnostics.Clear();
        table.Position = 1;
        table.Size = 4; // The following NUL is outside the table.
        table.Read(reader);
        Assert.IsTrue(reader.Diagnostics.HasErrors);
        Assert.IsFalse(table.TryGetString(1, out var text));
        Assert.AreEqual(string.Empty, text);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ElfStringTableAllowsEmptyTableAndSuffixes(bool useSubStream)
    {
        using var source = new ShortReadStream("!\0abc\0x"u8.ToArray());
        var reader = ElfReader.Create(new ElfFile(ElfArch.X86_64), source, new ElfReaderOptions { UseSubStream = useSubStream });
        var table = new ElfStringTable { Position = 1 };
        table.Read(reader);
        Assert.IsFalse(reader.Diagnostics.HasErrors);
        Assert.IsTrue(table.TryGetString(0, out _));
        Assert.AreEqual(1u, table.GetOrCreateString("first"));
        Assert.IsTrue(table.TryGetString(1, out var first));
        Assert.AreEqual("first", first);
        Assert.ThrowsExactly<ArgumentException>(() => table.GetOrCreateString("bad\0suffix"));
        Assert.AreEqual(7u, table.GetOrCreateString("second"));
        table.Size = 5;
        table.Read(reader);
        Assert.IsFalse(reader.Diagnostics.HasErrors);
        Assert.AreEqual(6UL, reader.Position);
        Assert.IsTrue(table.TryGetString(2, out var suffix));
        Assert.AreEqual("bc", suffix);
        Assert.IsFalse(table.TryGetString(5, out _));

        table.Size = 4;
        table.Read(reader);
        Assert.IsFalse(table.TryGetString(2, out _));
    }

    [TestMethod]
    public void WriteStreamHandlesShortReadsAndRewindsInput()
    {
        using var source = new ShortReadStream([1, 2, 3]);
        using var destination = new MemoryStream();
        var writer = ElfWriter.Create(new ElfFile(ElfArch.X86_64), destination);
        writer.Write(source, 2);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, destination.ToArray());
        Assert.AreEqual(0L, source.Position);
        Assert.ThrowsExactly<InvalidOperationException>(() => writer.Write(source, 4));
        Assert.AreEqual(0L, source.Position);
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }

    private sealed class ShortReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 1)]);
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));
    }
}

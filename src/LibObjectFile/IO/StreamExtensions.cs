// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using LibObjectFile.Diagnostics;

namespace LibObjectFile.IO;

public static class StreamExtensions
{
    /// <summary>
    /// Resolves the original stream from a <see cref="SubStream"/> and returns the position of the stream.
    /// </summary>
    /// <param name="stream">The stream to resolve the underlying stream from.</param>
    /// <param name="position">The position resolved within the returned stream.</param>
    /// <returns>The original stream.</returns>
    public static Stream ResolveOriginalStream(this Stream stream, out long position)
    {
        if (stream is SubStream subStream)
        {
            var nextStream = ResolveOriginalStream(subStream.BaseStream, out var subPosition);
            position = subPosition + subStream.BasePosition;
            return nextStream;
        }

        position = 0;
        return stream;
    }
    
    public static byte ReadU8(this Stream stream)
    {
        int nextValue = stream.ReadByte();
        if (nextValue < 0) throw new EndOfStreamException();
        return (byte)nextValue;
    }

    public static void WriteU8(this Stream stream, byte value)
    {
        stream.WriteByte(value);
    }

    public static sbyte ReadI8(this Stream stream)
    {
        int nextValue = stream.ReadByte();
        if (nextValue < 0) throw new EndOfStreamException();
        return (sbyte)nextValue;
    }

    public static void WriteI8(this Stream stream, sbyte value)
    {
        stream.WriteByte((byte)value);
    }

    /// <summary>
    /// Reads a UTF-8 string up to the first NUL or the end of the stream.
    /// </summary>
    public static string ReadStringUTF8NullTerminated(this Stream stream)
    {
        TryReadStringUTF8NullTerminated(stream, out var text, requireTerminator: false);
        return text;
    }

    internal static bool TryReadStringUTF8NullTerminated(this Stream stream, out string text, bool requireTerminator = true)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(128);
        int textLength = 0;
        try
        {
            while (true)
            {
                var span = new Span<byte>(buffer, textLength, buffer.Length - textLength);
                int read = stream.Read(span);
                if (read == 0)
                {
                    if (requireTerminator)
                    {
                        text = string.Empty;
                        return false;
                    }
                    break;
                }

                span = span.Slice(0, read);
                var nullIndex = span.IndexOf((byte)0);
                if (nullIndex >= 0)
                {
                    textLength += nullIndex;
                    // Seek back to after the null character
                    stream.Position = stream.Position - read + nullIndex + 1;
                    break;
                }
                textLength += read;
                if (textLength < buffer.Length) continue;

                var newBuffer = ArrayPool<byte>.Shared.Rent(checked(buffer.Length + 1));
                Array.Copy(buffer, 0, newBuffer, 0, textLength);
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = newBuffer;
            }

            text = Encoding.UTF8.GetString(buffer, 0, textLength);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Reads a fixed-length UTF-8 string, removing a trailing NUL if present.
    /// </summary>
    /// <param name="byteLength">The number of bytes to read, including any trailing NUL.</param>
    /// <exception cref="ArgumentOutOfRangeException">The length exceeds <see cref="Array.MaxLength"/>.</exception>
    /// <exception cref="EndOfStreamException">The stream ends before the specified length.</exception>
    public static string ReadStringUTF8NullTerminated(this Stream stream, uint byteLength)
    {
        if (byteLength == 0) return string.Empty;

        if (byteLength > Array.MaxLength) throw new ArgumentOutOfRangeException(nameof(byteLength));
        var length = (int)byteLength;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.ReadExactly(buffer, 0, length);
            if (buffer[length - 1] == 0) length--;
            return Encoding.UTF8.GetString(buffer, 0, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }


    public static short ReadI16(this Stream stream, bool isLittleEndian)
    {
        return (short)ReadU16(stream, isLittleEndian);
    }

    public static ushort ReadU16(this Stream stream, bool isLittleEndian)
    {
        ushort value = 0;
        int nextValue = stream.ReadByte();
        if (nextValue < 0) throw new EndOfStreamException();
        value = (byte)nextValue;

        nextValue = stream.ReadByte();
        if (nextValue < 0) throw new EndOfStreamException();
        value = (ushort)((nextValue << 8) | (byte)value);

        if (isLittleEndian != BitConverter.IsLittleEndian)
        {
            value = BinaryPrimitives.ReverseEndianness(value);
        }

        return value;
    }

    public static int ReadI32(this Stream stream, bool isLittleEndian)
    {
        return (int)ReadU32(stream, isLittleEndian);
    }

    public static unsafe uint ReadU32(this Stream stream, bool isLittleEndian)
    {
        uint value = 0;
        var span = new Span<byte>((byte*)&value, sizeof(uint));
        stream.ReadExactly(span);

        if (isLittleEndian != BitConverter.IsLittleEndian)
        {
            value = BinaryPrimitives.ReverseEndianness(value);
        }
        return value;
    }
    public static long ReadI64(this Stream stream, bool isLittleEndian)
    {
        return (long)ReadU64(stream, isLittleEndian);
    }

    public static unsafe ulong ReadU64(this Stream stream, bool isLittleEndian)
    {
        ulong value = 0;
        var span = new Span<byte>((byte*)&value, sizeof(ulong));
        stream.ReadExactly(span);

        if (isLittleEndian != BitConverter.IsLittleEndian)
        {
            value = BinaryPrimitives.ReverseEndianness(value);
        }
        return value;
    }

    public static unsafe void WriteU16(this Stream stream, bool isLittleEndian, ushort value)
    {
        if (isLittleEndian != BitConverter.IsLittleEndian)
        {
            value = BinaryPrimitives.ReverseEndianness(value);
        }
        var span = new Span<byte>((byte*)&value, sizeof(ushort));
        stream.Write(span);
    }

    public static void WriteI32(this Stream stream, bool isLittleEndian, int value)
    {
        WriteU32(stream, isLittleEndian, (uint)value);
    }

    public static unsafe void WriteU32(this Stream stream, bool isLittleEndian, uint value)
    {
        if (isLittleEndian != BitConverter.IsLittleEndian)
        {
            value = BinaryPrimitives.ReverseEndianness(value);
        }
        var span = new Span<byte>((byte*)&value, sizeof(uint));
        stream.Write(span);
    }

    public static unsafe void WriteU64(this Stream stream, bool isLittleEndian, ulong value)
    {
        if (isLittleEndian != BitConverter.IsLittleEndian)
        {
            value = BinaryPrimitives.ReverseEndianness(value);
        }
        var span = new Span<byte>((byte*)&value, sizeof(ulong));
        stream.Write(span);
    }

    /// <summary>
    /// Writes a null terminated UTF8 string to the stream.
    /// </summary>
    public static void WriteStringUTF8NullTerminated(this Stream stream, string text)
    {
        if (text == null) throw new ArgumentNullException(nameof(text));

        int byteLength = Encoding.UTF8.GetByteCount(text);
        var buffer = ArrayPool<byte>.Shared.Rent(byteLength + 1);
        try
        {
            Encoding.UTF8.GetBytes(text, 0, text.Length, buffer, 0);
            buffer[byteLength] = 0;
            stream.Write(buffer, 0, byteLength + 1);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Tries to read an element of type <paramref name="{T}"/> with a specified size.
    /// </summary>
    /// <typeparam name="T">Type of the element to read.</typeparam>
    /// <param name="sizeToRead">Size of the element to read (might be smaller or bigger).</param>
    /// <param name="data">The data read.</param>
    /// <returns><c>true</c> if reading was successful. <c>false</c> otherwise.</returns>
    public static bool TryReadData<T>(this Stream stream, int sizeToRead, out T data) where T : unmanaged
    {
        if (sizeToRead <= 0) throw new ArgumentOutOfRangeException(nameof(sizeToRead));

        data = default;
        var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref data, 1));
        var count = Math.Min(bytes.Length, sizeToRead);
        if (stream.ReadAtLeast(bytes[..count], count, throwOnEndOfStream: false) != count) return false;

        // Consume any trailing bytes without renting a buffer sized by the file.
        var remaining = sizeToRead - count;
        if (remaining == 0) return true;
        Span<byte> padding = stackalloc byte[256];
        while (remaining > 0)
        {
            var read = stream.Read(padding[..Math.Min(remaining, padding.Length)]);
            if (read == 0) return false;
            remaining -= read;
        }
        return true;
    }

    private static long GetReadLength(Stream stream, ulong size, DiagnosticBag diagnostics, out long position)
    {
        position = stream.Position;
        var length = stream.Length;
        if (position < 0 || position > length)
        {
            diagnostics.Error(DiagnosticId.CMN_ERR_UnexpectedEndOfFile, $"Position {position} is outside of the stream length {length} in bytes");
            position = length;
            return 0;
        }

        var remaining = length - position;
        if (size > (ulong)remaining)
        {
            diagnostics.Error(DiagnosticId.CMN_ERR_UnexpectedEndOfFile, $"Unexpected end of file. Expecting to read {size} bytes at offset {position} while remaining length is {remaining}");
            return remaining;
        }

        return (long)size;
    }

    public static SubStream ReadAsSubStream(this Stream stream, ulong size, DiagnosticBag diagnostics)
    {
        var length = GetReadLength(stream, size, diagnostics, out var position);
        return new SubStream(stream, position, length);
    }

    public static MemoryStream ReadAsMemoryStream(this Stream stream, ulong size, DiagnosticBag diagnostics)
    {
        if (size > (ulong)Array.MaxLength)
        {
            diagnostics.Error(DiagnosticId.CMN_ERR_UnexpectedEndOfFile, $"Cannot copy {size} bytes to a memory stream. Maximum length is {Array.MaxLength} bytes.");
            return new MemoryStream();
        }

        // When the remaining length is unknown, grow only as bytes arrive.
        var canSeek = stream.CanSeek;
        var length = canSeek ? (int)GetReadLength(stream, size, diagnostics, out _) : (int)size;
        var chunkSize = canSeek ? length : Math.Min(length, 80 * 1024);
        var memoryStream = new MemoryStream(chunkSize);
        var read = 0;
        while (read < length)
        {
            var count = Math.Min(chunkSize, length - read);
            memoryStream.SetLength(read + count);
            var buffer = memoryStream.GetBuffer().AsSpan(read, count);
            read += stream.ReadAtLeast(buffer, count, throwOnEndOfStream: false);
            if (read < memoryStream.Length)
            {
                diagnostics.Error(DiagnosticId.CMN_ERR_UnexpectedEndOfFile, $"Unexpected end of file. Expecting to read {length} bytes but only read {read} bytes.");
                memoryStream.SetLength(read);
                break;
            }
        }

        return memoryStream;
    }

    /// <summary>
    /// Reads from the current <see cref="Stream"/> <see cref="size"/> bytes and return the data as
    /// a <see cref="SubStream"/> if <see cref="keepOriginalStreamForSubStreams"/> is <c>false</c> otherwise as a 
    /// <see cref="MemoryStream"/>.
    /// </summary>
    /// <param name="size">Size of the data to read.</param>
    /// <returns>A <see cref="SubStream"/> if <paramref name="keepOriginalStreamForSubStreams"/> is <c>true</c>; otherwise a
    /// <see cref="MemoryStream"/>.</returns>
    public static Stream ReadAsStream(this Stream sourceStream, ulong size, DiagnosticBag diagnostics, bool keepOriginalStreamForSubStreams)
    {
        if (keepOriginalStreamForSubStreams)
        {
            var stream = sourceStream.ReadAsSubStream(size, diagnostics);
            sourceStream.Seek(stream.Length, SeekOrigin.Current);
            return stream;
        }

        return sourceStream.ReadAsMemoryStream(size, diagnostics);
    }
}
// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LibObjectFile.IO;

/// <summary>
/// Defines a stream as a slice of another existing stream.
/// </summary>
public class SubStream : Stream
{
    private Stream _baseStream;
    private readonly long _length;
    private readonly long _basePosition;
    private long _localPosition;

    public SubStream(Stream baseStream, long position, long length)
    {
        if (baseStream == null) throw new ArgumentNullException(nameof(baseStream));
        if (!baseStream.CanSeek) throw new ArgumentException("Invalid base stream that can't be seek.");
        if (position < 0) throw new ArgumentOutOfRangeException(nameof(position));
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (length > baseStream.Length - position) throw new ArgumentOutOfRangeException(nameof(position), $"The position {position} + length {length} > baseStream.Length {baseStream.Length}");

        _baseStream = baseStream;
        _length = length;
        _basePosition = position;
    }

    public Stream BaseStream => _baseStream;

    public long BasePosition => _basePosition;

    public override int Read(byte[] buffer, int offset, int count) => Read(new Span<byte>(buffer, offset, count));

    public override int Read(Span<byte> buffer)
    {
        ThrowIfDisposed();

        long remaining = _length - _localPosition;
        if (remaining <= 0) return 0;
        if (remaining < buffer.Length) buffer = buffer.Slice(0, (int)remaining);

        _baseStream.Seek(_basePosition + _localPosition, SeekOrigin.Begin);
        int read = _baseStream.Read(buffer);
        _localPosition += read;

        return read;
    }

    public override int ReadByte()
    {
        ThrowIfDisposed();

        if (_localPosition >= _length) return -1;

        _baseStream.Seek(_basePosition + _localPosition, SeekOrigin.Begin);
        int read = _baseStream.ReadByte();
        _localPosition++;

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        long remaining = _length - _localPosition;
        if (remaining <= 0) return 0;
        if (remaining < buffer.Length) buffer = buffer.Slice(0, (int)remaining);

        _baseStream.Seek(_basePosition + _localPosition, SeekOrigin.Begin);
        var read = await _baseStream.ReadAsync(buffer, cancellationToken);

        _localPosition += read;
        return read;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_baseStream == Null, this);
    }

    public override long Length
    {
        get { ThrowIfDisposed(); return _length; }
    }
    public override bool CanRead
    {
        get { ThrowIfDisposed(); return _baseStream.CanRead; }
    }
    public override bool CanWrite
    {
        get { ThrowIfDisposed(); return _baseStream.CanWrite; }
    }
    public override bool CanSeek
    {
        get { ThrowIfDisposed(); return _baseStream.CanSeek; }
    }
    public override long Position
    {
        get
        {
            ThrowIfDisposed();
            return _localPosition;
        }
        set => Seek(value, SeekOrigin.Begin);
    }

    /// <summary>Moves within the slice and returns the new position relative to its start.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The origin is invalid or the result is outside the slice.</exception>
    /// <exception cref="ObjectDisposedException">The slice is closed.</exception>
    /// <exception cref="NotSupportedException">The underlying stream does not support seeking.</exception>
    /// <exception cref="IOException">Seeking the underlying stream failed.</exception>
    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();
        if (!CanSeek)
        {
            throw new NotSupportedException("This stream doesn't support seeking");
        }

        var reference = origin switch
        {
            SeekOrigin.Begin => 0L,
            SeekOrigin.Current => _localPosition,
            SeekOrigin.End => _length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null)
        };

        // Check the offset before adding it, even for long.MinValue and long.MaxValue.
        if (offset < -reference || offset > _length - reference)
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Cannot seek outside the stream slice.");

        var newPosition = reference + offset;
        _baseStream.Seek(_basePosition + newPosition, SeekOrigin.Begin);
        _localPosition = newPosition;

        return newPosition;
    }

    public override void SetLength(long value)
    {
        ThrowIfDisposed();
        throw new NotSupportedException("This stream does not support setting the length");
    }

    public override void Flush()
    {
        ThrowIfDisposed(); _baseStream.Flush();
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            if (_baseStream != Null)
            {
                try
                {
                    _baseStream.Dispose();
                }
                catch
                {
                    // ignored
                }
                _baseStream = Null;
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
        => Write(new ReadOnlySpan<byte>(buffer, offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ThrowIfDisposed();
        if (buffer.Length == 0) return;

        long length = Length;
        var isOverLength = _localPosition + buffer.Length > length;
        var maxLength = isOverLength ? (int)(length - _localPosition) : buffer.Length;
        _baseStream.Seek(_basePosition + _localPosition, SeekOrigin.Begin);
        _baseStream.Write(buffer.Slice(0, maxLength));
        _localPosition += maxLength;
        if (isOverLength)
        {
            ThrowCannotWriteOutside();
        }
    }

    public override void WriteByte(byte value)
    {
        ThrowIfDisposed();
        if (_localPosition >= _length) ThrowCannotWriteOutside();

        _baseStream.Seek(_basePosition + _localPosition, SeekOrigin.Begin);
        _baseStream.WriteByte(value);
        _localPosition++;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (buffer.Length == 0) return;

        long length = Length;
        var isOverLength = _localPosition + buffer.Length > length;
        var maxLength = isOverLength ? (int)(length - _localPosition) : buffer.Length;
        _baseStream.Seek(_basePosition + _localPosition, SeekOrigin.Begin);
        await _baseStream.WriteAsync(buffer.Slice(0, maxLength), cancellationToken);
        _localPosition += maxLength;
        if (isOverLength)
        {
            ThrowCannotWriteOutside();
        }
    }

    [DoesNotReturn]
    private void ThrowCannotWriteOutside()
    {
        throw new InvalidOperationException("Cannot write outside of this stream slice");
    }
}
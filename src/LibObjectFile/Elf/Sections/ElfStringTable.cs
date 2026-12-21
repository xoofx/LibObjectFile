// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using LibObjectFile.Diagnostics;
using LibObjectFile.IO;

namespace LibObjectFile.Elf;

/// <summary>
/// A string table section with the type <see cref="ElfSectionType.StringTable"/>.
/// </summary>
public class ElfStringTable : ElfSection
{
    private Stream _stream;
    private readonly Dictionary<string, uint> _mapStringToIndex;
    private readonly Dictionary<uint, string> _mapIndexToString;

    public const string DefaultName = ".strtab";

    public const int DefaultCapacity = 256;

    public ElfStringTable() : this(DefaultName, DefaultCapacity)
    {
    }

    public ElfStringTable(string name, int capacityInBytes = DefaultCapacity) : base(ElfSectionType.StringTable)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (capacityInBytes < 0) throw new ArgumentOutOfRangeException(nameof(capacityInBytes));

        _stream = new MemoryStream(capacityInBytes);
        _stream.WriteByte(0);

        _mapStringToIndex = new Dictionary<string, uint>(StringComparer.Ordinal)
        {
            [string.Empty] = 0
        };
        _mapIndexToString = new Dictionary<uint, string>
        {
            [0] = string.Empty
        };

        Name = name;
    }

    // Internal constructor used used when reading
    internal ElfStringTable(bool unused) : base(ElfSectionType.StringTable)
    {
        _stream = Stream.Null;
        _mapStringToIndex = new Dictionary<string, uint>
        {
            [string.Empty] = 0
        };
        _mapIndexToString = new Dictionary<uint, string>
        {
            [0] = string.Empty
        };
    }

    protected override void UpdateLayoutCore(ElfVisitorContext context)
    {
        Size = (ulong)_stream.Length;
    }

    public override void Read(ElfReader reader) => Read(reader, reader.KeepOriginalStreamForSubStreams);

    internal void Read(ElfReader reader, bool useSubStream)
    {
        if (!reader.TrySeek(Position, Size)) return;
        _stream = reader.Stream.ReadAsStream(Size, reader.Diagnostics, useSubStream);
        _mapIndexToString.Clear();
        _mapStringToIndex.Clear();
        if ((ulong)_stream.Length != Size) return;

        var validStart = Size == 0 || _stream.ReadByte() == 0;
        if (validStart)
        {
            _mapIndexToString[0] = string.Empty;
            _mapStringToIndex[string.Empty] = 0;
        }

        if (Size == 0) return;
        _stream.Position = _stream.Length - 1;
        if (_stream.ReadByte() != 0 || !validStart)
        {
            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidStringIndex, $"String table at offset {Position} must begin and end with NUL.");
        }
    }

    public override void Write(ElfWriter writer)
    {
        _stream.Position = 0;
        _stream.CopyTo(writer.Stream);
    }

    /// <summary>
    /// Adds a string to the table (or returns the offset of an existing copy) and
    /// returns its byte offset. Lets callers append entries such as a new
    /// <c>DT_NEEDED</c> library name whose dynamic entry stores a raw string offset.
    /// </summary>
    /// <exception cref="ArgumentException">The string contains an embedded NUL.</exception>
    /// <exception cref="InvalidOperationException">The expanded string table would exceed the in-memory limit.</exception>
    public uint GetOrCreateString(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        if (!_mapStringToIndex.TryGetValue(text, out uint index))
        {
            index = CreateIndex(text);
        }

        return index;
    }

    public bool TryResolve(ElfString name, out ElfString resolvedName)
    {
        string text = name.Value;
        if (name.Index == 0)
        {
            if (string.IsNullOrEmpty(text))
            {
                resolvedName = name;
                return true;
            }

            resolvedName = new ElfString(text, GetOrCreateString(text));
            return true;
        }

        if (!TryGetString(name.Index, out text))
        {
            resolvedName = default;
            return false;
        }

        resolvedName = new(text, name.Index);
        return true;
    }

    public ElfString Resolve(ElfString name)
    {
        if (!TryResolve(name, out var newName))
        {
            throw new ArgumentException($"Invalid string index {name}");
        }

        return newName;
    }

    /// <summary>
    /// Tries to read a UTF-8 string at a byte offset within this table.
    /// </summary>
    /// <returns>False for an invalid offset or a string without a terminating NUL in the table.</returns>
    public bool TryGetString(uint index, out string text)
    {
        if (_mapIndexToString.TryGetValue(index, out text!))
        {
            return true;
        }

        if (index == 0 || index >= _stream.Length)
        {
            text = string.Empty;
            return false;
        }

        if (_stream is MemoryStream memory && memory.TryGetBuffer(out var buffer))
        {
            var bytes = buffer.AsSpan((int)index);
            var length = bytes.IndexOf((byte)0);
            if (length < 0)
            {
                text = string.Empty;
                return false;
            }
            text = Encoding.UTF8.GetString(bytes[..length]);
        }
        else
        {
            _stream.Position = index;
            if (!_stream.TryReadStringUTF8NullTerminated(out text)) return false;
        }

        _mapIndexToString.Add(index, text);
        _mapStringToIndex.TryAdd(text, index);

        return true;
    }

    private uint CreateIndex(string text)
    {
        if (text.Contains('\0')) throw new ArgumentException("ELF strings cannot contain NUL.", nameof(text));
        var index = Math.Max(1L, _stream.Length);
        var length = Encoding.UTF8.GetByteCount(text);
        if (index > Array.MaxLength - (long)length - 1)
            throw new InvalidOperationException("The expanded ELF string table is too large to edit in memory.");

        // Slices are fixed-size views of caller-owned data. Detach on the first append only.
        if (_stream is not MemoryStream memory)
        {
            memory = new MemoryStream((int)index + length + 1);
            _stream.Position = 0;
            _stream.CopyTo(memory);
            if (memory.Length != _stream.Length) throw new EndOfStreamException("Incomplete ELF string table.");
            _stream = memory;
        }

        memory.SetLength(index + length + 1);
        var span = memory.GetBuffer().AsSpan((int)index, length + 1);
        Encoding.UTF8.GetBytes(text, span);
        span[length] = 0;
        _mapIndexToString.Add((uint)index, text);
        _mapStringToIndex.Add(text, (uint)index);
        return (uint)index;
    }
}
// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using LibObjectFile.Diagnostics;
using LibObjectFile.Utils;

namespace LibObjectFile.Elf;

/// <summary>
/// A note section with the type <see cref="ElfSectionType.Note"/>.
/// </summary>
public sealed class ElfNoteTable : ElfSection
{
    public ElfNoteTable() : base(ElfSectionType.Note)
    {
        Entries = new List<ElfNote>();
    }

    /// <summary>
    /// Gets a list of <see cref="ElfNote"/> entries.
    /// </summary>
    public List<ElfNote> Entries { get; }

    private uint Alignment => VirtualAddressAlignment == 8 ? 8u : 4u;

    private static uint NameSize(ElfNote note)
    {
        var name = note.GetName();
        return name is null || (note.OmitName && name.Length == 0) ? 0 : (uint)Encoding.UTF8.GetByteCount(name) + 1;
    }

    private int Padding(ulong length) => (int)(AlignHelper.AlignUp(length, Alignment) - length);

    protected override unsafe void UpdateLayoutCore(ElfVisitorContext context)
    {
        ulong size = 0;
        foreach (var note in Entries)
        {
            // The first alignment includes the 12-byte header, which matters for 8-byte notes.
            size += AlignHelper.AlignUp((ulong)sizeof(ElfNative.Elf32_Nhdr) + NameSize(note), Alignment);
            size += AlignHelper.AlignUp((ulong)note.GetDescriptorSize(), Alignment);
        }
        Size = size;
    }

    public override unsafe void Read(ElfReader reader)
    {
        if (!reader.TrySeek(Position, Size)) return;
        Entries.Clear();
        var headerSize = (ulong)sizeof(ElfNative.Elf32_Nhdr);
        var remaining = Size;
        while (remaining >= headerSize)
        {
            var start = reader.Position;
            if (!reader.TryReadData((int)headerSize, out ElfNative.Elf32_Nhdr header))
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_IncompleteNoteEntrySize, $"Incomplete note at offset {start}.");
                return;
            }

            var nameLength = reader.Decode(header.n_namesz);
            var descriptorLength = reader.Decode(header.n_descsz);
            var namePadding = Padding(headerSize + nameLength);
            var descriptorPadding = Padding(descriptorLength);
            var entrySize = headerSize + nameLength + (uint)namePadding + descriptorLength + (uint)descriptorPadding;
            if (entrySize > remaining || nameLength > Array.MaxLength || descriptorLength > Array.MaxLength)
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_IncompleteNoteEntrySize, $"Note at {start} exceeds its section or the supported size.");
                return;
            }

            var name = reader.ReadStringUTF8NullTerminated(nameLength);
            var note = CreateNote(reader, name, new ElfNoteTypeEx(reader.Decode(header.n_type)));
            note.OmitName = nameLength == 0;
            note.NamePadding = ReadPadding(reader, namePadding);
            note.ReadDescriptorInternal(reader, descriptorLength);
            if (reader.Diagnostics.HasErrors) return;
            note.DescriptorPadding = ReadPadding(reader, descriptorPadding);
            if (reader.Position - start != entrySize)
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_IncompleteNoteEntrySize, $"Incorrect number of bytes consumed by note at {start}.");
                return;
            }

            Entries.Add(note);
            remaining -= entrySize;
        }
        if (remaining != 0)
        {
            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_IncompleteNoteEntrySize, $"Incomplete note header: {remaining} bytes remaining.");
        }
    }

    private static byte[]? ReadPadding(ElfReader reader, int count)
    {
        if (count == 0) return null;
        Span<byte> padding = stackalloc byte[7];
        padding = padding[..count];
        reader.ReadExactly(padding);
        return padding.ContainsAnyExcept((byte)0) ? padding.ToArray() : null;
    }

    public override unsafe void Write(ElfWriter writer)
    {
        var start = writer.Position;
        foreach (var note in Entries)
        {
            var nameSize = NameSize(note);
            var descriptorSize = note.GetDescriptorSize();
            ElfNative.Elf32_Nhdr header;
            writer.Encode(out header.n_namesz, nameSize);
            writer.Encode(out header.n_descsz, descriptorSize);
            writer.Encode(out header.n_type, (uint)note.GetNoteType().Value);
            writer.Write(header);

            if (nameSize != 0) writer.WriteStringUTF8NullTerminated(note.GetName());
            WritePadding(writer, Padding((ulong)sizeof(ElfNative.Elf32_Nhdr) + nameSize), note.NamePadding);
            note.WriteDescriptorInternal(writer);
            WritePadding(writer, Padding(descriptorSize), note.DescriptorPadding);
        }
        Debug.Assert(writer.Position - start == Size);
    }

    private static void WritePadding(ElfWriter writer, int count, byte[]? original)
    {
        if (original?.Length == count) writer.Write(original.AsSpan());
        else writer.WriteZero(count);
    }

    private static ElfNote CreateNote(ElfReader reader, string name, ElfNoteType type)
    {
        if (name == "GNU")
        {
            switch (type)
            {
                case ElfNoteType.GNU_ABI_TAG:
                    return new ElfGnuNoteABITag();
                case ElfNoteType.GNU_BUILD_ID:
                    return new ElfGnuNoteBuildId();
            }
        }

        ElfNote? note = null;

        if (reader.Options.TryCreateNote != null)
        {
            note = reader.Options.TryCreateNote(name, type);
        }

        return note ?? new ElfCustomNote(name, type);
    }
}
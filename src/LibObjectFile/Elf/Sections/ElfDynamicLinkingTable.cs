// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LibObjectFile.Diagnostics;
using LibObjectFile.IO;

namespace LibObjectFile.Elf
{
    public class ElfDynamicLinkingTable : ElfSection
    {
        private bool _is32;

        public List<ElfDynamic> Entries { get; }

        public ElfDynamicLinkingTable() : base(ElfSectionType.DynamicLinking)
        {
            Name = ElfSectionSpecialType.Dynamic.GetDefaultName();
            Flags = ElfSectionSpecialType.Dynamic.GetSectionFlags();

            Entries = [];
        }

        /// <summary>
        /// Gets the dynamic string table (<c>.dynstr</c>) referenced by <see cref="ElfSection.Link"/>,
        /// or <c>null</c> when the link does not point to an <see cref="ElfStringTable"/>. Tags such as
        /// <see cref="ElfDynamicTag.Needed"/> store an offset into this table rather than the string itself.
        /// </summary>
        public ElfStringTable? StringTable => Link.Section as ElfStringTable;

        /// <summary>
        /// Returns <c>true</c> when the value of an entry with the given <paramref name="tag"/> is an offset
        /// into the linked string table (<see cref="StringTable"/>) rather than an address, size, or flag set.
        /// </summary>
        public static bool IsStringValueTag(ElfDynamicTag tag) => tag switch
        {
            ElfDynamicTag.Needed
                or ElfDynamicTag.SoName
                or ElfDynamicTag.RPath
                or ElfDynamicTag.RunPath
                or ElfDynamicTag.Config
                or ElfDynamicTag.DepAudit
                or ElfDynamicTag.Audit
                or ElfDynamicTag.Auxiliary
                or ElfDynamicTag.Filter => true,
            _ => false,
        };

        /// <summary>
        /// Resolves the string referenced by a string-valued entry (e.g. <see cref="ElfDynamicTag.Needed"/>)
        /// through the linked string table. Returns <c>false</c> when the entry is not string-valued or the
        /// linked string table is missing.
        /// </summary>
        public bool TryGetString(ElfDynamic entry, out string value)
        {
            if (entry.Tag is >= 0 and <= uint.MaxValue && entry.Value <= uint.MaxValue && IsStringValueTag(entry.TagType) && StringTable is { } stringTable)
            {
                return stringTable.TryGetString((uint)entry.Value, out value);
            }

            value = string.Empty;
            return false;
        }

        /// <summary>
        /// Enumerates the shared library names referenced by <see cref="ElfDynamicTag.Needed"/> entries,
        /// resolved through the linked string table. Yields nothing when the string table is missing.
        /// </summary>
        public IEnumerable<string> GetNeededLibraries()
        {
            foreach (var entry in Entries)
            {
                if (entry.Tag == ElfNative.DT_NULL) yield break;
                if (entry.Tag == ElfNative.DT_NEEDED && TryGetString(entry, out var name))
                {
                    yield return name;
                }
            }
        }

        /// <summary>Tries to resolve DT_SONAME in the linked string table.</summary>
        public bool TryGetSoname([NotNullWhen(true)] out string? soname) => TryGetName(ElfDynamicTag.SoName, out soname);

        /// <summary>Tries to resolve DT_RPATH in the linked string table.</summary>
        public bool TryGetRPath([NotNullWhen(true)] out string? rpath) => TryGetName(ElfDynamicTag.RPath, out rpath);

        /// <summary>Tries to resolve DT_RUNPATH in the linked string table.</summary>
        public bool TryGetRunPath([NotNullWhen(true)] out string? runpath) => TryGetName(ElfDynamicTag.RunPath, out runpath);

        /// <summary>Tries to get DT_FLAGS, distinguishing zero from an absent entry.</summary>
        public bool TryGetFlags(out ulong flags) => TryGetValue(ElfDynamicTag.Flags, out flags);

        /// <summary>Tries to get DT_FLAGS_1, distinguishing zero from an absent entry.</summary>
        public bool TryGetFlags1(out ulong flags1) => TryGetValue(ElfDynamicTag.Flags1, out flags1);

        private bool TryGetName(ElfDynamicTag tag, [NotNullWhen(true)] out string? name)
        {
            name = null;
            return TryGetValue(tag, out var value) && value <= uint.MaxValue &&
                   StringTable is { } table && table.TryGetString((uint)value, out name);
        }

        private bool TryGetValue(ElfDynamicTag tag, out ulong value)
        {
            foreach (var entry in Entries)
            {
                if (entry.Tag == ElfNative.DT_NULL) break;
                if (entry.Tag != (long)tag) continue;
                value = entry.Value;
                return true;
            }
            value = 0;
            return false;
        }

        /// <summary>
        /// Appends a <see cref="ElfDynamicTag.Needed"/> entry for <paramref name="libraryName"/>, adding the
        /// name to the linked string table. The entry is inserted before any trailing
        /// <see cref="ElfDynamicTag.Null"/> terminator so the table stays valid.
        /// </summary>
        /// <remarks>When building a new table, append <c>DT_NULL</c> after adding all tags.</remarks>
        /// <exception cref="ArgumentNullException">The library name is null.</exception>
        /// <exception cref="ArgumentException">The library name is empty or contains NUL.</exception>
        /// <exception cref="InvalidOperationException">The linked string table is missing or cannot grow.</exception>
        public void AddNeededLibrary(string libraryName)
        {
            ArgumentException.ThrowIfNullOrEmpty(libraryName);
            var stringTable = StringTable ?? throw new InvalidOperationException($"The {nameof(Link)} of this dynamic section must be set to an {nameof(ElfStringTable)} before adding a needed library");

            var offset = stringTable.GetOrCreateString(libraryName);

            int insertIndex = Entries.FindIndex(static entry => entry.Tag == ElfNative.DT_NULL);
            if (insertIndex < 0) insertIndex = Entries.Count;
            Entries.Insert(insertIndex, new ElfDynamic { Tag = (long)ElfDynamicTag.Needed, Value = offset });
        }

        /// <summary>
        /// Serializes <see cref="Entries"/> as raw <c>Elf32_Dyn</c>/<c>Elf64_Dyn</c> records to <paramref name="stream"/>,
        /// using the file class and byte order of the parent <see cref="ElfFile"/>. Standalone counterpart to the
        /// full-file write path, mirroring <see cref="ElfFile.Write(Stream)"/> at the section level.
        /// </summary>
        /// <exception cref="InvalidOperationException">The section is not attached to an <see cref="ElfFile"/>.</exception>
        /// <exception cref="InvalidDataException">The table has no DT_NULL terminator.</exception>
        public void Write(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            var elf = Parent ?? throw new InvalidOperationException($"The {nameof(ElfDynamicLinkingTable)} must be attached to an {nameof(ElfFile)} to determine the file class and byte order");
            if (!HasTerminator) throw new InvalidDataException("Missing DT_NULL in the dynamic table.");

            var writer = ElfWriter.Create(elf, stream);
            Write(writer);
        }

        /// <summary>
        /// Replaces <see cref="Entries"/> by reading raw <c>Elf32_Dyn</c>/<c>Elf64_Dyn</c> records from the whole of
        /// <paramref name="stream"/>, using the file class and byte order of the parent <see cref="ElfFile"/>.
        /// Standalone counterpart to the full-file read path, mirroring <see cref="ElfFile.Read(Stream, ElfReaderOptions)"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">The section is not attached to an <see cref="ElfFile"/>.</exception>
        /// <exception cref="InvalidDataException">The input has an invalid entry count, a partial entry or no DT_NULL terminator.</exception>
        public void Read(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            var elf = Parent ?? throw new InvalidOperationException($"The {nameof(ElfDynamicLinkingTable)} must be attached to an {nameof(ElfFile)} to determine the file class and byte order");

            var reader = ElfReader.Create(elf, stream, new ElfReaderOptions());
            reader.Position = 0;

            var entrySize = _is32 ? Unsafe.SizeOf<ElfNative.Elf32_Dyn>() : Unsafe.SizeOf<ElfNative.Elf64_Dyn>();
            if (stream.Length % entrySize != 0 || stream.Length / entrySize > Array.MaxLength)
                throw new InvalidDataException("Invalid dynamic table size.");
            var numberOfEntries = (int)(stream.Length / entrySize);

            if (!ReadSectionEntries(reader, numberOfEntries))
                throw new InvalidDataException("Missing DT_NULL in the dynamic table.");
        }

        private bool HasTerminator => Entries.Exists(static entry => entry.Tag == ElfNative.DT_NULL);

        public override void Verify(ElfVisitorContext context)
        {
            base.Verify(context);
            if (!HasTerminator) context.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, "Missing DT_NULL in SHT_DYNAMIC.");
        }

        protected override void UpdateLayoutCore(ElfVisitorContext context)
        {
            base.UpdateLayoutCore(context);

            var numberOfEntries = Entries.Count;

            base.Size = (ulong)numberOfEntries * base.TableEntrySize;
        }

        public override void Read(ElfReader reader)
        {
            if (!reader.TrySeekTable(this, out var numberOfEntries)) return;
            if (!ReadSectionEntries(reader, numberOfEntries))
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, "Missing DT_NULL in SHT_DYNAMIC.");
        }

        private bool ReadSectionEntries(ElfReader reader, int count)
        {
            Entries.Clear();
            Entries.EnsureCapacity(count);
            ReadEntries(reader, Entries, _is32, count, stopAtNull: false);
            return HasTerminator;
        }

        internal static List<ElfDynamic>? ReadSegmentEntries(ElfReader reader, ElfSegment segment)
        {
            bool is32 = reader.File.FileClass == ElfFileClass.Is32;
            var stride = (ulong)(is32 ? Unsafe.SizeOf<ElfNative.Elf32_Dyn>() : Unsafe.SizeOf<ElfNative.Elf64_Dyn>());
            var count = segment.Size / stride;
            if (count == 0 || count > (ulong)Array.MaxLength || segment.Size % stride != 0)
            {
                reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, $"Invalid PT_DYNAMIC size {segment.Size} for {stride}-byte entries.");
                return null;
            }

            if (!reader.TrySeek(segment.Position, segment.Size)) return null;
            // Avoid repeated growth for typical tables without reserving arbitrary padding beyond DT_NULL.
            var entries = new List<ElfDynamic>((int)Math.Min(count, 64UL));
            ReadEntries(reader, entries, is32, (int)count, stopAtNull: true);
            if (entries[^1].Tag == ElfNative.DT_NULL) return entries;

            reader.Diagnostics.Error(DiagnosticId.ELF_ERR_InvalidDynamicTable, "Missing DT_NULL in PT_DYNAMIC.");
            return null;
        }

        private static void ReadEntries(ElfReader reader, List<ElfDynamic> entries, bool is32, int count, bool stopAtNull)
        {
            if (is32)
            {
                using var batch = new BatchDataReader<ElfNative.Elf32_Dyn>(reader.Stream, count);
                while (batch.HasNext())
                {
                    ref var raw = ref batch.Read();
                    var entry = new ElfDynamic { Tag = reader.Decode(raw.d_tag), Value = reader.Decode(raw.d_un.d_val) };
                    entries.Add(entry);
                    if (stopAtNull && entry.Tag == ElfNative.DT_NULL) break;
                }
            }
            else
            {
                using var batch = new BatchDataReader<ElfNative.Elf64_Dyn>(reader.Stream, count);
                while (batch.HasNext())
                {
                    ref var raw = ref batch.Read();
                    var entry = new ElfDynamic { Tag = reader.Decode(raw.d_tag), Value = reader.Decode(raw.d_un.d_val) };
                    entries.Add(entry);
                    if (stopAtNull && entry.Tag == ElfNative.DT_NULL) break;
                }
            }
        }

        public override void Write(ElfWriter writer)
        {
            if (_is32)
                Write32(writer);
            else
                Write64(writer);
        }

        private void Write32(ElfWriter writer)
        {
            var entries = CollectionsMarshal.AsSpan(Entries);
            using var batch = new BatchDataWriter<ElfNative.Elf32_Dyn>(writer.Stream, entries.Length);
            var dyn = new ElfNative.Elf32_Dyn();
            for (int i = 0; i < entries.Length; i++)
            {
                ref var entry = ref entries[i];

                writer.Encode(out dyn.d_tag, (int)entry.Tag);
                writer.Encode(out dyn.d_un.d_val, (uint)entry.Value);

                batch.Write(dyn);
            }
        }

        private void Write64(ElfWriter writer)
        {
            var entries = CollectionsMarshal.AsSpan(Entries);
            using var batch = new BatchDataWriter<ElfNative.Elf64_Dyn>(writer.Stream, entries.Length);
            var dyn = new ElfNative.Elf64_Dyn();
            for (int i = 0; i < entries.Length; i++)
            {
                ref var entry = ref entries[i];

                writer.Encode(out dyn.d_tag, entry.Tag);
                writer.Encode(out dyn.d_un.d_val, entry.Value);

                batch.Write(dyn);
            }
        }

        protected override unsafe void ValidateParent(ObjectElement parent)
        {
            base.ValidateParent(parent);

            var elf = (ElfFile)parent;
            _is32 = elf.FileClass == ElfFileClass.Is32;

            BaseTableEntrySize = (uint)(_is32 ? sizeof(ElfNative.Elf32_Dyn) : sizeof(ElfNative.Elf64_Dyn));
            AdditionalTableEntrySize = 0;
        }

        internal override unsafe void InitializeEntrySizeFromRead(DiagnosticBag diagnostics, ulong entrySize, bool is32)
        {
            _is32 = is32;

            if (is32)
            {
                if (entrySize != (ulong)sizeof(ElfNative.Elf32_Dyn))
                    diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionEntrySize, $"Invalid size [{entrySize}] for dynamic entry. Expecting to be equal to [{sizeof(ElfNative.Elf32_Dyn)}] bytes.");
                else
                {
                    BaseTableEntrySize = (uint)sizeof(ElfNative.Elf32_Dyn);
                    AdditionalTableEntrySize = 0;
                }
            }
            else
            {
                if (entrySize != (ulong)sizeof(ElfNative.Elf64_Dyn))
                    diagnostics.Error(DiagnosticId.ELF_ERR_InvalidSectionEntrySize, $"Invalid size [{entrySize}] for dynamic entry. Expecting to be equal to [{sizeof(ElfNative.Elf64_Dyn)}] bytes.");
                else
                {
                    BaseTableEntrySize = (uint)sizeof(ElfNative.Elf64_Dyn);
                    AdditionalTableEntrySize = 0;
                }
            }
        }
    }
}
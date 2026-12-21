// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See the license.txt file in the project root for more information.

using System;

namespace LibObjectFile.Elf;

/// <summary>
/// Defines a segment type
/// </summary>
public readonly struct ElfSegmentType : IEquatable<ElfSegmentType>
{
    public ElfSegmentType(uint value)
    {
        Value = value;
    }

    public ElfSegmentType(ElfSegmentTypeCore value)
    {
        Value = (uint)value;
    }
        
    /// <summary>GNU exception frame header (PT_GNU_EH_FRAME).</summary>
    public static ElfSegmentType GnuEhFrame => new(ElfNative.PT_GNU_EH_FRAME);

    /// <summary>GNU stack permission request (PT_GNU_STACK).</summary>
    public static ElfSegmentType GnuStack => new(ElfNative.PT_GNU_STACK);

    /// <summary>Memory made read-only after relocation (PT_GNU_RELRO).</summary>
    public static ElfSegmentType GnuRelRo => new(ElfNative.PT_GNU_RELRO);

    /// <summary>GNU property notes (PT_GNU_PROPERTY).</summary>
    public static ElfSegmentType GnuProperty => new(ElfNative.PT_GNU_PROPERTY);

    /// <summary>GNU SFrame unwinding data (PT_GNU_SFRAME).</summary>
    public static ElfSegmentType GnuSFrame => new(ElfNative.PT_GNU_SFRAME);

    public readonly uint Value;

    public bool Equals(ElfSegmentType other)
    {
        return Value == other.Value;
    }

    public override bool Equals(object? obj)
    {
        return obj is ElfSegmentType other && Equals(other);
    }

    public override int GetHashCode()
    {
        return (int) Value;
    }

    public static bool operator ==(ElfSegmentType left, ElfSegmentType right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(ElfSegmentType left, ElfSegmentType right)
    {
        return !left.Equals(right);
    }

    public override string ToString()
    {
        if (Value is >= ElfNative.PT_GNU_EH_FRAME and <= ElfNative.PT_GNU_SFRAME) return ElfPrinter.GetElfSegmentType(this);
        return Value < ElfNative.PT_NUM ? $"SegmentType {((ElfSegmentTypeCore) Value)}" : $"SegmentType 0x{Value:X8}";
    }
        
    public static implicit operator ElfSegmentType(ElfSegmentTypeCore segmentTypeCore)
    {
        return new ElfSegmentType(segmentTypeCore);
    }
}
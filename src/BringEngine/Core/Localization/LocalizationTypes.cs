using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using BringEngine.Core.Memory;

namespace BringEngine.Core.Localization;

/// <summary>
/// Policy applied by <see cref="LocalizationSystem.GetUtf8(in LocalizationTable, StringId, ReadOnlySpan{byte})"/>
/// and <see cref="LocalizationSystem.ResolveTextUtf8"/> when a localization key is not found in any locale in the fallback chain.
/// </summary>
public enum LocMissingKeyPolicy : byte
{
    /// <summary>Return an empty UTF-8 span when missing (default, matching <c>StringTable.Get</c>).</summary>
    Empty = 0,

    /// <summary>Return the key's UTF-8 name when available (zero-GC slice from master key pool or <c>@loc:</c> input).</summary>
    KeyName = 1,

    /// <summary>Return a fixed <c>"[MISSING]"</c> UTF-8 indicator span (0 GC).</summary>
    MissingIndicator = 2,
}

/// <summary>
/// Controls header row handling when parsing per-locale (<c>key,value</c>) CSV files.
/// </summary>
public enum LocCsvHeaderMode : byte
{
    /// <summary>Automatically detect whether row 1 is a <c>key,value</c> header row (default).</summary>
    Auto = 0,

    /// <summary>Always treat the first non-blank, non-comment row as a header row.</summary>
    HasHeader = 1,

    /// <summary>Never treat row 1 as a header row; parse all non-blank, non-comment rows as <c>key,value</c> data.</summary>
    NoHeader = 2,
}

/// <summary>
/// Value kind stored inside an unmanaged <see cref="LocArg"/> formatting argument.
/// </summary>
public enum LocArgKind : byte
{
    None = 0,
    Int64 = 1,
    UInt64 = 2,
    Float = 3,
    Double = 4,
    Bool = 5,
    Utf8Ptr = 6,
    InlineUtf8 = 7,
    LocKey = 8,
}

/// <summary>
/// Compact 16-byte unmanaged BCP-47 locale tag (e.g. <c>"en"</c>, <c>"ja"</c>, <c>"zh-CN"</c>, <c>"zh-Hans-CN"</c>, <c>"tr"</c>, <c>"de"</c>).
/// Normalizes separators (<c>'_'</c> -&gt; <c>'-'</c>) and canonical BCP-47 casing on construction with 0 GC allocations.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LocaleCode : IEquatable<LocaleCode>
{
    public const int MaxBytes = 15;

    public byte Length;
    public fixed byte Data[MaxBytes];

    public readonly bool IsEmpty => Length == 0;

    /// <summary>
    /// Creates a canonical BCP-47 <see cref="LocaleCode"/> from UTF-16 text (0 GC).
    /// Replaces <c>'_'</c> with <c>'-'</c>, trims surrounding ASCII whitespace and edge separators,
    /// rejects any character outside <c>[A-Za-z0-9_-]</c> or tags exceeding <see cref="MaxBytes"/>,
    /// and normalizes subtag casing.
    /// </summary>
    public static LocaleCode From(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return default;
        }

        int start = 0;
        int end = text.Length;

        while (start < end && IsAsciiWhitespace(text[start]))
        {
            start++;
        }

        while (end > start && IsAsciiWhitespace(text[end - 1]))
        {
            end--;
        }

        if (start >= end)
        {
            return default;
        }

        // Validate every remaining character strictly so malformed tags / prose headers are rejected
        for (int i = start; i < end; i++)
        {
            char c = text[i];
            if (c > 0x7F)
            {
                return default;
            }

            byte b = (byte)c;
            if (!IsLocaleChar(b) && b != (byte)'_')
            {
                return default;
            }
        }

        // Trim leading and trailing '-' / '_' before copying into bounded canonical buffer
        while (start < end && (text[start] == '-' || text[start] == '_'))
        {
            start++;
        }

        while (end > start && (text[end - 1] == '-' || text[end - 1] == '_'))
        {
            end--;
        }

        if (start >= end)
        {
            return default;
        }

        byte* buf = stackalloc byte[MaxBytes];
        int len = 0;
        bool prevDash = false;
        for (int i = start; i < end; i++)
        {
            byte b = (byte)text[i];
            if (b == (byte)'_')
            {
                b = (byte)'-';
            }

            if (b == (byte)'-')
            {
                if (prevDash)
                {
                    continue;
                }

                prevDash = true;
            }
            else
            {
                prevDash = false;
            }

            if (len >= MaxBytes)
            {
                return default;
            }

            buf[len++] = b;
        }

        return BuildCanonical(new ReadOnlySpan<byte>(buf, len));
    }

    /// <summary>
    /// Creates a canonical BCP-47 <see cref="LocaleCode"/> from UTF-8 bytes (0 GC).
    /// Replaces <c>'_'</c> with <c>'-'</c>, trims surrounding ASCII whitespace and edge separators,
    /// rejects any character outside <c>[A-Za-z0-9_-]</c> or tags exceeding <see cref="MaxBytes"/>,
    /// and normalizes subtag casing.
    /// </summary>
    public static LocaleCode FromUtf8(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
        {
            return default;
        }

        int start = 0;
        int end = utf8.Length;

        while (start < end && IsAsciiWhitespaceByte(utf8[start]))
        {
            start++;
        }

        while (end > start && IsAsciiWhitespaceByte(utf8[end - 1]))
        {
            end--;
        }

        if (start >= end)
        {
            return default;
        }

        for (int i = start; i < end; i++)
        {
            byte b = utf8[i];
            if (!IsLocaleChar(b) && b != (byte)'_')
            {
                return default;
            }
        }

        while (start < end && (utf8[start] == (byte)'-' || utf8[start] == (byte)'_'))
        {
            start++;
        }

        while (end > start && (utf8[end - 1] == (byte)'-' || utf8[end - 1] == (byte)'_'))
        {
            end--;
        }

        if (start >= end)
        {
            return default;
        }

        byte* buf = stackalloc byte[MaxBytes];
        int len = 0;
        bool prevDash = false;
        for (int i = start; i < end; i++)
        {
            byte b = utf8[i];
            if (b == (byte)'_')
            {
                b = (byte)'-';
            }

            if (b == (byte)'-')
            {
                if (prevDash)
                {
                    continue;
                }

                prevDash = true;
            }
            else
            {
                prevDash = false;
            }

            if (len >= MaxBytes)
            {
                return default;
            }

            buf[len++] = b;
        }

        return BuildCanonical(new ReadOnlySpan<byte>(buf, len));
    }

    /// <summary>
    /// Computes the deterministic case-insensitive <see cref="StringId"/> for this locale (hashed as lowercase ASCII).
    /// </summary>
    public readonly StringId ToStringId()
    {
        if (Length == 0)
        {
            return StringId.Empty;
        }

        byte* lower = stackalloc byte[MaxBytes];
        int len = Length > MaxBytes ? MaxBytes : Length;
        fixed (byte* src = Data)
        {
            for (int i = 0; i < len; i++)
            {
                byte b = src[i];
                lower[i] = (b >= (byte)'A' && b <= (byte)'Z') ? (byte)(b + 32) : b;
            }
        }

        return StringId.HashUtf8(new ReadOnlySpan<byte>(lower, len));
    }

    /// <summary>
    /// Strips the last BCP-47 subtag (e.g. <c>"zh-Hans-CN"</c> -&gt; <c>"zh-Hans"</c> -&gt; <c>"zh"</c>).
    /// Returns false when no parent subtag exists.
    /// </summary>
    public readonly bool TryGetParent(out LocaleCode parent)
    {
        parent = default;
        int len = Length > MaxBytes ? MaxBytes : Length;
        if (len <= 0)
        {
            return false;
        }

        fixed (byte* src = Data)
        {
            int dash = -1;
            for (int i = len - 1; i >= 0; i--)
            {
                if (src[i] == (byte)'-')
                {
                    dash = i;
                    break;
                }
            }

            if (dash <= 0)
            {
                return false;
            }

            parent.Length = (byte)dash;
            for (int i = 0; i < dash; i++)
            {
                parent.Data[i] = src[i];
            }

            return true;
        }
    }

    /// <summary>
    /// Copies the canonical UTF-8 bytes into <paramref name="dst"/> (0 GC) and returns the number of bytes written.
    /// </summary>
    public readonly int CopyUtf8(Span<byte> dst)
    {
        int len = Length > MaxBytes ? MaxBytes : Length;
        if (len <= 0 || dst.IsEmpty)
        {
            return 0;
        }

        int copy = len <= dst.Length ? len : dst.Length;
        fixed (byte* src = Data)
        {
            new ReadOnlySpan<byte>(src, copy).CopyTo(dst);
        }

        return copy;
    }

    public readonly bool Equals(LocaleCode other)
    {
        if (Length != other.Length)
        {
            return false;
        }

        int len = Length > MaxBytes ? MaxBytes : Length;
        fixed (byte* a = Data)
        {
            byte* b = other.Data;
            for (int i = 0; i < len; i++)
            {
                if (ToLowerAscii(a[i]) != ToLowerAscii(b[i]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public override readonly bool Equals(object? obj) => obj is LocaleCode other && Equals(other);

    public override readonly int GetHashCode() => ToStringId().GetHashCode();

    public static bool operator ==(LocaleCode a, LocaleCode b) => a.Equals(b);

    public static bool operator !=(LocaleCode a, LocaleCode b) => !a.Equals(b);

    public override readonly string ToString()
    {
        if (Length == 0)
        {
            return string.Empty;
        }

        int len = Length > MaxBytes ? MaxBytes : Length;
        fixed (byte* src = Data)
        {
            return Encoding.UTF8.GetString(src, len);
        }
    }

    private static LocaleCode BuildCanonical(ReadOnlySpan<byte> raw)
    {
        LocaleCode result = default;
        if (raw.IsEmpty)
        {
            return result;
        }

        // Trim leading/trailing hyphens and collapse repeated hyphens
        int outLen = 0;
        int subtagIndex = 0;
        int pos = 0;

        while (pos < raw.Length && outLen < MaxBytes)
        {
            while (pos < raw.Length && raw[pos] == (byte)'-')
            {
                pos++;
            }

            if (pos >= raw.Length)
            {
                break;
            }

            int segStart = pos;
            while (pos < raw.Length && raw[pos] != (byte)'-')
            {
                pos++;
            }

            int segLen = pos - segStart;
            if (segLen <= 0)
            {
                continue;
            }

            if (outLen > 0)
            {
                if (outLen + 1 >= MaxBytes)
                {
                    break;
                }

                result.Data[outLen++] = (byte)'-';
            }

            bool allLetters = true;
            for (int i = 0; i < segLen; i++)
            {
                if (!IsAsciiLetter(raw[segStart + i]))
                {
                    allLetters = false;
                    break;
                }
            }

            // BCP-47 canonical casing:
            // subtag 0 (language): lowercase ("zh", "en", "ja")
            // 2-letter region subtag: UPPERCASE ("CN", "US", "JP")
            // 4-letter script subtag: TitleCase ("Hans", "Hant", "Latn")
            // all other subtags: lowercase
            bool upperAll = subtagIndex > 0 && segLen == 2 && allLetters;
            bool titleCase = subtagIndex > 0 && segLen == 4 && allLetters;

            for (int i = 0; i < segLen && outLen < MaxBytes; i++)
            {
                byte b = raw[segStart + i];
                if (upperAll)
                {
                    result.Data[outLen++] = ToUpperAscii(b);
                }
                else if (titleCase)
                {
                    result.Data[outLen++] = i == 0 ? ToUpperAscii(b) : ToLowerAscii(b);
                }
                else
                {
                    result.Data[outLen++] = ToLowerAscii(b);
                }
            }

            subtagIndex++;
        }

        result.Length = (byte)outLen;
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiWhitespace(char c) => c == ' ' || c == '\t' || c == '\r' || c == '\n';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiWhitespaceByte(byte b) => b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiLetter(byte b) => (b >= (byte)'A' && b <= (byte)'Z') || (b >= (byte)'a' && b <= (byte)'z');

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLocaleChar(byte b)
        => IsAsciiLetter(b) || (b >= (byte)'0' && b <= (byte)'9') || b == (byte)'-';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ToLowerAscii(byte b) => (b >= (byte)'A' && b <= (byte)'Z') ? (byte)(b + 32) : b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ToUpperAscii(byte b) => (b >= (byte)'a' && b <= (byte)'z') ? (byte)(b - 32) : b;
}

/// <summary>
/// Options controlling RFC 4180 CSV localization parsing. Zero-initialized <c>default</c> represents standard defaults.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LocCsvOptions
{
    /// <summary>Field delimiter byte. <c>0</c> defaults to <c>','</c>.</summary>
    public byte Delimiter;

    /// <summary>When non-zero, decodes <c>\n</c>, <c>\r</c>, <c>\t</c>, and <c>\\</c> escape sequences inside values.</summary>
    public byte DecodeEscapeSequences;

    /// <summary>When <c>0</c> (default), empty value cells are treated as untranslated/missing so fallback &amp; audit work cleanly; set to <c>1</c> to store empty translations explicitly.</summary>
    public byte AllowEmptyValues;

    /// <summary>When <c>0</c> (default), normalizes embedded <c>\r\n</c> and <c>\r</c> inside quoted fields to <c>\n</c>; set to <c>1</c> to preserve verbatim bytes.</summary>
    public byte PreserveCrLf;

    /// <summary>When <c>0</c> (default), unquoted rows starting with <c>'#'</c> are skipped as comments; set to <c>1</c> to treat them as data rows.</summary>
    public byte DisableCommentRows;

    /// <summary>Header handling mode for per-locale CSV files (<see cref="LocCsvHeaderMode.Auto"/> by default).</summary>
    public LocCsvHeaderMode HeaderMode;

    public static LocCsvOptions Default => default;

    public readonly byte EffectiveDelimiter => Delimiter == 0 ? (byte)',' : Delimiter;
}

/// <summary>
/// Summary returned by CSV, directory, and <c>.bpack</c> localization loaders.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LocLoadResult
{
    public byte Success;
    public int FilesLoaded;
    public int LocalesAdded;
    public int EntriesLoaded;
    public int DuplicateKeyCount;
    public int SkippedRows;
    public int ErrorLine;
    public FixedString256 ErrorMessage;

    public readonly bool IsSuccess => Success != 0;
}

/// <summary>
/// Unmanaged zero-GC formatting argument for <see cref="LocalizationSystem.FormatUtf8(in LocalizationTable, StringId, Span{byte}, ReadOnlySpan{LocArg}, out int)"/>.
/// Supports positional (<c>{0}</c>) and optional named (<c>{name}</c>) placeholders for integers, floats/doubles,
/// booleans, UTF-8 byte spans/pointers, and nested localization keys.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LocArg
{
    public const byte DefaultPrecision = 0xFF;

    public StringId Name;
    public LocArgKind Kind;
    public byte Precision;
    private ushort _pad;
    public int Utf8Length;
    public long IntValue;
    public double FloatValue;
    public byte* Utf8Ptr;
    public FixedString64 InlineUtf8;

    public static LocArg FromInt(long value)
        => new LocArg { Kind = LocArgKind.Int64, Precision = DefaultPrecision, IntValue = value };

    public static LocArg FromInt(StringId name, long value)
        => new LocArg { Name = name, Kind = LocArgKind.Int64, Precision = DefaultPrecision, IntValue = value };

    public static LocArg FromInt(ReadOnlySpan<char> name, long value)
        => FromInt(StringId.Hash(name), value);

    public static LocArg FromUInt(ulong value)
        => new LocArg { Kind = LocArgKind.UInt64, Precision = DefaultPrecision, IntValue = unchecked((long)value) };

    public static LocArg FromUInt(StringId name, ulong value)
        => new LocArg { Name = name, Kind = LocArgKind.UInt64, Precision = DefaultPrecision, IntValue = unchecked((long)value) };

    public static LocArg FromUInt(ReadOnlySpan<char> name, ulong value)
        => FromUInt(StringId.Hash(name), value);

    public static LocArg FromFloat(float value, int decimals = -1)
        => new LocArg { Kind = LocArgKind.Float, Precision = ClampPrecision(decimals), FloatValue = value };

    public static LocArg FromFloat(StringId name, float value, int decimals = -1)
        => new LocArg { Name = name, Kind = LocArgKind.Float, Precision = ClampPrecision(decimals), FloatValue = value };

    public static LocArg FromFloat(ReadOnlySpan<char> name, float value, int decimals = -1)
        => FromFloat(StringId.Hash(name), value, decimals);

    public static LocArg FromDouble(double value, int decimals = -1)
        => new LocArg { Kind = LocArgKind.Double, Precision = ClampPrecision(decimals), FloatValue = value };

    public static LocArg FromDouble(StringId name, double value, int decimals = -1)
        => new LocArg { Name = name, Kind = LocArgKind.Double, Precision = ClampPrecision(decimals), FloatValue = value };

    public static LocArg FromDouble(ReadOnlySpan<char> name, double value, int decimals = -1)
        => FromDouble(StringId.Hash(name), value, decimals);

    public static LocArg FromBool(bool value)
        => new LocArg { Kind = LocArgKind.Bool, Precision = DefaultPrecision, IntValue = value ? 1L : 0L };

    public static LocArg FromBool(StringId name, bool value)
        => new LocArg { Name = name, Kind = LocArgKind.Bool, Precision = DefaultPrecision, IntValue = value ? 1L : 0L };

    public static LocArg FromBool(ReadOnlySpan<char> name, bool value)
        => FromBool(StringId.Hash(name), value);

    /// <summary>
    /// Creates a zero-copy UTF-8 argument referencing native or pinned memory of arbitrary length.
    /// Caller must keep <paramref name="ptr"/> alive for the duration of the <c>FormatUtf8</c> call.
    /// </summary>
    public static LocArg FromUtf8Ptr(byte* ptr, int length)
        => new LocArg { Kind = LocArgKind.Utf8Ptr, Precision = DefaultPrecision, Utf8Ptr = ptr, Utf8Length = length > 0 ? length : 0 };

    public static LocArg FromUtf8Ptr(StringId name, byte* ptr, int length)
        => new LocArg { Name = name, Kind = LocArgKind.Utf8Ptr, Precision = DefaultPrecision, Utf8Ptr = ptr, Utf8Length = length > 0 ? length : 0 };

    public static LocArg FromUtf8Ptr(ReadOnlySpan<char> name, byte* ptr, int length)
        => FromUtf8Ptr(StringId.Hash(name), ptr, length);

    public static LocArg FromUtf8Slice(NativeSlice<byte> slice)
        => FromUtf8Ptr(slice.Ptr, slice.Length);

    public static LocArg FromUtf8Slice(StringId name, NativeSlice<byte> slice)
        => FromUtf8Ptr(name, slice.Ptr, slice.Length);

    public static LocArg FromUtf8Slice(ReadOnlySpan<char> name, NativeSlice<byte> slice)
        => FromUtf8Ptr(StringId.Hash(name), slice.Ptr, slice.Length);

    /// <summary>
    /// Copies up to 60 UTF-8 bytes inline inside <see cref="LocArg"/> (0 GC, no <c>unsafe</c> or pinning required).
    /// Truncates safely on UTF-8 codepoint boundaries if longer than 60 bytes; use <see cref="FromUtf8Ptr(byte*, int)"/> for longer strings.
    /// </summary>
    public static LocArg FromUtf8(ReadOnlySpan<byte> utf8)
        => new LocArg { Kind = LocArgKind.InlineUtf8, Precision = DefaultPrecision, InlineUtf8 = FixedString64.FromUtf8(utf8) };

    public static LocArg FromUtf8(StringId name, ReadOnlySpan<byte> utf8)
        => new LocArg { Name = name, Kind = LocArgKind.InlineUtf8, Precision = DefaultPrecision, InlineUtf8 = FixedString64.FromUtf8(utf8) };

    public static LocArg FromUtf8(ReadOnlySpan<char> name, ReadOnlySpan<byte> utf8)
        => FromUtf8(StringId.Hash(name), utf8);

    /// <summary>
    /// Encodes up to 60 UTF-8 bytes inline from UTF-16 text (0 GC, no <c>unsafe</c> required).
    /// </summary>
    public static LocArg FromChars(ReadOnlySpan<char> text)
        => new LocArg { Kind = LocArgKind.InlineUtf8, Precision = DefaultPrecision, InlineUtf8 = FixedString64.From(text) };

    public static LocArg FromChars(StringId name, ReadOnlySpan<char> text)
        => new LocArg { Name = name, Kind = LocArgKind.InlineUtf8, Precision = DefaultPrecision, InlineUtf8 = FixedString64.From(text) };

    public static LocArg FromChars(ReadOnlySpan<char> name, ReadOnlySpan<char> text)
        => FromChars(StringId.Hash(name), text);

    /// <summary>
    /// References another localization key in the same <see cref="LocalizationTable"/> (resolved in active locale + fallback chain).
    /// </summary>
    public static LocArg FromLocKey(StringId locKey)
        => new LocArg { Kind = LocArgKind.LocKey, Precision = DefaultPrecision, IntValue = unchecked((long)locKey.Value) };

    public static LocArg FromLocKey(StringId name, StringId locKey)
        => new LocArg { Name = name, Kind = LocArgKind.LocKey, Precision = DefaultPrecision, IntValue = unchecked((long)locKey.Value) };

    public static LocArg FromLocKey(ReadOnlySpan<char> name, StringId locKey)
        => FromLocKey(StringId.Hash(name), locKey);

    private static byte ClampPrecision(int decimals)
    {
        if (decimals < 0)
        {
            return DefaultPrecision;
        }

        if (decimals > 9)
        {
            return 9;
        }

        return (byte)decimals;
    }
}

/// <summary>
/// Per-locale translation coverage summary produced by <see cref="LocalizationSystem.AuditLocaleCoverage"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LocCoverageReport
{
    public LocaleCode Locale;
    public int TotalKeys;
    public int TranslatedKeys;
    public int MissingKeys;
    public int FallbackCoveredKeys;
    public int UncoveredKeys;

    public readonly float CoverageRatio => TotalKeys > 0 ? (float)TranslatedKeys / TotalKeys : 1f;
}

/// <summary>
/// Identifies a single missing/untranslated key in a locale audit.
/// Pass to <see cref="LocalizationSystem.GetKeyNameUtf8(in LocalizationTable, in LocMissingKeyEntry)"/> to read its UTF-8 key text (0 GC).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LocMissingKeyEntry
{
    public StringId KeyId;
    public int KeyByteOffset;
    public int KeyByteLength;
    public byte CoveredByFallback;
}

/// <summary>
/// Master key metadata stored in <see cref="LocalizationTable.Keys"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LocKeyRecord
{
    public StringId KeyId;
    public int KeyByteOffset;
    public int KeyByteLength;
}

/// <summary>
/// Dense per-locale translation entry pointing into <see cref="LocalizationTable.StringPool"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LocEntryRecord
{
    public StringId KeyId;
    public int MasterKeyIndex;
    public int ByteOffset;
    public int ByteLength;
}

/// <summary>
/// Growable open-addressing native hash map (<c>ulong</c> -&gt; <c>int</c>) backed by a single tracked native block.
/// Zero managed references, zero GC on lookup, exact byte accounting in <see cref="NativeMemoryTracker"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LocNativeHashMap
{
    public byte* RawBuffer;
    public nuint AllocBytes;
    public int Capacity;
    public int Mask;
    public int Count;

    public readonly bool IsValid => RawBuffer != null && Capacity > 0;

    public static LocNativeHashMap Create(int initialEntries = 16)
    {
        if (initialEntries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialEntries));
        }

        int cap = ComputeCapacity(initialEntries);
        return AllocateBuffer(cap);
    }

    private static int ComputeCapacity(int minEntries)
    {
        long target = (long)(minEntries < 8 ? 8 : minEntries) * 2L;
        if (target > 0x0800_0000L)
        {
            throw new OutOfMemoryException($"LocNativeHashMap capacity {minEntries} exceeds maximum.");
        }

        int cap = 16;
        while (cap < target)
        {
            cap <<= 1;
        }

        return cap;
    }

    private static LocNativeHashMap AllocateBuffer(int capacity)
    {
        // Single contiguous 64-byte-aligned block:
        // [0 .. cap*8): ulong Keys
        // [cap*8 .. cap*12): int Values
        // [cap*12 .. cap*13): byte States (0 = empty, 1 = occupied)
        nuint bytes = (nuint)capacity * 13u;
        byte* raw = (byte*)NativeMemoryTracker.AlignedAllocZeroed(bytes, 64);
        return new LocNativeHashMap
        {
            RawBuffer = raw,
            AllocBytes = bytes,
            Capacity = capacity,
            Mask = capacity - 1,
            Count = 0,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly ulong* GetKeysPtr() => (ulong*)RawBuffer;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly int* GetValuesPtr() => (int*)(RawBuffer + (nuint)Capacity * 8u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly byte* GetStatesPtr() => RawBuffer + (nuint)Capacity * 12u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashSlot(ulong key, int mask)
    {
        key ^= key >> 33;
        key *= 0xff51afd7ed558ccdUL;
        key ^= key >> 33;
        key *= 0xc4ceb9fe1a85ec53UL;
        key ^= key >> 33;
        return (int)(key & (ulong)mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGet(ulong key, out int value)
    {
        if (RawBuffer == null || Capacity <= 0)
        {
            value = 0;
            return false;
        }

        ulong* keys = GetKeysPtr();
        int* values = GetValuesPtr();
        byte* states = GetStatesPtr();

        int slot = HashSlot(key, Mask);
        for (int probe = 0; probe < Capacity; probe++)
        {
            byte st = states[slot];
            if (st == 0)
            {
                value = 0;
                return false;
            }

            if (st == 1 && keys[slot] == key)
            {
                value = values[slot];
                return true;
            }

            slot = (slot + 1) & Mask;
        }

        value = 0;
        return false;
    }

    public void Set(ulong key, int value)
    {
        if (RawBuffer == null || Capacity <= 0)
        {
            this = AllocateBuffer(16);
        }
        else if ((Count + 1) * 2 >= Capacity)
        {
            Grow();
        }

        ulong* keys = GetKeysPtr();
        int* values = GetValuesPtr();
        byte* states = GetStatesPtr();

        int slot = HashSlot(key, Mask);
        for (int probe = 0; probe < Capacity; probe++)
        {
            byte st = states[slot];
            if (st == 0)
            {
                keys[slot] = key;
                values[slot] = value;
                states[slot] = 1;
                Count++;
                return;
            }

            if (st == 1 && keys[slot] == key)
            {
                values[slot] = value;
                return;
            }

            slot = (slot + 1) & Mask;
        }

        // Should never happen due to load factor check, but grow defensively
        Grow();
        Set(key, value);
    }

    public void Clear()
    {
        if (RawBuffer != null && Capacity > 0)
        {
            NativeMemory.Clear(GetStatesPtr(), (nuint)Capacity);
        }

        Count = 0;
    }

    public void Dispose()
    {
        if (RawBuffer != null)
        {
            NativeMemoryTracker.AlignedFree(RawBuffer, AllocBytes);
            RawBuffer = null;
        }

        AllocBytes = 0;
        Capacity = 0;
        Mask = 0;
        Count = 0;
    }

    private void Grow()
    {
        long nextCapLong = (long)Capacity * 2L;
        if (nextCapLong > 0x0800_0000L)
        {
            throw new OutOfMemoryException("LocNativeHashMap exceeded maximum capacity.");
        }

        LocNativeHashMap next = AllocateBuffer((int)nextCapLong);
        try
        {
            ulong* oldKeys = GetKeysPtr();
            int* oldValues = GetValuesPtr();
            byte* oldStates = GetStatesPtr();

            for (int i = 0; i < Capacity; i++)
            {
                if (oldStates[i] == 1)
                {
                    next.Set(oldKeys[i], oldValues[i]);
                }
            }
        }
        catch
        {
            next.Dispose();
            throw;
        }

        Dispose();
        this = next;
    }
}

/// <summary>
/// Per-locale entry container inside a <see cref="LocalizationTable"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LocaleBucket
{
    public LocaleCode Code;
    public StringId LocaleId;
    public NativeList<LocEntryRecord> Entries;
    public LocNativeHashMap KeyToEntryIndex;
}

/// <summary>
/// Unmanaged, explicitly disposable multi-locale UTF-8 string table backed by tracked native memory.
/// Zero managed references, zero GC allocations on hot lookup/resolve/format paths, and zero native leaks on <see cref="Dispose"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LocalizationTable
{
    public const int MaxFallbackChain = 8;

    public NativeList<byte> StringPool;
    public NativeList<LocKeyRecord> Keys;
    public LocNativeHashMap KeyIdToMasterIndex;
    public NativeList<LocaleBucket> Locales;
    public LocNativeHashMap LocaleIdToIndex;

    public LocaleCode ActiveLocale;
    public LocaleCode FallbackLocale;
    public fixed int FallbackChain[MaxFallbackChain];
    public int FallbackChainCount;

    public uint LocaleVersion;
    public LocMissingKeyPolicy MissingKeyPolicy;
    public byte Initialized;

    public readonly bool IsValid => Initialized != 0;

    public readonly bool IsEmpty => Initialized == 0 || Keys.Count == 0;

    public readonly int KeyCount => Keys.Count;

    public readonly int LocaleCount => Locales.Count;

    /// <summary>
    /// Creates an initialized <see cref="LocalizationTable"/> backed by growable native storage.
    /// Must be disposed via <see cref="Dispose"/> or <see cref="LocalizationSystem.Dispose"/> to reclaim all native memory.
    /// </summary>
    public static LocalizationTable Create(
        ReadOnlySpan<char> activeLocale = default,
        ReadOnlySpan<char> fallbackLocale = default,
        LocMissingKeyPolicy missingKeyPolicy = LocMissingKeyPolicy.Empty)
    {
        return LocalizationSystem.Create(activeLocale, fallbackLocale, missingKeyPolicy);
    }

    /// <summary>
    /// Releases all native buffers owned by this localization table (0 native leaks).
    /// Safe to call multiple times.
    /// </summary>
    public void Dispose()
    {
        LocalizationSystem.Dispose(ref this);
    }
}

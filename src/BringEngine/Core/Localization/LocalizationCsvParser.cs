using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;

namespace BringEngine.Core.Localization;

/// <summary>
/// Zero-OOP RFC 4180 UTF-8 CSV parser for Bring Engine localization sheets.
/// Stages parsed rows in temporary native buffers (freed cleanly in <c>finally</c>) so syntax errors never leave
/// <see cref="LocalizationTable"/> half-populated or leak native memory.
/// </summary>
internal static unsafe class LocalizationCsvParser
{
    [StructLayout(LayoutKind.Sequential)]
    private struct StagedCell
    {
        public int ByteOffset;
        public int ByteLength;
        public byte WasQuoted;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StagedRow
    {
        public int CellStart;
        public int CellCount;
        public int LineNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StagedSheet
    {
        public NativeList<byte> TextBuffer;
        public NativeList<StagedCell> Cells;
        public NativeList<StagedRow> Rows;

        public void Dispose()
        {
            TextBuffer.Dispose();
            Cells.Dispose();
            Rows.Dispose();
        }
    }

    private enum ColumnRole : byte
    {
        Ignore = 0,
        Key = 1,
        Locale = 2,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColumnBinding
    {
        public ColumnRole Role;
        public LocaleCode Locale;
        public int BucketIndex;
    }

    /// <summary>
    /// Parses a multi-column CSV sheet (<c>key,en,ja,zh-CN,...</c> with optional metadata columns) and merges it into <paramref name="table"/>.
    /// </summary>
    public static LocLoadResult ParseMultiColumn(
        ref LocalizationTable table,
        ReadOnlySpan<byte> csvUtf8,
        in LocCsvOptions options,
        LogState* log,
        ReadOnlySpan<char> sourceName)
    {
        LocLoadResult result = default;
        if (table.Initialized == 0)
        {
            result.ErrorMessage = FixedString256.From("LocalizationTable is not initialized.");
            return result;
        }

        ReadOnlySpan<byte> data = StripUtf8Bom(csvUtf8);
        if (data.IsEmpty)
        {
            result.Success = 1;
            result.FilesLoaded = 1;
            return result;
        }

        StagedSheet sheet = default;
        NativeList<ColumnBinding> colBindings = default;
        try
        {
            if (!StageCsvRows(data, in options, ref sheet, out int errLine, out FixedString256 errMsg))
            {
                result.ErrorLine = errLine;
                result.ErrorMessage = errMsg;
                LogParseError(log, sourceName, errLine, errMsg);
                return result;
            }

            if (sheet.Rows.Count == 0)
            {
                result.Success = 1;
                result.FilesLoaded = 1;
                return result;
            }

            ref readonly StagedRow headerRow = ref sheet.Rows[0];
            if (headerRow.CellCount < 2)
            {
                result.ErrorLine = headerRow.LineNumber;
                result.ErrorMessage = FixedString256.From("Multi-column localization CSV header must have at least 2 columns (key + locale).");
                LogParseError(log, sourceName, result.ErrorLine, result.ErrorMessage);
                return result;
            }

            colBindings = NativeList<ColumnBinding>.CreateGrowable(headerRow.CellCount);
            int keyCol = -1;
            int localeColCount = 0;

            // First pass over header: identify explicit key column & metadata columns
            for (int c = 0; c < headerRow.CellCount; c++)
            {
                ReadOnlySpan<byte> headerCell = TrimAsciiWhitespace(GetCellSpan(in sheet, headerRow.CellStart + c));
                ColumnBinding binding = default;

                if (keyCol < 0 && IsKeyColumnHeader(headerCell))
                {
                    binding.Role = ColumnRole.Key;
                    keyCol = c;
                }
                else if (headerCell.IsEmpty || IsMetadataColumnHeader(headerCell))
                {
                    binding.Role = ColumnRole.Ignore;
                }
                else
                {
                    LocaleCode code = LocaleCode.FromUtf8(headerCell);
                    if (!code.IsEmpty)
                    {
                        binding.Role = ColumnRole.Locale;
                        binding.Locale = code;
                        binding.BucketIndex = -1;
                        localeColCount++;
                    }
                    else
                    {
                        binding.Role = ColumnRole.Ignore;
                    }
                }

                colBindings.Add(in binding);
            }

            // Fallback: if no column was explicitly named "key"/"id", treat column 0 as the key column
            if (keyCol < 0)
            {
                if (colBindings[0].Role == ColumnRole.Locale)
                {
                    localeColCount--;
                }

                colBindings[0] = new ColumnBinding { Role = ColumnRole.Key };
                keyCol = 0;
            }

            if (localeColCount <= 0)
            {
                result.ErrorLine = headerRow.LineNumber;
                result.ErrorMessage = FixedString256.From("Multi-column localization CSV header contains no valid locale columns.");
                LogParseError(log, sourceName, result.ErrorLine, result.ErrorMessage);
                return result;
            }

            // Ensure locale buckets exist and warn once if duplicate locale headers exist
            int localesBefore = table.Locales.Count;
            int keysBefore = table.Keys.Count;
            bool duplicateHeaderWarned = false;
            byte* locBuf = stackalloc byte[LocaleCode.MaxBytes];
            for (int c = 0; c < colBindings.Count; c++)
            {
                if (colBindings[c].Role != ColumnRole.Locale)
                {
                    continue;
                }

                LocaleCode code = colBindings[c].Locale;
                for (int prev = 0; prev < c; prev++)
                {
                    if (colBindings[prev].Role == ColumnRole.Locale && colBindings[prev].Locale == code && !duplicateHeaderWarned && log != null)
                    {
                        duplicateHeaderWarned = true;
                        int locLen = code.CopyUtf8(new Span<byte>(locBuf, LocaleCode.MaxBytes));
                        LogSystem.Warn(log, $"Localization CSV '{sourceName}' has duplicate locale column '{new ReadOnlySpan<byte>(locBuf, locLen)}'; later column values overwrite earlier ones.");
                    }
                }

                ref ColumnBinding bindingRef = ref colBindings[c];
                bindingRef.BucketIndex = LocalizationSystem.GetOrCreateLocaleBucket(ref table, in code);
            }

            result.LocalesAdded = table.Locales.Count - localesBefore;

            bool allowEmpty = options.AllowEmptyValues != 0;
            FixedString64 firstDuplicateKey = default;
            int firstDuplicateLine = 0;

            for (int r = 1; r < sheet.Rows.Count; r++)
            {
                ref readonly StagedRow row = ref sheet.Rows[r];
                if (keyCol >= row.CellCount)
                {
                    result.SkippedRows++;
                    continue;
                }

                ReadOnlySpan<byte> keyBytes = GetCellSpan(in sheet, row.CellStart + keyCol);
                if (sheet.Cells[row.CellStart + keyCol].WasQuoted == 0)
                {
                    keyBytes = TrimAsciiWhitespace(keyBytes);
                }

                if (keyBytes.IsEmpty)
                {
                    result.SkippedRows++;
                    continue;
                }

                int masterKeyIdx = LocalizationSystem.GetOrCreateMasterKey(ref table, keyBytes, out StringId keyId);

                for (int c = 0; c < colBindings.Count; c++)
                {
                    if (colBindings[c].Role != ColumnRole.Locale)
                    {
                        continue;
                    }

                    if (c >= row.CellCount)
                    {
                        continue;
                    }

                    ReadOnlySpan<byte> valBytes = GetCellSpan(in sheet, row.CellStart + c);
                    if (valBytes.IsEmpty && !allowEmpty)
                    {
                        continue;
                    }

                    bool overwrote = LocalizationSystem.SetEntryInternal(
                        ref table,
                        colBindings[c].BucketIndex,
                        keyId,
                        masterKeyIdx,
                        valBytes);

                    result.EntriesLoaded++;
                    if (overwrote)
                    {
                        result.DuplicateKeyCount++;
                        if (firstDuplicateKey.Length == 0)
                        {
                            firstDuplicateKey = FixedString64.FromUtf8(keyBytes);
                            firstDuplicateLine = row.LineNumber;
                        }
                    }
                }
            }

            if (result.LocalesAdded > 0 || result.EntriesLoaded > 0 || table.Keys.Count != keysBefore)
            {
                LocalizationSystem.RebuildFallbackChain(ref table);
                LocalizationSystem.BumpVersion(ref table);
            }

            result.Success = 1;
            result.FilesLoaded = 1;

            LogLoadSummary(log, sourceName, default, in result, in firstDuplicateKey, firstDuplicateLine);
            return result;
        }
        finally
        {
            colBindings.Dispose();
            sheet.Dispose();
        }
    }

    /// <summary>
    /// Parses a per-locale CSV (<c>key,value</c>) into a specific locale bucket, supporting additive merges across files.
    /// </summary>
    public static LocLoadResult ParsePerLocale(
        ref LocalizationTable table,
        in LocaleCode locale,
        ReadOnlySpan<byte> csvUtf8,
        in LocCsvOptions options,
        LogState* log,
        ReadOnlySpan<char> sourceName)
    {
        LocLoadResult result = default;
        if (table.Initialized == 0)
        {
            result.ErrorMessage = FixedString256.From("LocalizationTable is not initialized.");
            return result;
        }

        if (locale.IsEmpty)
        {
            result.ErrorMessage = FixedString256.From("Per-locale CSV load requires a non-empty locale code.");
            return result;
        }

        ReadOnlySpan<byte> data = StripUtf8Bom(csvUtf8);
        if (data.IsEmpty)
        {
            result.Success = 1;
            result.FilesLoaded = 1;
            return result;
        }

        StagedSheet sheet = default;
        try
        {
            if (!StageCsvRows(data, in options, ref sheet, out int errLine, out FixedString256 errMsg))
            {
                result.ErrorLine = errLine;
                result.ErrorMessage = errMsg;
                LogParseError(log, sourceName, errLine, errMsg);
                return result;
            }

            if (sheet.Rows.Count == 0)
            {
                result.Success = 1;
                result.FilesLoaded = 1;
                return result;
            }

            int startRow = 0;
            int keyCol = 0;
            int valueCol = 1;

            ref readonly StagedRow firstRow = ref sheet.Rows[0];
            bool treatAsHeader = false;
            if (options.HeaderMode == LocCsvHeaderMode.HasHeader)
            {
                treatAsHeader = true;
            }
            else if (options.HeaderMode == LocCsvHeaderMode.Auto && firstRow.CellCount >= 2)
            {
                treatAsHeader = LooksLikePerLocaleHeader(in sheet, in firstRow, in locale);
            }

            if (treatAsHeader)
            {
                startRow = 1;
                ResolvePerLocaleHeaderColumns(in sheet, in firstRow, in locale, out keyCol, out valueCol);
            }

            int localesBefore = table.Locales.Count;
            int keysBefore = table.Keys.Count;
            int bucketIdx = LocalizationSystem.GetOrCreateLocaleBucket(ref table, in locale);
            result.LocalesAdded = table.Locales.Count - localesBefore;

            bool allowEmpty = options.AllowEmptyValues != 0;
            FixedString64 firstDuplicateKey = default;
            int firstDuplicateLine = 0;

            for (int r = startRow; r < sheet.Rows.Count; r++)
            {
                ref readonly StagedRow row = ref sheet.Rows[r];
                if (keyCol >= row.CellCount)
                {
                    result.SkippedRows++;
                    continue;
                }

                ReadOnlySpan<byte> keyBytes = GetCellSpan(in sheet, row.CellStart + keyCol);
                if (sheet.Cells[row.CellStart + keyCol].WasQuoted == 0)
                {
                    keyBytes = TrimAsciiWhitespace(keyBytes);
                }

                if (keyBytes.IsEmpty)
                {
                    result.SkippedRows++;
                    continue;
                }

                int masterKeyIdx = LocalizationSystem.GetOrCreateMasterKey(ref table, keyBytes, out StringId keyId);
                ReadOnlySpan<byte> valBytes = valueCol < row.CellCount
                    ? GetCellSpan(in sheet, row.CellStart + valueCol)
                    : ReadOnlySpan<byte>.Empty;

                if (valBytes.IsEmpty && !allowEmpty)
                {
                    continue;
                }

                bool overwrote = LocalizationSystem.SetEntryInternal(ref table, bucketIdx, keyId, masterKeyIdx, valBytes);
                result.EntriesLoaded++;
                if (overwrote)
                {
                    result.DuplicateKeyCount++;
                    if (firstDuplicateKey.Length == 0)
                    {
                        firstDuplicateKey = FixedString64.FromUtf8(keyBytes);
                        firstDuplicateLine = row.LineNumber;
                    }
                }
            }

            if (result.LocalesAdded > 0 || result.EntriesLoaded > 0 || table.Keys.Count != keysBefore)
            {
                LocalizationSystem.RebuildFallbackChain(ref table);
                LocalizationSystem.BumpVersion(ref table);
            }

            result.Success = 1;
            result.FilesLoaded = 1;

            LogLoadSummary(log, sourceName, in locale, in result, in firstDuplicateKey, firstDuplicateLine);
            return result;
        }
        finally
        {
            sheet.Dispose();
        }
    }

    /// <summary>
    /// Inspects the first non-blank, non-comment header row of a CSV buffer to determine whether it is a
    /// per-locale (<c>key,value</c>) file vs a multi-column (<c>key,en,ja,...</c>) sheet.
    /// </summary>
    public static bool DetectPerLocaleCsv(ReadOnlySpan<byte> csvUtf8, in LocCsvOptions options, bool hasFilenameLocale = false)
    {
        if (options.HeaderMode == LocCsvHeaderMode.NoHeader)
        {
            return true;
        }

        ReadOnlySpan<byte> data = StripUtf8Bom(csvUtf8);
        if (data.IsEmpty)
        {
            return false;
        }

        StagedSheet sheet = default;
        try
        {
            // Stage only the first row to inspect headers with minimal work
            if (!StageCsvRows(data, in options, ref sheet, out _, out _, maxRows: 1) || sheet.Rows.Count == 0)
            {
                return false;
            }

            ref readonly StagedRow header = ref sheet.Rows[0];
            if (header.CellCount < 2)
            {
                return false;
            }

            bool hasKeyHeader = false;
            bool hasValueHeader = false;
            int nonMetadataCols = 0;

            for (int c = 0; c < header.CellCount; c++)
            {
                ReadOnlySpan<byte> cell = TrimAsciiWhitespace(GetCellSpan(in sheet, header.CellStart + c));
                if (cell.IsEmpty || IsMetadataColumnHeader(cell))
                {
                    continue;
                }

                if (IsKeyColumnHeader(cell))
                {
                    hasKeyHeader = true;
                }
                else if (IsValueColumnHeader(cell))
                {
                    hasValueHeader = true;
                }
                else
                {
                    nonMetadataCols++;
                }
            }

            // Explicit "key,value" (with optional metadata columns) -> per-locale CSV
            if (hasKeyHeader && hasValueHeader && nonMetadataCols == 0)
            {
                return true;
            }

            // Headerless 2-column data where column 0 is not an explicit "key"/"id" header
            if (!hasKeyHeader && header.CellCount == 2)
            {
                if (hasFilenameLocale)
                {
                    return true;
                }

                ReadOnlySpan<byte> col0 = TrimAsciiWhitespace(GetCellSpan(in sheet, header.CellStart));
                if (LooksLikeDataKeyToken(col0))
                {
                    return true;
                }

                ReadOnlySpan<byte> col1 = TrimAsciiWhitespace(GetCellSpan(in sheet, header.CellStart + 1));
                if (!LooksLikeLocaleHeaderToken(col1))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            sheet.Dispose();
        }
    }

    private static bool StageCsvRows(
        ReadOnlySpan<byte> data,
        in LocCsvOptions options,
        ref StagedSheet sheet,
        out int errorLine,
        out FixedString256 errorMessage,
        int maxRows = int.MaxValue)
    {
        errorLine = 0;
        errorMessage = default;

        byte delimiter = options.EffectiveDelimiter;
        if (delimiter == (byte)'"' || delimiter == (byte)'\r' || delimiter == (byte)'\n')
        {
            errorLine = 1;
            errorMessage = FixedString256.From("Invalid CSV delimiter: cannot be '\"', CR, or LF.");
            return false;
        }

        int initialTextCap = data.Length < 4096 ? data.Length : 4096;
        if (initialTextCap < 64)
        {
            initialTextCap = 64;
        }

        sheet.TextBuffer = NativeList<byte>.CreateGrowable(initialTextCap);
        sheet.Cells = NativeList<StagedCell>.CreateGrowable(64);
        sheet.Rows = NativeList<StagedRow>.CreateGrowable(16);

        bool decodeEscapes = options.DecodeEscapeSequences != 0;
        bool preserveCrLf = options.PreserveCrLf != 0;
        bool skipComments = options.DisableCommentRows == 0;

        int pos = 0;
        int len = data.Length;
        int line = 1;

        while (pos < len && sheet.Rows.Count < maxRows)
        {
            // Skip completely blank lines (empty or horizontal spaces/tabs not matching delimiter followed by EOL/EOF)
            int scan = pos;
            while (scan < len && data[scan] != delimiter && (data[scan] == (byte)' ' || data[scan] == (byte)'\t'))
            {
                scan++;
            }

            if (scan >= len)
            {
                break;
            }

            if (data[scan] == (byte)'\r' || data[scan] == (byte)'\n')
            {
                pos = ConsumeLineEnding(data, scan);
                line++;
                continue;
            }

            // Skip '#' comment rows (unquoted)
            if (skipComments && data[scan] == (byte)'#')
            {
                pos = scan + 1;
                while (pos < len && data[pos] != (byte)'\r' && data[pos] != (byte)'\n')
                {
                    pos++;
                }

                if (pos < len)
                {
                    pos = ConsumeLineEnding(data, pos);
                    line++;
                }

                continue;
            }

            int rowLine = line;
            int rowCellStart = sheet.Cells.Count;
            bool expectField = true;

            while (expectField)
            {
                expectField = false;
                int cellByteOffset = sheet.TextBuffer.Count;
                byte wasQuoted = 0;

                if (pos < len && data[pos] == (byte)'"')
                {
                    wasQuoted = 1;
                    pos++; // consume opening quote
                    bool closed = false;

                    while (pos < len)
                    {
                        byte b = data[pos];
                        if (b == (byte)'"')
                        {
                            if (pos + 1 < len && data[pos + 1] == (byte)'"')
                            {
                                sheet.TextBuffer.Add((byte)'"');
                                pos += 2;
                                continue;
                            }

                            pos++; // consume closing quote
                            closed = true;
                            break;
                        }

                        if (b == (byte)'\r')
                        {
                            if (pos + 1 < len && data[pos + 1] == (byte)'\n')
                            {
                                if (preserveCrLf)
                                {
                                    sheet.TextBuffer.Add((byte)'\r');
                                    sheet.TextBuffer.Add((byte)'\n');
                                }
                                else
                                {
                                    sheet.TextBuffer.Add((byte)'\n');
                                }

                                pos += 2;
                                line++;
                                continue;
                            }

                            sheet.TextBuffer.Add(preserveCrLf ? (byte)'\r' : (byte)'\n');
                            pos++;
                            line++;
                            continue;
                        }

                        if (b == (byte)'\n')
                        {
                            sheet.TextBuffer.Add((byte)'\n');
                            pos++;
                            line++;
                            continue;
                        }

                        if (decodeEscapes && b == (byte)'\\' && pos + 1 < len && TryDecodeEscape(data[pos + 1], out byte decoded))
                        {
                            sheet.TextBuffer.Add(decoded);
                            pos += 2;
                            continue;
                        }

                        sheet.TextBuffer.Add(b);
                        pos++;
                    }

                    if (!closed)
                    {
                        errorLine = rowLine;
                        errorMessage = FixedString256.From("Unterminated quoted CSV field.");
                        return false;
                    }

                    // Tolerate trailing spaces/tabs between closing quote and delimiter/EOL (without swallowing delimiter)
                    while (pos < len && data[pos] != delimiter && (data[pos] == (byte)' ' || data[pos] == (byte)'\t'))
                    {
                        pos++;
                    }

                    if (pos < len && data[pos] != delimiter && data[pos] != (byte)'\r' && data[pos] != (byte)'\n')
                    {
                        errorLine = line;
                        errorMessage = FixedString256.From("Unexpected character after closing quote in CSV field.");
                        return false;
                    }
                }
                else
                {
                    while (pos < len)
                    {
                        byte b = data[pos];
                        if (b == delimiter || b == (byte)'\r' || b == (byte)'\n')
                        {
                            break;
                        }

                        if (decodeEscapes && b == (byte)'\\' && pos + 1 < len && TryDecodeEscape(data[pos + 1], out byte decoded))
                        {
                            sheet.TextBuffer.Add(decoded);
                            pos += 2;
                            continue;
                        }

                        sheet.TextBuffer.Add(b);
                        pos++;
                    }
                }

                int cellByteLength = sheet.TextBuffer.Count - cellByteOffset;
                sheet.Cells.Add(new StagedCell
                {
                    ByteOffset = cellByteOffset,
                    ByteLength = cellByteLength,
                    WasQuoted = wasQuoted,
                });

                if (pos < len && data[pos] == delimiter)
                {
                    pos++;
                    expectField = true;
                }
                else if (pos < len && (data[pos] == (byte)'\r' || data[pos] == (byte)'\n'))
                {
                    pos = ConsumeLineEnding(data, pos);
                    line++;
                }
            }

            int rowCellCount = sheet.Cells.Count - rowCellStart;
            sheet.Rows.Add(new StagedRow
            {
                CellStart = rowCellStart,
                CellCount = rowCellCount,
                LineNumber = rowLine,
            });
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ConsumeLineEnding(ReadOnlySpan<byte> data, int pos)
    {
        if (pos < data.Length && data[pos] == (byte)'\r')
        {
            pos++;
            if (pos < data.Length && data[pos] == (byte)'\n')
            {
                pos++;
            }

            return pos;
        }

        if (pos < data.Length && data[pos] == (byte)'\n')
        {
            pos++;
        }

        return pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDecodeEscape(byte next, out byte decoded)
    {
        switch (next)
        {
            case (byte)'n':
                decoded = (byte)'\n';
                return true;
            case (byte)'r':
                decoded = (byte)'\r';
                return true;
            case (byte)'t':
                decoded = (byte)'\t';
                return true;
            case (byte)'\\':
                decoded = (byte)'\\';
                return true;
            default:
                decoded = 0;
                return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
        {
            return utf8.Slice(3);
        }

        return utf8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> GetCellSpan(in StagedSheet sheet, int cellIndex)
    {
        ref readonly StagedCell c = ref sheet.Cells[cellIndex];
        if (c.ByteLength <= 0 || sheet.TextBuffer.Data == null)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        return new ReadOnlySpan<byte>(sheet.TextBuffer.Data + c.ByteOffset, c.ByteLength);
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int start = 0;
        int end = span.Length;
        while (start < end && (span[start] == (byte)' ' || span[start] == (byte)'\t'))
        {
            start++;
        }

        while (end > start && (span[end - 1] == (byte)' ' || span[end - 1] == (byte)'\t'))
        {
            end--;
        }

        return span.Slice(start, end - start);
    }

    private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            byte ca = a[i];
            byte cb = b[i];
            if (ca >= (byte)'A' && ca <= (byte)'Z')
            {
                ca = (byte)(ca + 32);
            }

            if (cb >= (byte)'A' && cb <= (byte)'Z')
            {
                cb = (byte)(cb + 32);
            }

            if (ca != cb)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsKeyColumnHeader(ReadOnlySpan<byte> header)
    {
        return EqualsAsciiIgnoreCase(header, "key"u8)
            || EqualsAsciiIgnoreCase(header, "id"u8)
            || EqualsAsciiIgnoreCase(header, "key_id"u8)
            || EqualsAsciiIgnoreCase(header, "string_id"u8)
            || EqualsAsciiIgnoreCase(header, "stringid"u8);
    }

    private static bool IsValueColumnHeader(ReadOnlySpan<byte> header)
    {
        return EqualsAsciiIgnoreCase(header, "value"u8)
            || EqualsAsciiIgnoreCase(header, "text"u8)
            || EqualsAsciiIgnoreCase(header, "translation"u8)
            || EqualsAsciiIgnoreCase(header, "string"u8);
    }

    private static bool IsMetadataColumnHeader(ReadOnlySpan<byte> header)
    {
        if (header.IsEmpty)
        {
            return true;
        }

        if (header[0] == (byte)'#' || header[0] == (byte)'_')
        {
            return true;
        }

        return EqualsAsciiIgnoreCase(header, "notes"u8)
            || EqualsAsciiIgnoreCase(header, "note"u8)
            || EqualsAsciiIgnoreCase(header, "context"u8)
            || EqualsAsciiIgnoreCase(header, "comment"u8)
            || EqualsAsciiIgnoreCase(header, "comments"u8)
            || EqualsAsciiIgnoreCase(header, "description"u8)
            || EqualsAsciiIgnoreCase(header, "desc"u8)
            || EqualsAsciiIgnoreCase(header, "category"u8)
            || EqualsAsciiIgnoreCase(header, "group"u8)
            || EqualsAsciiIgnoreCase(header, "tags"u8)
            || EqualsAsciiIgnoreCase(header, "tag"u8)
            || EqualsAsciiIgnoreCase(header, "max_length"u8)
            || EqualsAsciiIgnoreCase(header, "maxlength"u8)
            || EqualsAsciiIgnoreCase(header, "status"u8)
            || EqualsAsciiIgnoreCase(header, "author"u8)
            || EqualsAsciiIgnoreCase(header, "todo"u8)
            || EqualsAsciiIgnoreCase(header, "reference"u8)
            || EqualsAsciiIgnoreCase(header, "ref"u8)
            || EqualsAsciiIgnoreCase(header, "screenshot"u8);
    }

    private static bool LooksLikeDataKeyToken(ReadOnlySpan<byte> token)
    {
        for (int i = 0; i < token.Length; i++)
        {
            byte b = token[i];
            if (b == (byte)'.' || b == (byte)':' || b == (byte)'/' || b == (byte)'#' || (b >= (byte)'0' && b <= (byte)'9'))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikeLocaleHeaderToken(ReadOnlySpan<byte> token)
    {
        if (token.Length < 2 || token.Length > LocaleCode.MaxBytes)
        {
            return false;
        }

        // First subtag must be 2 or 3 ASCII letters (ISO 639)
        int i = 0;
        while (i < token.Length && IsAsciiLetter(token[i]))
        {
            i++;
        }

        if (i < 2 || i > 3)
        {
            return false;
        }

        if (i == token.Length)
        {
            return true;
        }

        while (i < token.Length)
        {
            if (token[i] != (byte)'-' && token[i] != (byte)'_')
            {
                return false;
            }

            i++;
            int segStart = i;
            while (i < token.Length && (IsAsciiLetter(token[i]) || (token[i] >= (byte)'0' && token[i] <= (byte)'9')))
            {
                i++;
            }

            int segLen = i - segStart;
            if (segLen < 2 || segLen > 8)
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiLetter(byte b) => (b >= (byte)'A' && b <= (byte)'Z') || (b >= (byte)'a' && b <= (byte)'z');

    private static bool LooksLikePerLocaleHeader(in StagedSheet sheet, in StagedRow row, in LocaleCode targetLocale)
    {
        bool hasKey = false;
        bool hasVal = false;

        for (int c = 0; c < row.CellCount; c++)
        {
            ReadOnlySpan<byte> cell = TrimAsciiWhitespace(GetCellSpan(in sheet, row.CellStart + c));
            if (IsKeyColumnHeader(cell))
            {
                hasKey = true;
            }
            else if (IsValueColumnHeader(cell))
            {
                hasVal = true;
            }
            else if (!cell.IsEmpty && LocaleCode.FromUtf8(cell) == targetLocale)
            {
                hasVal = true;
            }
        }

        return hasKey && hasVal;
    }

    private static void ResolvePerLocaleHeaderColumns(
        in StagedSheet sheet,
        in StagedRow row,
        in LocaleCode targetLocale,
        out int keyCol,
        out int valueCol)
    {
        keyCol = -1;
        valueCol = -1;

        for (int c = 0; c < row.CellCount; c++)
        {
            ReadOnlySpan<byte> cell = TrimAsciiWhitespace(GetCellSpan(in sheet, row.CellStart + c));
            if (keyCol < 0 && IsKeyColumnHeader(cell))
            {
                keyCol = c;
            }
            else if (valueCol < 0 && (IsValueColumnHeader(cell) || (!cell.IsEmpty && LocaleCode.FromUtf8(cell) == targetLocale)))
            {
                valueCol = c;
            }
        }

        if (keyCol < 0)
        {
            keyCol = 0;
        }

        if (valueCol < 0)
        {
            for (int c = 0; c < row.CellCount; c++)
            {
                if (c == keyCol)
                {
                    continue;
                }

                ReadOnlySpan<byte> cell = TrimAsciiWhitespace(GetCellSpan(in sheet, row.CellStart + c));
                if (!IsMetadataColumnHeader(cell))
                {
                    valueCol = c;
                    break;
                }
            }

            if (valueCol < 0)
            {
                valueCol = keyCol == 0 ? 1 : 0;
            }
        }
    }

    private static void LogParseError(LogState* log, ReadOnlySpan<char> sourceName, int line, in FixedString256 message)
    {
        if (log == null)
        {
            return;
        }

        ReadOnlySpan<char> src = sourceName.IsEmpty ? "<memory>" : sourceName;
        LogSystem.Error(log, $"Localization CSV '{src}' parse failed at line {line}: {message}");
    }

    private static void LogLoadSummary(
        LogState* log,
        ReadOnlySpan<char> sourceName,
        in LocaleCode targetLocale,
        in LocLoadResult result,
        in FixedString64 firstDuplicateKey,
        int firstDuplicateLine)
    {
        if (log == null)
        {
            return;
        }

        ReadOnlySpan<char> src = sourceName.IsEmpty ? "<memory>" : sourceName;
        if (!targetLocale.IsEmpty)
        {
            byte* locBuf = stackalloc byte[LocaleCode.MaxBytes];
            int locLen = targetLocale.CopyUtf8(new Span<byte>(locBuf, LocaleCode.MaxBytes));
            LogSystem.Info(log, $"Localization loaded '{src}' into locale '{new ReadOnlySpan<byte>(locBuf, locLen)}' (entries={result.EntriesLoaded}, duplicates={result.DuplicateKeyCount}, skipped={result.SkippedRows})");
        }
        else
        {
            LogSystem.Info(log, $"Localization loaded '{src}' (localesAdded={result.LocalesAdded}, entries={result.EntriesLoaded}, duplicates={result.DuplicateKeyCount}, skipped={result.SkippedRows})");
        }

        if (result.DuplicateKeyCount > 0)
        {
            LogSystem.Warn(log, $"Localization '{src}' overwrote {result.DuplicateKeyCount} duplicate key(s) (first='{firstDuplicateKey}' at line {firstDuplicateLine}).");
        }
    }
}

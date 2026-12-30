using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Unicode;
using BringEngine.Assets;
using BringEngine.Assets.Bundles;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Packing;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;

namespace BringEngine.Core.Localization;

/// <summary>
/// Zero-OOP, zero-GC hot-path localization system for Bring Engine.
/// Supports RFC 4180 multi-column and per-locale CSVs, directory merging, <c>.bpack</c> <c>RawBlob</c> loading,
/// runtime locale switching with BCP-47 regional fallback chains (<c>zh-CN</c> -&gt; <c>zh</c> -&gt; <c>en</c>),
/// <c>@loc:&lt;key&gt;</c> text reference resolution, zero-GC positional &amp; named UTF-8 formatting,
/// CJK/Unicode SDF font glyph pre-warming, and missing-key coverage auditing.
/// </summary>
public static unsafe class LocalizationSystem
{
    /// <summary>
    /// Prefix recognized by <see cref="ResolveTextUtf8"/> and <see cref="IsLocRef"/> for localized UI/label bindings.
    /// </summary>
    public static ReadOnlySpan<byte> LocRefPrefix => "@loc:"u8;

    private static ReadOnlySpan<byte> MissingIndicatorUtf8 => "[MISSING]"u8;
    private static ReadOnlySpan<byte> TrueUtf8 => "true"u8;
    private static ReadOnlySpan<byte> FalseUtf8 => "false"u8;

    // =========================================================================
    // LIFECYCLE
    // =========================================================================

    /// <summary>
    /// Creates an initialized <see cref="LocalizationTable"/> backed by tracked native storage.
    /// Defaults to active locale <c>"en"</c> and fallback locale <c>"en"</c> when omitted.
    /// </summary>
    public static LocalizationTable Create(
        ReadOnlySpan<char> activeLocale = default,
        ReadOnlySpan<char> fallbackLocale = default,
        LocMissingKeyPolicy missingKeyPolicy = LocMissingKeyPolicy.Empty)
    {
        LocaleCode active = LocaleCode.From(activeLocale);
        if (active.IsEmpty)
        {
            active = LocaleCode.From("en");
        }

        LocaleCode fallback = LocaleCode.From(fallbackLocale);
        if (fallback.IsEmpty)
        {
            fallback = LocaleCode.From("en");
        }

        LocalizationTable table = default;
        try
        {
            table.StringPool = NativeList<byte>.CreateGrowable(1024);
            table.Keys = NativeList<LocKeyRecord>.CreateGrowable(64);
            table.KeyIdToMasterIndex = LocNativeHashMap.Create(64);
            table.Locales = NativeList<LocaleBucket>.CreateGrowable(8);
            table.LocaleIdToIndex = LocNativeHashMap.Create(8);
            table.ActiveLocale = active;
            table.FallbackLocale = fallback;
            table.FallbackChainCount = 0;
            table.LocaleVersion = 1u;
            table.MissingKeyPolicy = missingKeyPolicy;
            table.Initialized = 1;
            return table;
        }
        catch
        {
            Dispose(ref table);
            throw;
        }
    }

    /// <summary>
    /// Clears all loaded keys, strings, and locale buckets while keeping the table initialized.
    /// Increments <see cref="LocalizationTable.LocaleVersion"/>.
    /// </summary>
    public static void Clear(ref LocalizationTable table)
    {
        if (table.Initialized == 0)
        {
            return;
        }

        for (int i = 0; i < table.Locales.Count; i++)
        {
            ref LocaleBucket bucket = ref table.Locales[i];
            bucket.Entries.Dispose();
            bucket.KeyToEntryIndex.Dispose();
        }

        table.Locales.Clear();
        table.LocaleIdToIndex.Clear();
        table.Keys.Clear();
        table.KeyIdToMasterIndex.Clear();
        table.StringPool.Clear();
        table.FallbackChainCount = 0;
        BumpVersion(ref table);
    }

    /// <summary>
    /// Disposes all native allocations owned by <paramref name="table"/> so <c>NativeMemoryTracker.LiveBytes == 0</c>.
    /// Safe to call multiple times or on default-initialized structs.
    /// </summary>
    public static void Dispose(ref LocalizationTable table)
    {
        if (table.Locales.IsValid)
        {
            for (int i = 0; i < table.Locales.Count; i++)
            {
                ref LocaleBucket bucket = ref table.Locales[i];
                bucket.Entries.Dispose();
                bucket.KeyToEntryIndex.Dispose();
            }
        }

        table.Locales.Dispose();
        table.LocaleIdToIndex.Dispose();
        table.Keys.Dispose();
        table.KeyIdToMasterIndex.Dispose();
        table.StringPool.Dispose();
        table = default;
    }

    // =========================================================================
    // PROGRAMMATIC MUTATION
    // =========================================================================

    /// <summary>
    /// Adds or updates a single translation entry from UTF-16 strings.
    /// </summary>
    public static bool SetEntry(
        ref LocalizationTable table,
        ReadOnlySpan<char> localeCode,
        ReadOnlySpan<char> key,
        ReadOnlySpan<char> value)
    {
        if (table.Initialized == 0 || localeCode.IsEmpty || key.IsEmpty)
        {
            return false;
        }

        LocaleCode locale = LocaleCode.From(localeCode);
        if (locale.IsEmpty)
        {
            return false;
        }

        int keyByteLen = System.Text.Encoding.UTF8.GetByteCount(key);
        int valByteLen = System.Text.Encoding.UTF8.GetByteCount(value);

        NativeList<byte> tempBuf = default;
        try
        {
            byte* stackKey = stackalloc byte[256];
            byte* stackVal = stackalloc byte[512];
            Span<byte> keySpan;
            Span<byte> valSpan;

            if (keyByteLen <= 256 && valByteLen <= 512)
            {
                keySpan = new Span<byte>(stackKey, keyByteLen);
                valSpan = new Span<byte>(stackVal, valByteLen);
            }
            else
            {
                tempBuf = NativeList<byte>.CreateGrowable(checked(keyByteLen + valByteLen + 1));
                tempBuf.Count = keyByteLen + valByteLen;
                keySpan = new Span<byte>(tempBuf.Data, keyByteLen);
                valSpan = new Span<byte>(tempBuf.Data + keyByteLen, valByteLen);
            }

            if (keyByteLen > 0)
            {
                System.Text.Encoding.UTF8.GetBytes(key, keySpan);
            }

            if (valByteLen > 0)
            {
                System.Text.Encoding.UTF8.GetBytes(value, valSpan);
            }

            return SetEntryUtf8(ref table, in locale, keySpan, valSpan);
        }
        finally
        {
            tempBuf.Dispose();
        }
    }

    /// <summary>
    /// Adds or updates a single UTF-8 translation entry in <paramref name="table"/>.
    /// </summary>
    public static bool SetEntryUtf8(
        ref LocalizationTable table,
        in LocaleCode locale,
        ReadOnlySpan<byte> keyUtf8,
        ReadOnlySpan<byte> valueUtf8)
    {
        if (table.Initialized == 0 || locale.IsEmpty || keyUtf8.IsEmpty)
        {
            return false;
        }

        int localesBefore = table.Locales.Count;
        int bucketIdx = GetOrCreateLocaleBucket(ref table, in locale);
        int masterIdx = GetOrCreateMasterKey(ref table, keyUtf8, out StringId keyId);
        SetEntryInternal(ref table, bucketIdx, keyId, masterIdx, valueUtf8);

        if (table.Locales.Count != localesBefore)
        {
            RebuildFallbackChain(ref table);
        }

        BumpVersion(ref table);
        return true;
    }

    // =========================================================================
    // CSV LOADING (MEMORY / FILE / DIRECTORY / .BPACK)
    // =========================================================================

    /// <summary>
    /// Loads and merges a multi-column RFC 4180 CSV sheet (<c>key,en,ja,zh-CN,...</c>) from UTF-8 bytes.
    /// </summary>
    public static LocLoadResult LoadMultiColumnCsvUtf8(
        ref LocalizationTable table,
        ReadOnlySpan<byte> csvUtf8,
        in LocCsvOptions options = default,
        LogState* log = null,
        ReadOnlySpan<char> sourceName = default)
    {
        return LocalizationCsvParser.ParseMultiColumn(ref table, csvUtf8, in options, log, sourceName);
    }

    /// <summary>
    /// Loads and merges a multi-column RFC 4180 CSV sheet from disk (e.g. <c>assets/loc/strings.csv</c>).
    /// </summary>
    public static LocLoadResult LoadMultiColumnCsvFile(
        ref LocalizationTable table,
        string filePath,
        in LocCsvOptions options = default,
        LogState* log = null)
    {
        if (table.Initialized == 0)
        {
            return new LocLoadResult
            {
                ErrorMessage = FixedString256.From("LocalizationTable is not initialized."),
            };
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            LocLoadResult missing = new LocLoadResult
            {
                ErrorMessage = FixedString256.From("Localization CSV file not found."),
            };
            if (log != null)
            {
                LogSystem.Error(log, $"Localization CSV file not found: '{filePath ?? string.Empty}'");
            }

            return missing;
        }

        byte[] bytes = File.ReadAllBytes(filePath);
        return LocalizationCsvParser.ParseMultiColumn(ref table, bytes, in options, log, filePath);
    }

    /// <summary>
    /// Loads and additively merges a per-locale CSV (<c>key,value</c>) from UTF-8 bytes into <paramref name="localeCode"/>.
    /// </summary>
    public static LocLoadResult LoadPerLocaleCsvUtf8(
        ref LocalizationTable table,
        ReadOnlySpan<char> localeCode,
        ReadOnlySpan<byte> csvUtf8,
        in LocCsvOptions options = default,
        LogState* log = null,
        ReadOnlySpan<char> sourceName = default)
    {
        LocaleCode locale = LocaleCode.From(localeCode);
        return LocalizationCsvParser.ParsePerLocale(ref table, in locale, csvUtf8, in options, log, sourceName);
    }

    /// <summary>
    /// Loads and additively merges a per-locale CSV (<c>key,value</c>) from disk into <paramref name="localeCode"/>.
    /// </summary>
    public static LocLoadResult LoadPerLocaleCsvFile(
        ref LocalizationTable table,
        ReadOnlySpan<char> localeCode,
        string filePath,
        in LocCsvOptions options = default,
        LogState* log = null)
    {
        if (table.Initialized == 0)
        {
            return new LocLoadResult
            {
                ErrorMessage = FixedString256.From("LocalizationTable is not initialized."),
            };
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            LocLoadResult missing = new LocLoadResult
            {
                ErrorMessage = FixedString256.From("Localization CSV file not found."),
            };
            if (log != null)
            {
                LogSystem.Error(log, $"Localization CSV file not found: '{filePath ?? string.Empty}'");
            }

            return missing;
        }

        LocaleCode locale = LocaleCode.From(localeCode);
        byte[] bytes = File.ReadAllBytes(filePath);
        return LocalizationCsvParser.ParsePerLocale(ref table, in locale, bytes, in options, log, filePath);
    }

    /// <summary>
    /// Loads and merges all <c>*.csv</c> files in <paramref name="directoryPath"/> in deterministic sorted order.
    /// Automatically detects multi-column sheets (<c>key,en,ja,...</c>) and per-locale files (<c>key,value</c>, inferring locale from filename such as <c>ja.csv</c>, <c>zh-CN.csv</c>, or <c>ui.ja.csv</c>).
    /// </summary>
    public static LocLoadResult LoadDirectory(
        ref LocalizationTable table,
        string directoryPath,
        bool recursive = false,
        in LocCsvOptions options = default,
        LogState* log = null)
    {
        LocLoadResult total = default;
        if (table.Initialized == 0)
        {
            total.ErrorMessage = FixedString256.From("LocalizationTable is not initialized.");
            return total;
        }

        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            total.ErrorMessage = FixedString256.From("Localization directory not found.");
            if (log != null)
            {
                LogSystem.Error(log, $"Localization directory not found: '{directoryPath ?? string.Empty}'");
            }

            return total;
        }

        SearchOption searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        string[] files = Directory.GetFiles(directoryPath, "*.csv", searchOption);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);

        if (files.Length == 0)
        {
            total.Success = 1;
            if (log != null)
            {
                LogSystem.Warn(log, $"Localization directory '{directoryPath}' contains 0 CSV files.");
            }

            return total;
        }

        for (int i = 0; i < files.Length; i++)
        {
            string file = files[i];
            byte[] bytes = File.ReadAllBytes(file);
            LocLoadResult fileRes;

            LocaleCode inferred = InferLocaleFromFileName(file);
            if (LocalizationCsvParser.DetectPerLocaleCsv(bytes, in options, hasFilenameLocale: !inferred.IsEmpty))
            {
                if (inferred.IsEmpty)
                {
                    total.ErrorMessage = FixedString256.From($"Could not infer locale from per-locale CSV filename '{Path.GetFileName(file)}'.");
                    if (log != null)
                    {
                        LogSystem.Error(log, $"Localization LoadDirectory failed: {total.ErrorMessage}");
                    }

                    return total;
                }

                fileRes = LocalizationCsvParser.ParsePerLocale(ref table, in inferred, bytes, in options, log, file);
            }
            else
            {
                fileRes = LocalizationCsvParser.ParseMultiColumn(ref table, bytes, in options, log, file);
            }

            if (!fileRes.IsSuccess)
            {
                total.ErrorLine = fileRes.ErrorLine;
                total.ErrorMessage = fileRes.ErrorMessage;
                return total;
            }

            total.FilesLoaded += fileRes.FilesLoaded;
            total.LocalesAdded += fileRes.LocalesAdded;
            total.EntriesLoaded += fileRes.EntriesLoaded;
            total.DuplicateKeyCount += fileRes.DuplicateKeyCount;
            total.SkippedRows += fileRes.SkippedRows;
        }

        total.Success = 1;
        if (log != null)
        {
            LogSystem.Info(log, $"Localization directory '{directoryPath}' merged {total.FilesLoaded} file(s) (locales={table.Locales.Count}, keys={table.Keys.Count}, entries={total.EntriesLoaded})");
        }

        return total;
    }

    /// <summary>
    /// Reads a multi-column CSV <c>RawBlob</c> entry from a <c>.bpack</c> archive on disk into <paramref name="scratchArena"/> and loads it into <paramref name="table"/>.
    /// Rolls back <paramref name="scratchArena"/> cleanly via <see cref="ArenaMarker"/>.
    /// </summary>
    public static LocLoadResult LoadMultiColumnCsvFromBpack(
        ref LocalizationTable table,
        string bpackPath,
        StringId entryName,
        ref LinearArena scratchArena,
        in LocCsvOptions options = default,
        LogState* log = null)
    {
        if (table.Initialized == 0)
        {
            return new LocLoadResult
            {
                ErrorMessage = FixedString256.From("LocalizationTable is not initialized."),
            };
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            if (!AssetPackLoader.TryReadRawBlob(bpackPath, entryName, ref scratchArena, out NativeSlice<byte> blob))
            {
                LocLoadResult failed = new LocLoadResult
                {
                    ErrorMessage = FixedString256.From("Localization CSV RawBlob entry not found in .bpack."),
                };
                if (log != null)
                {
                    LogSystem.Error(log, $"Localization .bpack RawBlob entry {entryName} not found in '{bpackPath ?? string.Empty}'");
                }

                return failed;
            }

            return LocalizationCsvParser.ParseMultiColumn(ref table, blob.AsReadOnlySpan(), in options, log, bpackPath);
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    /// <summary>
    /// Reads a multi-column CSV <c>RawBlob</c> entry from an in-memory <c>.bpack</c> buffer into <paramref name="scratchArena"/> and loads it into <paramref name="table"/>.
    /// </summary>
    public static LocLoadResult LoadMultiColumnCsvFromBpackMemory(
        ref LocalizationTable table,
        ReadOnlySpan<byte> packBytes,
        StringId entryName,
        ref LinearArena scratchArena,
        in LocCsvOptions options = default,
        LogState* log = null)
    {
        if (table.Initialized == 0)
        {
            return new LocLoadResult
            {
                ErrorMessage = FixedString256.From("LocalizationTable is not initialized."),
            };
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            if (!AssetPackLoader.TryReadRawBlobFromMemory(packBytes, entryName, ref scratchArena, out NativeSlice<byte> blob))
            {
                LocLoadResult failed = new LocLoadResult
                {
                    ErrorMessage = FixedString256.From("Localization CSV RawBlob entry not found in .bpack memory buffer."),
                };
                if (log != null)
                {
                    LogSystem.Error(log, $"Localization .bpack memory RawBlob entry {entryName} not found");
                }

                return failed;
            }

            return LocalizationCsvParser.ParseMultiColumn(ref table, blob.AsReadOnlySpan(), in options, log, "<bpack>");
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    /// <summary>
    /// Reads a multi-column CSV <c>RawBlob</c> entry from a registered <see cref="BundleManager"/> <c>.bpack</c> bundle.
    /// </summary>
    public static LocLoadResult LoadMultiColumnCsvFromBundle(
        ref LocalizationTable table,
        in BundleManager bundles,
        BundleId bundleId,
        StringId entryName,
        ref LinearArena scratchArena,
        in LocCsvOptions options = default,
        LogState* log = null)
    {
        if (table.Initialized == 0)
        {
            return new LocLoadResult
            {
                ErrorMessage = FixedString256.From("LocalizationTable is not initialized."),
            };
        }

        if (!TryGetBundlePackPath(in bundles, bundleId, out string packPath))
        {
            LocLoadResult failed = new LocLoadResult
            {
                ErrorMessage = FixedString256.From("Bundle handle is invalid or does not reference a .bpack file."),
            };
            if (log != null)
            {
                LogSystem.Error(log, $"Localization bundle load failed: invalid or non-.bpack handle {bundleId}");
            }

            return failed;
        }

        return LoadMultiColumnCsvFromBpack(ref table, packPath, entryName, ref scratchArena, in options, log);
    }

    /// <summary>
    /// Reads a per-locale CSV <c>RawBlob</c> entry from a <c>.bpack</c> archive on disk into <paramref name="scratchArena"/> and merges it into <paramref name="localeCode"/>.
    /// </summary>
    public static LocLoadResult LoadPerLocaleCsvFromBpack(
        ref LocalizationTable table,
        ReadOnlySpan<char> localeCode,
        string bpackPath,
        StringId entryName,
        ref LinearArena scratchArena,
        in LocCsvOptions options = default,
        LogState* log = null)
    {
        if (table.Initialized == 0)
        {
            return new LocLoadResult
            {
                ErrorMessage = FixedString256.From("LocalizationTable is not initialized."),
            };
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            if (!AssetPackLoader.TryReadRawBlob(bpackPath, entryName, ref scratchArena, out NativeSlice<byte> blob))
            {
                LocLoadResult failed = new LocLoadResult
                {
                    ErrorMessage = FixedString256.From("Localization per-locale CSV RawBlob entry not found in .bpack."),
                };
                if (log != null)
                {
                    LogSystem.Error(log, $"Localization .bpack RawBlob entry {entryName} not found in '{bpackPath ?? string.Empty}'");
                }

                return failed;
            }

            LocaleCode locale = LocaleCode.From(localeCode);
            return LocalizationCsvParser.ParsePerLocale(ref table, in locale, blob.AsReadOnlySpan(), in options, log, bpackPath);
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    /// <summary>
    /// Reads a per-locale CSV <c>RawBlob</c> entry from an in-memory <c>.bpack</c> buffer into <paramref name="scratchArena"/> and merges it into <paramref name="localeCode"/>.
    /// </summary>
    public static LocLoadResult LoadPerLocaleCsvFromBpackMemory(
        ref LocalizationTable table,
        ReadOnlySpan<char> localeCode,
        ReadOnlySpan<byte> packBytes,
        StringId entryName,
        ref LinearArena scratchArena,
        in LocCsvOptions options = default,
        LogState* log = null)
    {
        if (table.Initialized == 0)
        {
            return new LocLoadResult
            {
                ErrorMessage = FixedString256.From("LocalizationTable is not initialized."),
            };
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            if (!AssetPackLoader.TryReadRawBlobFromMemory(packBytes, entryName, ref scratchArena, out NativeSlice<byte> blob))
            {
                LocLoadResult failed = new LocLoadResult
                {
                    ErrorMessage = FixedString256.From("Localization per-locale CSV RawBlob entry not found in .bpack memory buffer."),
                };
                if (log != null)
                {
                    LogSystem.Error(log, $"Localization .bpack memory RawBlob entry {entryName} not found");
                }

                return failed;
            }

            LocaleCode locale = LocaleCode.From(localeCode);
            return LocalizationCsvParser.ParsePerLocale(ref table, in locale, blob.AsReadOnlySpan(), in options, log, "<bpack>");
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    /// <summary>
    /// Reads a per-locale CSV <c>RawBlob</c> entry from a registered <see cref="BundleManager"/> <c>.bpack</c> bundle.
    /// </summary>
    public static LocLoadResult LoadPerLocaleCsvFromBundle(
        ref LocalizationTable table,
        ReadOnlySpan<char> localeCode,
        in BundleManager bundles,
        BundleId bundleId,
        StringId entryName,
        ref LinearArena scratchArena,
        in LocCsvOptions options = default,
        LogState* log = null)
    {
        if (table.Initialized == 0)
        {
            return new LocLoadResult
            {
                ErrorMessage = FixedString256.From("LocalizationTable is not initialized."),
            };
        }

        if (!TryGetBundlePackPath(in bundles, bundleId, out string packPath))
        {
            LocLoadResult failed = new LocLoadResult
            {
                ErrorMessage = FixedString256.From("Bundle handle is invalid or does not reference a .bpack file."),
            };
            if (log != null)
            {
                LogSystem.Error(log, $"Localization bundle load failed: invalid or non-.bpack handle {bundleId}");
            }

            return failed;
        }

        return LoadPerLocaleCsvFromBpack(ref table, localeCode, packPath, entryName, ref scratchArena, in options, log);
    }

    // =========================================================================
    // RUNTIME LOCALE SWITCHING & FALLBACK CHAIN
    // =========================================================================

    /// <summary>
    /// Switches the active locale at runtime, rebuilds the BCP-47 regional fallback chain, and increments
    /// <see cref="LocalizationTable.LocaleVersion"/> when changed.
    /// Returns true if the requested locale (or a regional parent of it, e.g. <c>zh</c> for <c>zh-CN</c>) is loaded.
    /// </summary>
    public static bool SetLocale(ref LocalizationTable table, ReadOnlySpan<char> localeCode, LogState* log = null)
    {
        LocaleCode code = LocaleCode.From(localeCode);
        return SetLocale(ref table, in code, log);
    }

    /// <summary>
    /// Switches the active locale at runtime using a pre-normalized <see cref="LocaleCode"/> (0 GC).
    /// </summary>
    public static bool SetLocale(ref LocalizationTable table, in LocaleCode locale, LogState* log = null)
    {
        if (table.Initialized == 0 || locale.IsEmpty)
        {
            return false;
        }

        bool changed = table.ActiveLocale != locale;
        table.ActiveLocale = locale;
        RebuildFallbackChain(ref table);

        if (changed)
        {
            BumpVersion(ref table);
        }

        bool matchedRequested = HasLocaleOrParent(in table, in locale);

        if (log != null && changed)
        {
            byte* reqBuf = stackalloc byte[LocaleCode.MaxBytes];
            int reqLen = locale.CopyUtf8(new Span<byte>(reqBuf, LocaleCode.MaxBytes));
            ReadOnlySpan<byte> reqSpan = new ReadOnlySpan<byte>(reqBuf, reqLen);

            if (matchedRequested)
            {
                LogSystem.Info(log, $"Localization switched to '{reqSpan}' (version={table.LocaleVersion}, fallbackChainLen={table.FallbackChainCount})");
            }
            else if (table.FallbackChainCount > 0)
            {
                byte* fbBuf = stackalloc byte[LocaleCode.MaxBytes];
                int fbLen = table.Locales[table.FallbackChain[0]].Code.CopyUtf8(new Span<byte>(fbBuf, LocaleCode.MaxBytes));
                LogSystem.Warn(log, $"Localization locale '{reqSpan}' is not loaded; falling back to '{new ReadOnlySpan<byte>(fbBuf, fbLen)}' (version={table.LocaleVersion}).");
            }
            else
            {
                LogSystem.Warn(log, $"Localization locale '{reqSpan}' and fallback locale are not loaded (0 matching buckets; version={table.LocaleVersion}).");
            }
        }

        return matchedRequested;
    }

    /// <summary>
    /// Sets the fallback locale (e.g. <c>"en"</c>) used after exact and regional parent lookups fail.
    /// Increments <see cref="LocalizationTable.LocaleVersion"/> when changed.
    /// </summary>
    public static bool SetFallbackLocale(ref LocalizationTable table, ReadOnlySpan<char> localeCode, LogState* log = null)
    {
        LocaleCode code = LocaleCode.From(localeCode);
        return SetFallbackLocale(ref table, in code, log);
    }

    /// <summary>
    /// Sets the fallback locale using a pre-normalized <see cref="LocaleCode"/> (0 GC).
    /// </summary>
    public static bool SetFallbackLocale(ref LocalizationTable table, in LocaleCode locale, LogState* log = null)
    {
        if (table.Initialized == 0 || locale.IsEmpty)
        {
            return false;
        }

        bool changed = table.FallbackLocale != locale;
        table.FallbackLocale = locale;
        RebuildFallbackChain(ref table);

        if (changed)
        {
            BumpVersion(ref table);
        }

        bool present = HasLocaleOrParent(in table, in locale);
        if (log != null && changed)
        {
            byte* fbBuf = stackalloc byte[LocaleCode.MaxBytes];
            int fbLen = locale.CopyUtf8(new Span<byte>(fbBuf, LocaleCode.MaxBytes));
            ReadOnlySpan<byte> fbSpan = new ReadOnlySpan<byte>(fbBuf, fbLen);
            if (present)
            {
                LogSystem.Info(log, $"Localization fallback locale set to '{fbSpan}' (version={table.LocaleVersion})");
            }
            else
            {
                LogSystem.Warn(log, $"Localization fallback locale '{fbSpan}' is not currently loaded (version={table.LocaleVersion}).");
            }
        }

        return present;
    }

    /// <summary>
    /// Configures how <see cref="GetUtf8(in LocalizationTable, StringId, ReadOnlySpan{byte})"/> and
    /// <see cref="ResolveTextUtf8"/> behave when a key is missing across the entire fallback chain.
    /// </summary>
    public static void SetMissingKeyPolicy(ref LocalizationTable table, LocMissingKeyPolicy policy)
    {
        if (table.Initialized == 0)
        {
            return;
        }

        if (table.MissingKeyPolicy != policy)
        {
            table.MissingKeyPolicy = policy;
            BumpVersion(ref table);
        }
    }

    public static bool HasLocale(in LocalizationTable table, ReadOnlySpan<char> localeCode)
    {
        LocaleCode code = LocaleCode.From(localeCode);
        return HasLocale(in table, in code);
    }

    public static bool HasLocale(in LocalizationTable table, in LocaleCode locale)
    {
        if (table.Initialized == 0 || locale.IsEmpty)
        {
            return false;
        }

        return table.LocaleIdToIndex.TryGet(locale.ToStringId().Value, out _);
    }

    public static LocaleCode GetLoadedLocale(in LocalizationTable table, int index)
    {
        if (table.Initialized == 0 || (uint)index >= (uint)table.Locales.Count)
        {
            return default;
        }

        return table.Locales[index].Code;
    }

    /// <summary>
    /// Copies the currently resolved fallback chain of loaded locales (in lookup priority order) into <paramref name="dst"/> (0 GC).
    /// </summary>
    public static int GetFallbackChain(in LocalizationTable table, Span<LocaleCode> dst)
    {
        if (table.Initialized == 0 || table.FallbackChainCount <= 0 || dst.IsEmpty)
        {
            return 0;
        }

        int count = table.FallbackChainCount < dst.Length ? table.FallbackChainCount : dst.Length;
        for (int i = 0; i < count; i++)
        {
            int bucketIdx = table.FallbackChain[i];
            dst[i] = table.Locales[bucketIdx].Code;
        }

        return count;
    }

    // =========================================================================
    // ZERO-GC HOT-PATH LOOKUPS & @loc: RESOLUTION
    // =========================================================================

    /// <summary>
    /// O(1) zero-GC UTF-8 lookup across the active locale's precomputed fallback chain
    /// (e.g. <c>zh-CN</c> -&gt; <c>zh</c> -&gt; <c>en</c>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetUtf8(in LocalizationTable table, StringId key, out ReadOnlySpan<byte> utf8)
    {
        if (table.Initialized == 0 || !key.IsValid || table.FallbackChainCount <= 0)
        {
            utf8 = ReadOnlySpan<byte>.Empty;
            return false;
        }

        ulong keyHash = key.Value;
        int chainLen = table.FallbackChainCount;
        for (int c = 0; c < chainLen; c++)
        {
            int bucketIdx = table.FallbackChain[c];
            ref readonly LocaleBucket bucket = ref table.Locales[bucketIdx];
            if (bucket.KeyToEntryIndex.TryGet(keyHash, out int entryIdx))
            {
                ref readonly LocEntryRecord entry = ref bucket.Entries[entryIdx];
                utf8 = entry.ByteLength > 0
                    ? new ReadOnlySpan<byte>(table.StringPool.Data + entry.ByteOffset, entry.ByteLength)
                    : ReadOnlySpan<byte>.Empty;
                return true;
            }
        }

        utf8 = ReadOnlySpan<byte>.Empty;
        return false;
    }

    /// <summary>
    /// O(1) zero-GC UTF-8 lookup by UTF-8 key bytes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetUtf8(in LocalizationTable table, ReadOnlySpan<byte> keyUtf8, out ReadOnlySpan<byte> utf8)
    {
        return TryGetUtf8(in table, StringId.HashUtf8(keyUtf8), out utf8);
    }

    /// <summary>
    /// O(1) zero-GC UTF-8 lookup by UTF-16 key text.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetUtf8(in LocalizationTable table, ReadOnlySpan<char> key, out ReadOnlySpan<byte> utf8)
    {
        return TryGetUtf8(in table, StringId.Hash(key), out utf8);
    }

    /// <summary>
    /// O(1) zero-GC exact lookup within a single locale bucket (no fallback chain).
    /// </summary>
    public static bool TryGetUtf8ForLocale(in LocalizationTable table, in LocaleCode locale, StringId key, out ReadOnlySpan<byte> utf8)
    {
        if (table.Initialized == 0 || locale.IsEmpty || !key.IsValid)
        {
            utf8 = ReadOnlySpan<byte>.Empty;
            return false;
        }

        if (table.LocaleIdToIndex.TryGet(locale.ToStringId().Value, out int bucketIdx))
        {
            ref readonly LocaleBucket bucket = ref table.Locales[bucketIdx];
            if (bucket.KeyToEntryIndex.TryGet(key.Value, out int entryIdx))
            {
                ref readonly LocEntryRecord entry = ref bucket.Entries[entryIdx];
                utf8 = entry.ByteLength > 0
                    ? new ReadOnlySpan<byte>(table.StringPool.Data + entry.ByteOffset, entry.ByteLength)
                    : ReadOnlySpan<byte>.Empty;
                return true;
            }
        }

        utf8 = ReadOnlySpan<byte>.Empty;
        return false;
    }

    /// <summary>
    /// O(1) zero-GC UTF-8 lookup returning <paramref name="fallback"/> (if non-empty) or applying
    /// <see cref="LocalizationTable.MissingKeyPolicy"/> when <paramref name="key"/> is missing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> GetUtf8(in LocalizationTable table, StringId key, ReadOnlySpan<byte> fallback = default)
    {
        if (TryGetUtf8(in table, key, out ReadOnlySpan<byte> utf8))
        {
            return utf8;
        }

        if (!fallback.IsEmpty)
        {
            return fallback;
        }

        return ApplyMissingPolicy(in table, key, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>
    /// O(1) zero-GC UTF-8 lookup by UTF-16 key text.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> GetUtf8(in LocalizationTable table, ReadOnlySpan<char> key, ReadOnlySpan<byte> fallback = default)
    {
        return GetUtf8(in table, StringId.Hash(key), fallback);
    }

    /// <summary>
    /// Checks whether <paramref name="textOrLocRef"/> starts with the <c>"@loc:"</c> binding prefix (0 GC)
    /// and outputs the trailing UTF-8 key slice.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsLocRef(ReadOnlySpan<byte> textOrLocRef, out ReadOnlySpan<byte> keyUtf8)
    {
        ReadOnlySpan<byte> prefix = LocRefPrefix;
        if (textOrLocRef.Length >= prefix.Length && textOrLocRef.Slice(0, prefix.Length).SequenceEqual(prefix))
        {
            keyUtf8 = textOrLocRef.Slice(prefix.Length);
            return true;
        }

        keyUtf8 = ReadOnlySpan<byte>.Empty;
        return false;
    }

    /// <summary>
    /// Resolves a UI/label UTF-8 string that may either be a <c>"@loc:&lt;key&gt;"</c> localization reference or literal text (0 GC).
    /// <list type="bullet">
    /// <item>If <paramref name="textOrLocRef"/> does NOT start with <c>"@loc:"</c>, outputs <paramref name="textOrLocRef"/> unchanged and returns <c>true</c>.</item>
    /// <item>If <paramref name="textOrLocRef"/> starts with <c>"@loc:"</c> and the key resolves in the active fallback chain, outputs the localized UTF-8 span and returns <c>true</c>.</item>
    /// <item>If <paramref name="textOrLocRef"/> starts with <c>"@loc:"</c> and the key is missing, outputs the <see cref="LocalizationTable.MissingKeyPolicy"/> fallback (empty, key slice, or <c>"[MISSING]"</c>) and returns <c>false</c>.</item>
    /// </list>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ResolveTextUtf8(in LocalizationTable table, ReadOnlySpan<byte> textOrLocRef, out ReadOnlySpan<byte> resolved)
    {
        if (!IsLocRef(textOrLocRef, out ReadOnlySpan<byte> keyUtf8))
        {
            resolved = textOrLocRef;
            return true;
        }

        if (keyUtf8.IsEmpty)
        {
            resolved = ApplyMissingPolicy(in table, StringId.Empty, ReadOnlySpan<byte>.Empty);
            return false;
        }

        StringId keyId = StringId.HashUtf8(keyUtf8);
        if (TryGetUtf8(in table, keyId, out resolved))
        {
            return true;
        }

        resolved = ApplyMissingPolicy(in table, keyId, keyUtf8);
        return false;
    }

    /// <summary>
    /// Looks up the stored UTF-8 key text for a registered <see cref="StringId"/> (0 GC).
    /// </summary>
    public static bool TryGetKeyNameUtf8(in LocalizationTable table, StringId key, out ReadOnlySpan<byte> keyUtf8)
    {
        if (table.Initialized != 0 && key.IsValid && table.KeyIdToMasterIndex.TryGet(key.Value, out int masterIdx))
        {
            ref readonly LocKeyRecord rec = ref table.Keys[masterIdx];
            keyUtf8 = rec.KeyByteLength > 0
                ? new ReadOnlySpan<byte>(table.StringPool.Data + rec.KeyByteOffset, rec.KeyByteLength)
                : ReadOnlySpan<byte>.Empty;
            return true;
        }

        keyUtf8 = ReadOnlySpan<byte>.Empty;
        return false;
    }

    // =========================================================================
    // ZERO-GC FORMATTING ({0}, {1}, {name}, {0:F1}, {{, }})
    // =========================================================================

    /// <summary>
    /// Looks up <paramref name="key"/> and formats positional (<c>{0}</c>) and named (<c>{name}</c>) arguments directly
    /// into <paramref name="dst"/> with 0 GC allocations and UTF-8 codepoint-boundary truncation safety.
    /// Returns <c>true</c> if the key resolved and the full formatted string fit into <paramref name="dst"/> without truncation.
    /// </summary>
    public static bool FormatUtf8(
        in LocalizationTable table,
        StringId key,
        Span<byte> dst,
        ReadOnlySpan<LocArg> args,
        out int bytesWritten)
    {
        if (!TryGetUtf8(in table, key, out ReadOnlySpan<byte> template))
        {
            ReadOnlySpan<byte> missingText = ApplyMissingPolicy(in table, key, ReadOnlySpan<byte>.Empty);
            bytesWritten = 0;
            if (!missingText.IsEmpty)
            {
                bool truncated = false;
                AppendUtf8Safe(dst, ref bytesWritten, missingText, ref truncated);
            }

            return false;
        }

        return FormatTemplateUtf8(in table, template, dst, args, out bytesWritten);
    }

    /// <summary>
    /// UTF-16 key overload of <see cref="FormatUtf8(in LocalizationTable, StringId, Span{byte}, ReadOnlySpan{LocArg}, out int)"/> (0 GC).
    /// When the key is missing under <see cref="LocMissingKeyPolicy.KeyName"/>, encodes <paramref name="key"/> directly into <paramref name="dst"/>.
    /// </summary>
    public static bool FormatUtf8(
        in LocalizationTable table,
        ReadOnlySpan<char> key,
        Span<byte> dst,
        ReadOnlySpan<LocArg> args,
        out int bytesWritten)
    {
        StringId keyId = StringId.Hash(key);
        if (TryGetUtf8(in table, keyId, out ReadOnlySpan<byte> template))
        {
            return FormatTemplateUtf8(in table, template, dst, args, out bytesWritten);
        }

        bytesWritten = 0;
        if (table.MissingKeyPolicy == LocMissingKeyPolicy.KeyName && !key.IsEmpty && !dst.IsEmpty)
        {
            OperationStatus status = Utf8.FromUtf16(
                key,
                dst,
                out int charsRead,
                out int written,
                replaceInvalidSequences: true,
                isFinalBlock: false);
            bytesWritten = written;
            if (status == OperationStatus.NeedMoreData && bytesWritten < dst.Length)
            {
                Utf8.FromUtf16(
                    key.Slice(charsRead),
                    dst.Slice(bytesWritten),
                    out _,
                    out int extra,
                    replaceInvalidSequences: true,
                    isFinalBlock: true);
                bytesWritten += extra;
            }

            return false;
        }

        ReadOnlySpan<byte> missingText = ApplyMissingPolicy(in table, keyId, ReadOnlySpan<byte>.Empty);
        if (!missingText.IsEmpty)
        {
            bool truncated = false;
            AppendUtf8Safe(dst, ref bytesWritten, missingText, ref truncated);
        }

        return false;
    }

    /// <summary>
    /// Formats a UTF-8 template span directly into <paramref name="dst"/> with 0 GC allocations and UTF-8 codepoint-boundary truncation safety.
    /// Supports <c>{{</c>/<c>}}</c> escaped braces, <c>{0}</c> positional placeholders, <c>{name}</c> named placeholders,
    /// optional format specifiers (e.g. <c>{0:F1}</c>, <c>{score:D4}</c>, <c>{hex:X}</c>), and nested <see cref="LocArgKind.LocKey"/> arguments.
    /// Returns <c>true</c> if the complete output fit in <paramref name="dst"/>; <c>false</c> if truncated.
    /// </summary>
    public static bool FormatTemplateUtf8(
        in LocalizationTable table,
        ReadOnlySpan<byte> templateUtf8,
        Span<byte> dst,
        ReadOnlySpan<LocArg> args,
        out int bytesWritten)
    {
        bytesWritten = 0;
        bool truncated = false;

        int pos = 0;
        int len = templateUtf8.Length;
        byte* numBuf = stackalloc byte[64];

        while (pos < len)
        {
            // Fast scan to next '{' or '}'
            int litStart = pos;
            while (pos < len && templateUtf8[pos] != (byte)'{' && templateUtf8[pos] != (byte)'}')
            {
                pos++;
            }

            if (pos > litStart)
            {
                AppendUtf8Safe(dst, ref bytesWritten, templateUtf8.Slice(litStart, pos - litStart), ref truncated);
            }

            if (pos >= len)
            {
                break;
            }

            byte ch = templateUtf8[pos];
            if (ch == (byte)'}')
            {
                if (pos + 1 < len && templateUtf8[pos + 1] == (byte)'}')
                {
                    AppendByteSafe(dst, ref bytesWritten, (byte)'}', ref truncated);
                    pos += 2;
                }
                else
                {
                    AppendByteSafe(dst, ref bytesWritten, (byte)'}', ref truncated);
                    pos++;
                }

                continue;
            }

            // ch == '{'
            if (pos + 1 < len && templateUtf8[pos + 1] == (byte)'{')
            {
                AppendByteSafe(dst, ref bytesWritten, (byte)'{', ref truncated);
                pos += 2;
                continue;
            }

            // Find matching closing '}'
            int closeIdx = -1;
            for (int k = pos + 1; k < len; k++)
            {
                if (templateUtf8[k] == (byte)'}')
                {
                    closeIdx = k;
                    break;
                }

                if (templateUtf8[k] == (byte)'{')
                {
                    // Nested unescaped '{' -> treat preceding fragment as literal
                    break;
                }
            }

            if (closeIdx < 0)
            {
                AppendByteSafe(dst, ref bytesWritten, (byte)'{', ref truncated);
                pos++;
                continue;
            }

            ReadOnlySpan<byte> inner = templateUtf8.Slice(pos + 1, closeIdx - pos - 1);
            if (inner.IsEmpty)
            {
                AppendUtf8Safe(dst, ref bytesWritten, templateUtf8.Slice(pos, closeIdx - pos + 1), ref truncated);
                pos = closeIdx + 1;
                continue;
            }

            // Split optional format specifier after ':'
            int colonIdx = inner.IndexOf((byte)':');
            ReadOnlySpan<byte> token = colonIdx >= 0 ? inner.Slice(0, colonIdx) : inner;
            ReadOnlySpan<byte> spec = colonIdx >= 0 ? inner.Slice(colonIdx + 1) : ReadOnlySpan<byte>.Empty;

            int argIndex = FindArgIndex(token, args);
            if (argIndex < 0)
            {
                // Unknown placeholder -> emit literally so missing args are visible
                AppendUtf8Safe(dst, ref bytesWritten, templateUtf8.Slice(pos, closeIdx - pos + 1), ref truncated);
                pos = closeIdx + 1;
                continue;
            }

            ref readonly LocArg arg = ref args[argIndex];
            FormatSingleArg(in table, in arg, spec, new Span<byte>(numBuf, 64), dst, ref bytesWritten, ref truncated);
            pos = closeIdx + 1;
        }

        return !truncated;
    }

    // =========================================================================
    // CJK & UNICODE SDF FONT GLYPH PRE-WARMING
    // =========================================================================

    /// <summary>
    /// Iterates all strings active under the current locale and calls <see cref="SdfFontLoader.EnsureUtf8Glyphs"/>
    /// so CJK and Unicode SDF glyphs are baked ahead of hot render loops.
    /// When <paramref name="includeFallbackChain"/> is true (default), resolves every master key through the active fallback chain
    /// so every string actually displayable in the current locale is warmed without wasting atlas space on shadowed fallback strings.
    /// </summary>
    public static int PrewarmLocaleGlyphs(
        in LocalizationTable table,
        ref FontAssetData font,
        ref AssetRegistry assets,
        LogState* log = null,
        bool includeFallbackChain = true)
    {
        if (table.Initialized == 0)
        {
            return 0;
        }

        int totalResolved = 0;
        int stringsProcessed = 0;

        if (includeFallbackChain)
        {
            for (int i = 0; i < table.Keys.Count; i++)
            {
                if (TryGetUtf8(in table, table.Keys[i].KeyId, out ReadOnlySpan<byte> utf8) && !utf8.IsEmpty)
                {
                    totalResolved += SdfFontLoader.EnsureUtf8Glyphs(ref font, ref assets, utf8, log);
                    stringsProcessed++;
                }
            }
        }
        else if (table.LocaleIdToIndex.TryGet(table.ActiveLocale.ToStringId().Value, out int bucketIdx))
        {
            ref readonly LocaleBucket bucket = ref table.Locales[bucketIdx];
            for (int i = 0; i < bucket.Entries.Count; i++)
            {
                ref readonly LocEntryRecord entry = ref bucket.Entries[i];
                if (entry.ByteLength > 0)
                {
                    ReadOnlySpan<byte> utf8 = new ReadOnlySpan<byte>(table.StringPool.Data + entry.ByteOffset, entry.ByteLength);
                    totalResolved += SdfFontLoader.EnsureUtf8Glyphs(ref font, ref assets, utf8, log);
                    stringsProcessed++;
                }
            }
        }

        if (log != null)
        {
            byte* locBuf = stackalloc byte[LocaleCode.MaxBytes];
            int locLen = table.ActiveLocale.CopyUtf8(new Span<byte>(locBuf, LocaleCode.MaxBytes));
            LogSystem.Info(log, $"Localization prewarmed glyphs for '{new ReadOnlySpan<byte>(locBuf, locLen)}' (strings={stringsProcessed}, glyphsResolved={totalResolved}, cachedUnicode={font.UnicodeGlyphCount})");
        }

        return totalResolved;
    }

    /// <summary>
    /// Prewarms all SDF glyphs used in a specific loaded locale bucket.
    /// </summary>
    public static int PrewarmLocaleGlyphs(
        in LocalizationTable table,
        ReadOnlySpan<char> localeCode,
        ref FontAssetData font,
        ref AssetRegistry assets,
        LogState* log = null)
    {
        if (table.Initialized == 0 || localeCode.IsEmpty)
        {
            return 0;
        }

        LocaleCode code = LocaleCode.From(localeCode);
        if (!table.LocaleIdToIndex.TryGet(code.ToStringId().Value, out int bucketIdx))
        {
            return 0;
        }

        int totalResolved = 0;
        int stringsProcessed = 0;
        ref readonly LocaleBucket bucket = ref table.Locales[bucketIdx];
        for (int i = 0; i < bucket.Entries.Count; i++)
        {
            ref readonly LocEntryRecord entry = ref bucket.Entries[i];
            if (entry.ByteLength > 0)
            {
                ReadOnlySpan<byte> utf8 = new ReadOnlySpan<byte>(table.StringPool.Data + entry.ByteOffset, entry.ByteLength);
                totalResolved += SdfFontLoader.EnsureUtf8Glyphs(ref font, ref assets, utf8, log);
                stringsProcessed++;
            }
        }

        if (log != null)
        {
            byte* locBuf = stackalloc byte[LocaleCode.MaxBytes];
            int locLen = code.CopyUtf8(new Span<byte>(locBuf, LocaleCode.MaxBytes));
            LogSystem.Info(log, $"Localization prewarmed glyphs for '{new ReadOnlySpan<byte>(locBuf, locLen)}' (strings={stringsProcessed}, glyphsResolved={totalResolved}, cachedUnicode={font.UnicodeGlyphCount})");
        }

        return totalResolved;
    }

    // =========================================================================
    // MISSING-KEY & COVERAGE AUDIT (0 GC)
    // =========================================================================

    /// <summary>
    /// Audits translation coverage for <paramref name="localeCode"/> against all master keys in <paramref name="table"/> (0 GC).
    /// Writes up to <paramref name="outMissingEntries"/>.Length missing key records into <paramref name="outMissingEntries"/>.
    /// </summary>
    public static LocCoverageReport AuditLocaleCoverage(
        in LocalizationTable table,
        ReadOnlySpan<char> localeCode,
        Span<LocMissingKeyEntry> outMissingEntries,
        out int writtenCount)
    {
        LocaleCode code = LocaleCode.From(localeCode);
        return AuditLocaleCoverage(in table, in code, outMissingEntries, out writtenCount);
    }

    /// <summary>
    /// Audits translation coverage for a pre-normalized <see cref="LocaleCode"/> against all master keys (0 GC).
    /// </summary>
    public static LocCoverageReport AuditLocaleCoverage(
        in LocalizationTable table,
        in LocaleCode locale,
        Span<LocMissingKeyEntry> outMissingEntries,
        out int writtenCount)
    {
        writtenCount = 0;
        LocCoverageReport report = new LocCoverageReport
        {
            Locale = locale,
            TotalKeys = table.Initialized != 0 ? table.Keys.Count : 0,
        };

        if (table.Initialized == 0 || table.Keys.Count == 0)
        {
            return report;
        }

        int exactBucketIdx = -1;
        if (!locale.IsEmpty && table.LocaleIdToIndex.TryGet(locale.ToStringId().Value, out int foundIdx))
        {
            exactBucketIdx = foundIdx;
        }

        // Build fallback chain for this audited locale on stack (excluding exactBucketIdx)
        int* fbBuckets = stackalloc int[LocalizationTable.MaxFallbackChain];
        int fbCount = BuildFallbackChainForLocale(in table, in locale, in table.FallbackLocale, fbBuckets, LocalizationTable.MaxFallbackChain, excludeBucketIndex: exactBucketIdx);

        for (int i = 0; i < table.Keys.Count; i++)
        {
            ref readonly LocKeyRecord keyRec = ref table.Keys[i];
            ulong keyHash = keyRec.KeyId.Value;

            if (exactBucketIdx >= 0 && table.Locales[exactBucketIdx].KeyToEntryIndex.TryGet(keyHash, out _))
            {
                report.TranslatedKeys++;
                continue;
            }

            report.MissingKeys++;
            byte covered = 0;
            for (int c = 0; c < fbCount; c++)
            {
                if (table.Locales[fbBuckets[c]].KeyToEntryIndex.TryGet(keyHash, out _))
                {
                    covered = 1;
                    break;
                }
            }

            if (covered != 0)
            {
                report.FallbackCoveredKeys++;
            }
            else
            {
                report.UncoveredKeys++;
            }

            if (writtenCount < outMissingEntries.Length)
            {
                outMissingEntries[writtenCount++] = new LocMissingKeyEntry
                {
                    KeyId = keyRec.KeyId,
                    KeyByteOffset = keyRec.KeyByteOffset,
                    KeyByteLength = keyRec.KeyByteLength,
                    CoveredByFallback = covered,
                };
            }
        }

        return report;
    }

    /// <summary>
    /// Audits all loaded locales in <paramref name="table"/> (0 GC) and returns the total missing entry count across all locales.
    /// Optionally logs a per-locale coverage summary to <paramref name="log"/>.
    /// </summary>
    public static int AuditAllLocales(
        in LocalizationTable table,
        Span<LocCoverageReport> outReports,
        out int writtenCount,
        LogState* log = null)
    {
        writtenCount = 0;
        if (table.Initialized == 0 || table.Locales.Count == 0)
        {
            return 0;
        }

        int totalMissing = 0;
        byte* locBuf = stackalloc byte[LocaleCode.MaxBytes];

        for (int i = 0; i < table.Locales.Count; i++)
        {
            LocaleCode code = table.Locales[i].Code;
            LocCoverageReport rep = AuditLocaleCoverage(in table, in code, Span<LocMissingKeyEntry>.Empty, out _);
            totalMissing += rep.MissingKeys;

            if (writtenCount < outReports.Length)
            {
                outReports[writtenCount++] = rep;
            }

            if (log != null)
            {
                int locLen = code.CopyUtf8(new Span<byte>(locBuf, LocaleCode.MaxBytes));
                ReadOnlySpan<byte> locSpan = new ReadOnlySpan<byte>(locBuf, locLen);
                float pct = rep.CoverageRatio * 100f;
                if (rep.MissingKeys == 0)
                {
                    LogSystem.Info(log, $"Localization audit '{locSpan}': {rep.TranslatedKeys}/{rep.TotalKeys} ({pct:F1}%)");
                }
                else
                {
                    LogSystem.Warn(log, $"Localization audit '{locSpan}': {rep.TranslatedKeys}/{rep.TotalKeys} ({pct:F1}%), missing={rep.MissingKeys} (fallbackCovered={rep.FallbackCoveredKeys}, uncovered={rep.UncoveredKeys})");
                }
            }
        }

        return totalMissing;
    }

    /// <summary>
    /// Returns the zero-GC UTF-8 key text for a <see cref="LocMissingKeyEntry"/> produced by <see cref="AuditLocaleCoverage"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> GetKeyNameUtf8(in LocalizationTable table, in LocMissingKeyEntry entry)
    {
        if (table.Initialized == 0 || entry.KeyByteLength <= 0 || table.StringPool.Data == null)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        if (entry.KeyByteOffset < 0 || entry.KeyByteOffset + entry.KeyByteLength > table.StringPool.Count)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        return new ReadOnlySpan<byte>(table.StringPool.Data + entry.KeyByteOffset, entry.KeyByteLength);
    }

    // =========================================================================
    // INTERNAL HELPERS
    // =========================================================================

    internal static int GetOrCreateLocaleBucket(ref LocalizationTable table, in LocaleCode locale)
    {
        StringId locId = locale.ToStringId();
        if (table.LocaleIdToIndex.TryGet(locId.Value, out int existingIdx))
        {
            return existingIdx;
        }

        int newIdx = table.Locales.Count;
        LocaleBucket bucket = default;
        bool addedToList = false;
        try
        {
            bucket.Code = locale;
            bucket.LocaleId = locId;
            bucket.Entries = NativeList<LocEntryRecord>.CreateGrowable(64);
            bucket.KeyToEntryIndex = LocNativeHashMap.Create(64);
            table.Locales.Add(in bucket);
            addedToList = true;
            table.LocaleIdToIndex.Set(locId.Value, newIdx);
            return newIdx;
        }
        catch
        {
            if (addedToList)
            {
                table.Locales.Count = newIdx;
            }

            bucket.Entries.Dispose();
            bucket.KeyToEntryIndex.Dispose();
            throw;
        }
    }

    internal static int GetOrCreateMasterKey(ref LocalizationTable table, ReadOnlySpan<byte> keyUtf8, out StringId keyId)
    {
        keyId = StringId.HashUtf8(keyUtf8);
        if (table.KeyIdToMasterIndex.TryGet(keyId.Value, out int existingIdx))
        {
            return existingIdx;
        }

        int prevPoolCount = table.StringPool.Count;
        int prevKeysCount = table.Keys.Count;
        try
        {
            int byteOff = AppendToStringPool(ref table.StringPool, keyUtf8);
            int newIdx = table.Keys.Count;
            table.Keys.Add(new LocKeyRecord
            {
                KeyId = keyId,
                KeyByteOffset = byteOff,
                KeyByteLength = keyUtf8.Length,
            });
            table.KeyIdToMasterIndex.Set(keyId.Value, newIdx);
            return newIdx;
        }
        catch
        {
            table.StringPool.Count = prevPoolCount;
            table.Keys.Count = prevKeysCount;
            throw;
        }
    }

    internal static bool SetEntryInternal(
        ref LocalizationTable table,
        int bucketIdx,
        StringId keyId,
        int masterKeyIdx,
        ReadOnlySpan<byte> valueUtf8)
    {
        int prevPoolCount = table.StringPool.Count;
        ref LocaleBucket bucket = ref table.Locales[bucketIdx];
        int prevEntriesCount = bucket.Entries.Count;

        try
        {
            int byteOff = AppendToStringPool(ref table.StringPool, valueUtf8);

            if (bucket.KeyToEntryIndex.TryGet(keyId.Value, out int existingEntryIdx))
            {
                ref LocEntryRecord existing = ref bucket.Entries[existingEntryIdx];
                existing.ByteOffset = byteOff;
                existing.ByteLength = valueUtf8.Length;
                return true;
            }

            int newEntryIdx = bucket.Entries.Count;
            bucket.Entries.Add(new LocEntryRecord
            {
                KeyId = keyId,
                MasterKeyIndex = masterKeyIdx,
                ByteOffset = byteOff,
                ByteLength = valueUtf8.Length,
            });
            bucket.KeyToEntryIndex.Set(keyId.Value, newEntryIdx);
            return false;
        }
        catch
        {
            table.StringPool.Count = prevPoolCount;
            bucket.Entries.Count = prevEntriesCount;
            throw;
        }
    }

    internal static void RebuildFallbackChain(ref LocalizationTable table)
    {
        int* chain = stackalloc int[LocalizationTable.MaxFallbackChain];
        int count = BuildFallbackChainForLocale(in table, in table.ActiveLocale, in table.FallbackLocale, chain, LocalizationTable.MaxFallbackChain, excludeBucketIndex: -1);
        table.FallbackChainCount = count;
        for (int i = 0; i < count; i++)
        {
            table.FallbackChain[i] = chain[i];
        }
    }

    internal static void BumpVersion(ref LocalizationTable table)
    {
        uint next = table.LocaleVersion + 1u;
        table.LocaleVersion = next == 0u ? 1u : next;
    }

    private static int BuildFallbackChainForLocale(
        in LocalizationTable table,
        in LocaleCode primary,
        in LocaleCode fallback,
        int* outChain,
        int maxChain,
        int excludeBucketIndex)
    {
        int count = 0;
        AppendLocaleAndParents(in table, in primary, outChain, maxChain, excludeBucketIndex, ref count);
        AppendLocaleAndParents(in table, in fallback, outChain, maxChain, excludeBucketIndex, ref count);
        return count;
    }

    private static void AppendLocaleAndParents(
        in LocalizationTable table,
        in LocaleCode startLocale,
        int* outChain,
        int maxChain,
        int excludeBucketIndex,
        ref int count)
    {
        LocaleCode cur = startLocale;
        while (!cur.IsEmpty && count < maxChain)
        {
            if (table.LocaleIdToIndex.TryGet(cur.ToStringId().Value, out int bucketIdx) && bucketIdx != excludeBucketIndex)
            {
                bool alreadyPresent = false;
                for (int i = 0; i < count; i++)
                {
                    if (outChain[i] == bucketIdx)
                    {
                        alreadyPresent = true;
                        break;
                    }
                }

                if (!alreadyPresent)
                {
                    outChain[count++] = bucketIdx;
                }
            }

            if (!cur.TryGetParent(out LocaleCode parent))
            {
                break;
            }

            cur = parent;
        }
    }

    private static bool HasLocaleOrParent(in LocalizationTable table, in LocaleCode locale)
    {
        LocaleCode cur = locale;
        while (!cur.IsEmpty)
        {
            if (table.LocaleIdToIndex.TryGet(cur.ToStringId().Value, out _))
            {
                return true;
            }

            if (!cur.TryGetParent(out LocaleCode parent))
            {
                break;
            }

            cur = parent;
        }

        return false;
    }

    private static int AppendToStringPool(ref NativeList<byte> pool, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return 0;
        }

        int offset = pool.Count;
        pool.EnsureCapacity(checked(offset + bytes.Length));
        bytes.CopyTo(new Span<byte>(pool.Data + offset, bytes.Length));
        pool.Count = offset + bytes.Length;
        return offset;
    }

    private static ReadOnlySpan<byte> ApplyMissingPolicy(
        in LocalizationTable table,
        StringId keyId,
        ReadOnlySpan<byte> explicitKeyUtf8)
    {
        switch (table.MissingKeyPolicy)
        {
            case LocMissingKeyPolicy.KeyName:
                if (!explicitKeyUtf8.IsEmpty)
                {
                    return explicitKeyUtf8;
                }

                if (TryGetKeyNameUtf8(in table, keyId, out ReadOnlySpan<byte> storedKey))
                {
                    return storedKey;
                }

                return ReadOnlySpan<byte>.Empty;

            case LocMissingKeyPolicy.MissingIndicator:
                return MissingIndicatorUtf8;

            default:
                return ReadOnlySpan<byte>.Empty;
        }
    }

    private static bool TryGetBundlePackPath(in BundleManager bundles, BundleId bundleId, out string packPath)
    {
        packPath = string.Empty;
        if (!bundleId.IsValid || bundles.Bundles == null || bundleId.Index >= (uint)bundles.Count)
        {
            return false;
        }

        ref readonly AssetBundleData b = ref bundles.Bundles[bundleId.Index];
        if (b.Handle != bundleId || b.PackPath.Length <= 0)
        {
            return false;
        }

        packPath = b.PackPath.ToString();
        return !string.IsNullOrEmpty(packPath);
    }

    private static LocaleCode InferLocaleFromFileName(string filePath)
    {
        string stem = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(stem))
        {
            return default;
        }

        // Pattern 1: "ui.zh-CN.csv", "dialogue.ja.csv", "ui.zh_CN.csv" -> segment after last '.'
        int lastDot = stem.LastIndexOf('.');
        if (lastDot >= 0 && lastDot + 1 < stem.Length)
        {
            string afterDot = stem.Substring(lastDot + 1);
            if (IsPlausibleLocaleTag(afterDot))
            {
                return LocaleCode.From(afterDot);
            }
        }

        // Pattern 2: whole stem is a clean BCP-47 hyphen tag ("en", "ja", "zh-CN", "zh-Hans-CN")
        // or a strict POSIX underscore tag ("zh_CN", "pt_BR", "zh_Hans_CN" — NOT lowercase prefix_lang like "dlc_ja" or "ui_ja")
        if (IsPlausibleLocaleTag(stem))
        {
            return LocaleCode.From(stem);
        }

        // Pattern 3: prefix + underscore + locale tag ("dlc_ja.csv", "ui_ja.csv", "ui_zh-CN.csv", "dialogue_zh_CN.csv", "02_zh-CN.csv")
        int idx = stem.IndexOf('_');
        while (idx >= 0 && idx + 1 < stem.Length)
        {
            string suffix = stem.Substring(idx + 1);
            if (IsPlausibleLocaleTag(suffix))
            {
                return LocaleCode.From(suffix);
            }

            idx = stem.IndexOf('_', idx + 1);
        }

        return default;
    }

    private static bool IsPlausibleLocaleTag(ReadOnlySpan<char> tag)
    {
        return IsBcp47HyphenLocaleTag(tag) || IsStrictPosixLocaleTag(tag);
    }

    private static bool IsBcp47HyphenLocaleTag(ReadOnlySpan<char> tag)
    {
        if (tag.Length < 2 || tag.Length > LocaleCode.MaxBytes)
        {
            return false;
        }

        int i = 0;
        while (i < tag.Length && IsAsciiLetterChar(tag[i]))
        {
            i++;
        }

        if (i < 2 || i > 3)
        {
            return false;
        }

        if (i == tag.Length)
        {
            return true;
        }

        while (i < tag.Length)
        {
            if (tag[i] != '-')
            {
                return false;
            }

            i++;
            int segStart = i;
            while (i < tag.Length && (IsAsciiLetterChar(tag[i]) || IsAsciiDigitChar(tag[i])))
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

    private static bool IsStrictPosixLocaleTag(ReadOnlySpan<char> tag)
    {
        if (tag.Length < 5 || tag.Length > LocaleCode.MaxBytes)
        {
            return false;
        }

        // First subtag: 2-3 lowercase ISO-639 letters (e.g. "zh", "pt", "en")
        int i = 0;
        while (i < tag.Length && IsAsciiLowerChar(tag[i]))
        {
            i++;
        }

        if (i < 2 || i > 3 || i >= tag.Length || tag[i] != '_')
        {
            return false;
        }

        // Remaining underscore-separated subtags must be strict script (TitleCase 4-letter),
        // region (UPPERCASE 2-letter), or numeric UN M.49 (3 digits) — never lowercase 2-letter words like "ui_ja" or "dlc_ja"
        bool sawRegion = false;
        int subtagCount = 0;
        while (i < tag.Length)
        {
            if (tag[i] != '_')
            {
                return false;
            }

            i++;
            int segStart = i;
            while (i < tag.Length && tag[i] != '_')
            {
                if (!IsAsciiLetterChar(tag[i]) && !IsAsciiDigitChar(tag[i]))
                {
                    return false;
                }

                i++;
            }

            int segLen = i - segStart;
            subtagCount++;
            if (subtagCount > 2)
            {
                return false;
            }

            if (segLen == 2)
            {
                // Strict UPPERCASE 2-letter region (CN, US, BR, JP, TW)
                if (sawRegion || !IsAsciiUpperChar(tag[segStart]) || !IsAsciiUpperChar(tag[segStart + 1]))
                {
                    return false;
                }

                sawRegion = true;
            }
            else if (segLen == 4)
            {
                // Strict TitleCase 4-letter script (Hans, Hant, Latn, Cyrl), only before region
                if (sawRegion || subtagCount != 1 || !IsAsciiUpperChar(tag[segStart]) ||
                    !IsAsciiLowerChar(tag[segStart + 1]) || !IsAsciiLowerChar(tag[segStart + 2]) || !IsAsciiLowerChar(tag[segStart + 3]))
                {
                    return false;
                }
            }
            else if (segLen == 3)
            {
                // Strict 3-digit UN M.49 region (419)
                if (sawRegion || !IsAsciiDigitChar(tag[segStart]) || !IsAsciiDigitChar(tag[segStart + 1]) || !IsAsciiDigitChar(tag[segStart + 2]))
                {
                    return false;
                }

                sawRegion = true;
            }
            else
            {
                return false;
            }
        }

        return subtagCount > 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiLetterChar(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiLowerChar(char c) => c >= 'a' && c <= 'z';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiUpperChar(char c) => c >= 'A' && c <= 'Z';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiDigitChar(char c) => c >= '0' && c <= '9';

    private static int FindArgIndex(ReadOnlySpan<byte> token, ReadOnlySpan<LocArg> args)
    {
        if (token.IsEmpty || args.IsEmpty)
        {
            return -1;
        }

        // Check pure non-negative integer positional index first
        bool allDigits = true;
        int parsed = 0;
        for (int i = 0; i < token.Length; i++)
        {
            byte b = token[i];
            if (b < (byte)'0' || b > (byte)'9')
            {
                allDigits = false;
                break;
            }

            if (parsed > 100_000)
            {
                allDigits = false;
                break;
            }

            parsed = parsed * 10 + (b - (byte)'0');
        }

        if (allDigits && (uint)parsed < (uint)args.Length)
        {
            return parsed;
        }

        // Named argument lookup via zero-GC FNV-1a UTF-8 hash
        StringId nameHash = StringId.HashUtf8(token);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Name == nameHash)
            {
                return i;
            }
        }

        return -1;
    }

    private static void FormatSingleArg(
        in LocalizationTable table,
        in LocArg arg,
        ReadOnlySpan<byte> spec,
        Span<byte> tempBuf,
        Span<byte> dst,
        ref int bytesWritten,
        ref bool truncated)
    {
        char* fmtChars = stackalloc char[4];

        switch (arg.Kind)
        {
            case LocArgKind.Int64:
            {
                int fmtLen = BuildValidatedIntegerFormatSpec(spec, fmtChars);
                ReadOnlySpan<char> fmt = fmtLen > 0 ? new ReadOnlySpan<char>(fmtChars, fmtLen) : ReadOnlySpan<char>.Empty;
                if (arg.IntValue.TryFormat(tempBuf, out int intLen, fmt, CultureInfo.InvariantCulture) ||
                    (fmtLen > 0 && arg.IntValue.TryFormat(tempBuf, out intLen, ReadOnlySpan<char>.Empty, CultureInfo.InvariantCulture)))
                {
                    AppendUtf8Safe(dst, ref bytesWritten, tempBuf.Slice(0, intLen), ref truncated);
                }

                break;
            }

            case LocArgKind.UInt64:
            {
                ulong uVal = unchecked((ulong)arg.IntValue);
                int fmtLen = BuildValidatedIntegerFormatSpec(spec, fmtChars);
                ReadOnlySpan<char> fmt = fmtLen > 0 ? new ReadOnlySpan<char>(fmtChars, fmtLen) : ReadOnlySpan<char>.Empty;
                if (uVal.TryFormat(tempBuf, out int uintLen, fmt, CultureInfo.InvariantCulture) ||
                    (fmtLen > 0 && uVal.TryFormat(tempBuf, out uintLen, ReadOnlySpan<char>.Empty, CultureInfo.InvariantCulture)))
                {
                    AppendUtf8Safe(dst, ref bytesWritten, tempBuf.Slice(0, uintLen), ref truncated);
                }

                break;
            }

            case LocArgKind.Float:
            {
                float fVal = (float)arg.FloatValue;
                int fmtLen = BuildValidatedFloatFormatSpec(spec, arg.Precision, fmtChars);
                ReadOnlySpan<char> fmt = fmtLen > 0 ? new ReadOnlySpan<char>(fmtChars, fmtLen) : ReadOnlySpan<char>.Empty;
                if (fVal.TryFormat(tempBuf, out int floatLen, fmt, CultureInfo.InvariantCulture) ||
                    (fmtLen > 0 && fVal.TryFormat(tempBuf, out floatLen, ReadOnlySpan<char>.Empty, CultureInfo.InvariantCulture)))
                {
                    AppendUtf8Safe(dst, ref bytesWritten, tempBuf.Slice(0, floatLen), ref truncated);
                }

                break;
            }

            case LocArgKind.Double:
            {
                int fmtLen = BuildValidatedFloatFormatSpec(spec, arg.Precision, fmtChars);
                ReadOnlySpan<char> fmt = fmtLen > 0 ? new ReadOnlySpan<char>(fmtChars, fmtLen) : ReadOnlySpan<char>.Empty;
                if (arg.FloatValue.TryFormat(tempBuf, out int dblLen, fmt, CultureInfo.InvariantCulture) ||
                    (fmtLen > 0 && arg.FloatValue.TryFormat(tempBuf, out dblLen, ReadOnlySpan<char>.Empty, CultureInfo.InvariantCulture)))
                {
                    AppendUtf8Safe(dst, ref bytesWritten, tempBuf.Slice(0, dblLen), ref truncated);
                }

                break;
            }

            case LocArgKind.Bool:
                AppendUtf8Safe(dst, ref bytesWritten, arg.IntValue != 0 ? TrueUtf8 : FalseUtf8, ref truncated);
                break;

            case LocArgKind.Utf8Ptr:
                if (arg.Utf8Ptr != null && arg.Utf8Length > 0)
                {
                    AppendUtf8Safe(dst, ref bytesWritten, new ReadOnlySpan<byte>(arg.Utf8Ptr, arg.Utf8Length), ref truncated);
                }

                break;

            case LocArgKind.InlineUtf8:
                if (arg.InlineUtf8.Length > 0)
                {
                    int copyLen = arg.InlineUtf8.Length > FixedString64.MaxBytes ? FixedString64.MaxBytes : arg.InlineUtf8.Length;
                    fixed (byte* inlinePtr = arg.InlineUtf8.Data)
                    {
                        AppendUtf8Safe(dst, ref bytesWritten, new ReadOnlySpan<byte>(inlinePtr, copyLen), ref truncated);
                    }
                }

                break;

            case LocArgKind.LocKey:
            {
                StringId nestedKey = new StringId(unchecked((ulong)arg.IntValue));
                ReadOnlySpan<byte> nestedText = GetUtf8(in table, nestedKey);
                if (!nestedText.IsEmpty)
                {
                    AppendUtf8Safe(dst, ref bytesWritten, nestedText, ref truncated);
                }

                break;
            }
        }
    }

    private static int BuildValidatedIntegerFormatSpec(ReadOnlySpan<byte> spec, char* outChars)
    {
        if (spec.IsEmpty)
        {
            return 0;
        }

        byte sym = spec[0];
        bool allowPrecision;
        if (sym == (byte)'D' || sym == (byte)'d' || sym == (byte)'N' || sym == (byte)'n' || sym == (byte)'X' || sym == (byte)'x')
        {
            allowPrecision = true;
        }
        else if (sym == (byte)'G' || sym == (byte)'g')
        {
            allowPrecision = false;
        }
        else
        {
            return 0;
        }

        if (spec.Length == 1)
        {
            outChars[0] = (char)sym;
            return 1;
        }

        if (!allowPrecision)
        {
            return 0;
        }

        if (!TryParseSpecPrecision(spec.Slice(1), maxPrecision: 20, out int precision))
        {
            return 0;
        }

        return WriteStandardFormatChars((char)sym, precision, outChars);
    }

    private static int BuildValidatedFloatFormatSpec(ReadOnlySpan<byte> spec, byte defaultPrecision, char* outChars)
    {
        if (!spec.IsEmpty)
        {
            byte sym = spec[0];
            bool validFloatSym = sym == (byte)'G' || sym == (byte)'g'
                || sym == (byte)'F' || sym == (byte)'f'
                || sym == (byte)'E' || sym == (byte)'e'
                || sym == (byte)'N' || sym == (byte)'n';

            if (validFloatSym)
            {
                if (spec.Length == 1)
                {
                    outChars[0] = (char)sym;
                    return 1;
                }

                if (TryParseSpecPrecision(spec.Slice(1), maxPrecision: 15, out int precision))
                {
                    return WriteStandardFormatChars((char)sym, precision, outChars);
                }
            }
        }

        if (defaultPrecision != LocArg.DefaultPrecision)
        {
            int clamped = defaultPrecision > 9 ? 9 : defaultPrecision;
            return WriteStandardFormatChars('F', clamped, outChars);
        }

        return 0;
    }

    private static bool TryParseSpecPrecision(ReadOnlySpan<byte> digits, int maxPrecision, out int precision)
    {
        precision = 0;
        if (digits.IsEmpty)
        {
            return false;
        }

        for (int i = 0; i < digits.Length; i++)
        {
            byte b = digits[i];
            if (b < (byte)'0' || b > (byte)'9')
            {
                return false;
            }

            if (precision <= maxPrecision)
            {
                precision = precision * 10 + (b - (byte)'0');
            }
        }

        if (precision > maxPrecision)
        {
            precision = maxPrecision;
        }

        return true;
    }

    private static int WriteStandardFormatChars(char sym, int precision, char* outChars)
    {
        outChars[0] = sym;
        if (precision < 10)
        {
            outChars[1] = (char)('0' + precision);
            return 2;
        }

        outChars[1] = (char)('0' + (precision / 10));
        outChars[2] = (char)('0' + (precision % 10));
        return 3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendByteSafe(Span<byte> dst, ref int bytesWritten, byte b, ref bool truncated)
    {
        if (truncated)
        {
            return;
        }

        if (bytesWritten < dst.Length)
        {
            dst[bytesWritten++] = b;
        }
        else
        {
            truncated = true;
        }
    }

    private static void AppendUtf8Safe(Span<byte> dst, ref int bytesWritten, ReadOnlySpan<byte> src, ref bool truncated)
    {
        if (src.IsEmpty)
        {
            return;
        }

        if (truncated)
        {
            return;
        }

        int remaining = dst.Length - bytesWritten;
        if (remaining <= 0)
        {
            truncated = true;
            return;
        }

        if (src.Length <= remaining)
        {
            src.CopyTo(dst.Slice(bytesWritten, src.Length));
            bytesWritten += src.Length;
            return;
        }

        // Truncate strictly at a valid UTF-8 codepoint boundary so multi-byte CJK/Unicode sequences are never split
        int copyLen = ComputeUtf8SafePrefixLength(src, remaining);
        if (copyLen > 0)
        {
            src.Slice(0, copyLen).CopyTo(dst.Slice(bytesWritten, copyLen));
            bytesWritten += copyLen;
        }

        truncated = true;
    }

    private static int ComputeUtf8SafePrefixLength(ReadOnlySpan<byte> utf8, int maxBytes)
    {
        if (maxBytes <= 0 || utf8.IsEmpty)
        {
            return 0;
        }

        if (utf8.Length <= maxBytes)
        {
            return utf8.Length;
        }

        int len = maxBytes;
        int steps = 0;
        while (len > 0 && steps < 4 && (utf8[len] & 0xC0) == 0x80)
        {
            len--;
            steps++;
        }

        if (len <= 0)
        {
            return 0;
        }

        // Verify the final codepoint before 'len' isn't an incomplete multi-byte lead sequence
        int leadPos = len - 1;
        int back = 0;
        while (leadPos > 0 && back < 3 && (utf8[leadPos] & 0xC0) == 0x80)
        {
            leadPos--;
            back++;
        }

        byte lead = utf8[leadPos];
        int expectedLen;
        if ((lead & 0x80) == 0)
        {
            expectedLen = 1;
        }
        else if ((lead & 0xE0) == 0xC0)
        {
            expectedLen = 2;
        }
        else if ((lead & 0xF0) == 0xE0)
        {
            expectedLen = 3;
        }
        else if ((lead & 0xF8) == 0xF0)
        {
            expectedLen = 4;
        }
        else
        {
            return leadPos;
        }

        if (leadPos + expectedLen > len)
        {
            return leadPos;
        }

        return len;
    }
}

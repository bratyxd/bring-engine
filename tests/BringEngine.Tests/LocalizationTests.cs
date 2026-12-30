using System;
using System.IO;
using System.Text;
using System.Text.Unicode;
using BringEngine.Assets;
using BringEngine.Assets.Bundles;
using BringEngine.Assets.Compression;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Packing;
using BringEngine.Core.Handles;
using BringEngine.Core.Localization;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;

namespace BringEngine.Tests;

public static unsafe class LocalizationTests
{
    public static void RunAll()
    {
        Console.WriteLine("\n=== Localization System (CSV, Locale Switching, Zero-GC Format, CJK Prewarm) Tests ===");
        Assert.Run("Localization_MultiColumnCsv_Rfc4180_Bom_Quotes_Multiline_Escapes_Metadata", &TestMultiColumnCsvAndRfc4180);
        Assert.Run("Localization_PerLocaleCsv_AdditiveMerge_And_DirectoryLoad", &TestPerLocaleCsvAndDirectoryMerge);
        Assert.Run("Localization_LocaleSwitching_RegionalFallback_And_LocaleVersion", &TestLocaleSwitchingAndRegionalFallback);
        Assert.Run("Localization_ResolveTextUtf8_LocRef_And_MissingPolicies", &TestResolveTextUtf8AndMissingPolicies);
        Assert.Run("Localization_FormatUtf8_Positional_Named_NestedLocKey_And_Utf8SafeTruncation", &TestFormatUtf8AndTruncation);
        Assert.Run("Localization_BpackRawBlob_And_BundleManager_RoundTrip", &TestBpackRawBlobRoundTrip);
        Assert.Run("Localization_PrewarmLocaleGlyphs_And_Logging", &TestPrewarmLocaleGlyphsAndLogging);
        Assert.Run("Localization_MissingKeyCoverageAudit", &TestMissingKeyCoverageAudit);
        Assert.Run("Localization_FormatSpecifiers_Extremes_SelfRef_And_MissingKeyName", &TestFormatSpecifiersAndEdgeValues);
        Assert.Run("Localization_TsvDelimiters_InvalidDelimiters_EmptyValues_And_Comments", &TestTsvDelimitersAndOptions);
        Assert.Run("Localization_DirectoryLocaleInference_And_HeaderlessPerLocale", &TestDirectoryLocaleInferenceAndHeaderlessPerLocale);
        Assert.Run("Localization_LocaleCodeValidation_And_UseAfterDisposeSafety", &TestLocaleCodeValidationAndUseAfterDispose);
        Assert.Run("Localization_ZeroGcHotPaths_And_ZeroNativeLeaks", &TestZeroGcAndZeroLeaks);
    }

    private static void TestMultiColumnCsvAndRfc4180()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "en", fallbackLocale: "en");

        try
        {
            // UTF-8 BOM + comment rows + blank lines + metadata columns + RFC 4180 quotes, commas, escaped quotes, embedded CRLF & LF, CJK + Turkish + German
            string csvText =
                "# Main game localization sheet\r\n" +
                "\r\n" +
                "key,notes,en,ja,zh-CN,tr,de,context,#comment,_internal\r\n" +
                "# Menu buttons\r\n" +
                "menu.play,Start button,Play,プレイ,开始游戏,Oyna,Spielen,Main menu,ok,1\r\n" +
                "menu.quote,,\"Say \"\"Hello, World!\"\"\",\"「\"\"こんにちは、世界！\"\"」\",\"说“你好，世界！”\",\"\"\"Merhaba\"\" de\",\"Sag \"\"Hallo, Welt!\"\"\",Dialogue,,\r\n" +
                "menu.multiline,,\"Line 1\r\nLine 2\nLine 3\",\"一行目\r\n二行目\",\"第一行\n第二行\",\"Satır 1\r\nSatır 2\",\"Zeile 1\r\nZeile 2\",Tooltip,,\r\n" +
                "\"#literal.hash\",,Hash Key,ハッシュキー,哈希键,Kare,Raute,,,\r\n" +
                "menu.only_en,,Only English,,,,,\r\n" +
                "   \r\n";

            byte[] bom = new byte[] { 0xEF, 0xBB, 0xBF };
            byte[] body = Encoding.UTF8.GetBytes(csvText);
            byte[] withBom = new byte[bom.Length + body.Length];
            bom.CopyTo(withBom, 0);
            body.CopyTo(withBom, bom.Length);

            LocLoadResult res = LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, withBom, sourceName: "main.csv");
            Assert.True(res.IsSuccess, $"Multi-column CSV load succeeded ({res.ErrorMessage})");
            Assert.Equal(5, res.LocalesAdded, "Loaded 5 locales (en, ja, zh-CN, tr, de) ignoring notes/context/#comment/_internal");
            Assert.Equal(5, loc.LocaleCount, "Table reports 5 locales");
            Assert.Equal(5, loc.KeyCount, "Table registered 5 master keys");
            Assert.True(LocalizationSystem.HasLocale(in loc, "en"), "Has en");
            Assert.True(LocalizationSystem.HasLocale(in loc, "ja"), "Has ja");
            Assert.True(LocalizationSystem.HasLocale(in loc, "zh-CN"), "Has zh-CN");
            Assert.True(LocalizationSystem.HasLocale(in loc, "zh_cn"), "Case/underscore-insensitive HasLocale matches zh-CN");
            Assert.True(LocalizationSystem.HasLocale(in loc, "tr"), "Has tr");
            Assert.True(LocalizationSystem.HasLocale(in loc, "de"), "Has de");
            Assert.True(!LocalizationSystem.HasLocale(in loc, "notes"), "Metadata column 'notes' was ignored");
            Assert.True(!LocalizationSystem.HasLocale(in loc, "context"), "Metadata column 'context' was ignored");

            AssertUtf8Equal("Play", LocalizationSystem.GetUtf8(in loc, "menu.play"), "en menu.play");
            AssertUtf8Equal("Say \"Hello, World!\"", LocalizationSystem.GetUtf8(in loc, "menu.quote"), "RFC 4180 escaped quotes and comma");
            AssertUtf8Equal("Line 1\nLine 2\nLine 3", LocalizationSystem.GetUtf8(in loc, "menu.multiline"), "Embedded CRLF normalized to LF by default");
            AssertUtf8Equal("Hash Key", LocalizationSystem.GetUtf8(in loc, "#literal.hash"), "Quoted key starting with '#' not treated as comment");

            // Japanese verification
            Assert.True(LocalizationSystem.SetLocale(ref loc, "ja"), "Switched to ja");
            AssertUtf8Equal("プレイ", LocalizationSystem.GetUtf8(in loc, "menu.play"), "ja menu.play");
            AssertUtf8Equal("「\"こんにちは、世界！\"」", LocalizationSystem.GetUtf8(in loc, "menu.quote"), "ja RFC 4180 quotes");
            AssertUtf8Equal("一行目\n二行目", LocalizationSystem.GetUtf8(in loc, "menu.multiline"), "ja multiline");
            AssertUtf8Equal("Only English", LocalizationSystem.GetUtf8(in loc, "menu.only_en"), "Empty ja cell falls back to en");

            // Simplified Chinese verification
            Assert.True(LocalizationSystem.SetLocale(ref loc, "zh-CN"), "Switched to zh-CN");
            AssertUtf8Equal("开始游戏", LocalizationSystem.GetUtf8(in loc, "menu.play"), "zh-CN menu.play");
            AssertUtf8Equal("说“你好，世界！”", LocalizationSystem.GetUtf8(in loc, "menu.quote"), "zh-CN quotes");
            AssertUtf8Equal("第一行\n第二行", LocalizationSystem.GetUtf8(in loc, "menu.multiline"), "zh-CN multiline");

            // Turkish & German verification
            Assert.True(LocalizationSystem.SetLocale(ref loc, "tr"), "Switched to tr");
            AssertUtf8Equal("Satır 1\nSatır 2", LocalizationSystem.GetUtf8(in loc, "menu.multiline"), "tr Unicode + multiline");
            Assert.True(LocalizationSystem.SetLocale(ref loc, "de"), "Switched to de");
            AssertUtf8Equal("Spielen", LocalizationSystem.GetUtf8(in loc, "menu.play"), "de menu.play");

            // Optional \n escape decoding + PreserveCrLf option
            LocCsvOptions escOpts = new LocCsvOptions
            {
                DecodeEscapeSequences = 1,
                PreserveCrLf = 1,
            };
            byte[] escCsv = Encoding.UTF8.GetBytes("key,en\nesc.line,\"First\\nSecond\\tTab\\\\Slash\"\ncrlf.line,\"A\r\nB\"\n");
            LocLoadResult escRes = LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, escCsv, in escOpts);
            Assert.True(escRes.IsSuccess, "Escape-decoded CSV succeeded");
            LocalizationSystem.SetLocale(ref loc, "en");
            AssertUtf8Equal("First\nSecond\tTab\\Slash", LocalizationSystem.GetUtf8(in loc, "esc.line"), "\\n, \\t, \\\\ decoded cleanly");
            AssertUtf8Equal("A\r\nB", LocalizationSystem.GetUtf8(in loc, "crlf.line"), "PreserveCrLf keeps verbatim CRLF");

            // Syntax error (unterminated quote) must fail cleanly without mutating existing table or leaking memory
            int keysBeforeErr = loc.KeyCount;
            uint verBeforeErr = loc.LocaleVersion;
            byte[] badCsv = Encoding.UTF8.GetBytes("key,en\nvalid.key,ShouldNotCommit\nbroken.key,\"unterminated quote\n");
            LocLoadResult badRes = LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, badCsv);
            Assert.True(!badRes.IsSuccess, "Unterminated quoted field rejected");
            Assert.Equal(3, badRes.ErrorLine, "Error line number accurately reported");
            Assert.Equal(keysBeforeErr, loc.KeyCount, "Failed CSV load did not half-mutate table");
            Assert.Equal(verBeforeErr, loc.LocaleVersion, "Failed CSV load did not bump LocaleVersion");
        }
        finally
        {
            loc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after multi-column RFC 4180 CSV test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after multi-column CSV test");
    }

    private static void TestPerLocaleCsvAndDirectoryMerge()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "ja", fallbackLocale: "en");
        string tempDir = Path.Combine(Path.GetTempPath(), $"bring_loc_test_{Guid.NewGuid():N}");

        try
        {
            // Additive per-locale CSV merging (with header + headerless + duplicate overwrite)
            byte[] jaUi = Encoding.UTF8.GetBytes("key,value,notes\nhud.hp,体力,Health label\nhud.mp,魔力,Mana label\n");
            byte[] jaPatch = Encoding.UTF8.GetBytes("# Patch overrides hud.mp and adds hud.stamina\nhud.mp,MP\nhud.stamina,スタミナ\n");

            LocLoadResult r1 = LocalizationSystem.LoadPerLocaleCsvUtf8(ref loc, "ja", jaUi);
            Assert.True(r1.IsSuccess, "Per-locale CSV #1 loaded");
            Assert.Equal(2, r1.EntriesLoaded, "Loaded 2 ja UI entries");
            Assert.Equal(0, r1.DuplicateKeyCount, "No duplicates on first load");

            LocLoadResult r2 = LocalizationSystem.LoadPerLocaleCsvUtf8(ref loc, "ja", jaPatch);
            Assert.True(r2.IsSuccess, "Per-locale additive patch CSV loaded");
            Assert.Equal(2, r2.EntriesLoaded, "Loaded 2 ja patch entries");
            Assert.Equal(1, r2.DuplicateKeyCount, "Detected 1 overwritten duplicate key");

            AssertUtf8Equal("体力", LocalizationSystem.GetUtf8(in loc, "hud.hp"), "Base key preserved");
            AssertUtf8Equal("MP", LocalizationSystem.GetUtf8(in loc, "hud.mp"), "Patch key overwrote earlier value");
            AssertUtf8Equal("スタミナ", LocalizationSystem.GetUtf8(in loc, "hud.stamina"), "Patch key added");

            // LoadDirectory mixing multi-column + per-locale files
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(
                Path.Combine(tempDir, "01_base.csv"),
                "key,en,ja\ndir.title,Arena,アリーナ\ndir.exit,Exit,\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(
                Path.Combine(tempDir, "02_zh-CN.csv"),
                "key,value\ndir.title,竞技场\ndir.exit,退出\n",
                Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(tempDir, "ui.ja.csv"),
                "key,value\ndir.exit,終了\n",
                Encoding.UTF8);

            LocLoadResult dirRes = LocalizationSystem.LoadDirectory(ref loc, tempDir);
            Assert.True(dirRes.IsSuccess, $"LoadDirectory succeeded ({dirRes.ErrorMessage})");
            Assert.Equal(3, dirRes.FilesLoaded, "Merged 3 CSV files in directory");

            AssertUtf8Equal("アリーナ", LocalizationSystem.GetUtf8(in loc, "dir.title"), "ja dir.title from multi-column CSV");
            AssertUtf8Equal("終了", LocalizationSystem.GetUtf8(in loc, "dir.exit"), "ja dir.exit merged from ui.ja.csv");

            LocalizationSystem.SetLocale(ref loc, "zh-CN");
            AssertUtf8Equal("竞技场", LocalizationSystem.GetUtf8(in loc, "dir.title"), "zh-CN dir.title from 02_zh-CN.csv");
            AssertUtf8Equal("退出", LocalizationSystem.GetUtf8(in loc, "dir.exit"), "zh-CN dir.exit from 02_zh-CN.csv");

            // Clear resets contents and bumps version cleanly
            uint verBeforeClear = loc.LocaleVersion;
            LocalizationSystem.Clear(ref loc);
            Assert.True(loc.IsEmpty && loc.KeyCount == 0 && loc.LocaleCount == 0, "Clear emptied table");
            Assert.True(loc.LocaleVersion > verBeforeClear, "Clear incremented LocaleVersion");
        }
        finally
        {
            loc.Dispose();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after per-locale & directory test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live blocks after per-locale & directory test");
    }

    private static void TestLocaleSwitchingAndRegionalFallback()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "en", fallbackLocale: "en");

        try
        {
            Assert.Equal(1u, loc.LocaleVersion, "Initial LocaleVersion is 1");

            byte[] csv = Encoding.UTF8.GetBytes(
                "key,en,zh,zh-CN,ja\n" +
                "k.all,English All,中文通用,简体中文特定,日本語\n" +
                "k.zh_parent,English Parent,中文父级,,日本語親\n" +
                "k.en_only,English Only,,,\n");

            LocLoadResult res = LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, csv);
            Assert.True(res.IsSuccess, "Fallback test CSV loaded");
            uint verAfterLoad = loc.LocaleVersion;
            Assert.True(verAfterLoad > 1u, "CSV load incremented LocaleVersion");

            // Setting the already-active locale does NOT spuriously increment LocaleVersion
            LocalizationSystem.SetLocale(ref loc, "en");
            Assert.Equal(verAfterLoad, loc.LocaleVersion, "Setting identical active locale does not bump LocaleVersion");

            // Switch to zh-CN -> chain must be [zh-CN, zh, en]
            Assert.True(LocalizationSystem.SetLocale(ref loc, "zh_cn"), "Normalized zh_cn matches zh-CN");
            Assert.Equal("zh-CN", loc.ActiveLocale.ToString(), "LocaleCode normalized zh_cn -> zh-CN");
            Assert.True(loc.LocaleVersion == verAfterLoad + 1u, "Locale switch incremented LocaleVersion");

            Span<LocaleCode> chain = stackalloc LocaleCode[8];
            int chainLen = LocalizationSystem.GetFallbackChain(in loc, chain);
            Assert.Equal(3, chainLen, "Fallback chain for zh-CN has 3 entries");
            Assert.Equal("zh-CN", chain[0].ToString(), "Chain[0] == zh-CN");
            Assert.Equal("zh", chain[1].ToString(), "Chain[1] == zh");
            Assert.Equal("en", chain[2].ToString(), "Chain[2] == en");

            AssertUtf8Equal("简体中文特定", LocalizationSystem.GetUtf8(in loc, "k.all"), "zh-CN exact hit");
            AssertUtf8Equal("中文父级", LocalizationSystem.GetUtf8(in loc, "k.zh_parent"), "zh-CN falls back to zh regional parent");
            AssertUtf8Equal("English Only", LocalizationSystem.GetUtf8(in loc, "k.en_only"), "zh-CN -> zh -> en fallback");

            // Deep BCP-47 subtag zh-Hans-CN -> zh-Hans -> zh -> en
            Assert.True(LocalizationSystem.SetLocale(ref loc, "zh-hans-cn"), "zh-Hans-CN resolves via zh parent");
            Assert.Equal("zh-Hans-CN", loc.ActiveLocale.ToString(), "Canonical BCP-47 script casing zh-Hans-CN");
            AssertUtf8Equal("中文通用", LocalizationSystem.GetUtf8(in loc, "k.all"), "zh-Hans-CN falls back cleanly to zh");
            AssertUtf8Equal("English Only", LocalizationSystem.GetUtf8(in loc, "k.en_only"), "zh-Hans-CN falls back cleanly to en");

            // Unloaded locale fr-FR returns false from SetLocale but falls back to FallbackLocale (ja after switch)
            Assert.True(LocalizationSystem.SetFallbackLocale(ref loc, "ja"), "SetFallbackLocale to ja succeeded");
            Assert.True(!LocalizationSystem.SetLocale(ref loc, "fr-FR"), "Unloaded locale fr-FR returns false");
            AssertUtf8Equal("日本語", LocalizationSystem.GetUtf8(in loc, "k.all"), "Unloaded fr-FR falls back to configured FallbackLocale (ja)");

            // Exact locale lookup ignores fallback chain
            LocaleCode zhCn = LocaleCode.From("zh-CN");
            Assert.True(LocalizationSystem.TryGetUtf8ForLocale(in loc, in zhCn, StringId.Hash("k.all"), out ReadOnlySpan<byte> exactHit), "Exact zh-CN lookup hits k.all");
            AssertUtf8Equal("简体中文特定", exactHit, "Exact zh-CN value matches");
            Assert.True(!LocalizationSystem.TryGetUtf8ForLocale(in loc, in zhCn, StringId.Hash("k.en_only"), out _), "Exact zh-CN lookup does not fall back to en");
        }
        finally
        {
            loc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after locale switching test");
    }

    private static void TestResolveTextUtf8AndMissingPolicies()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "ja", fallbackLocale: "en", missingKeyPolicy: LocMissingKeyPolicy.Empty);

        try
        {
            byte[] csv = Encoding.UTF8.GetBytes("key,en,ja\nbtn.start,Start Game,ゲーム開始\nbtn.only_en,Settings,\n");
            Assert.True(LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, csv).IsSuccess, "Loaded @loc test CSV");

            // Literal text passes through unchanged
            Assert.True(!LocalizationSystem.IsLocRef("Plain Text"u8, out _), "Plain text is not a @loc: ref");
            Assert.True(LocalizationSystem.ResolveTextUtf8(in loc, "Plain Text"u8, out ReadOnlySpan<byte> lit), "Literal ResolveTextUtf8 returns true");
            AssertUtf8Equal("Plain Text", lit, "Literal text returned unchanged");

            // Escaped/non-matching prefix passes through unchanged
            Assert.True(LocalizationSystem.ResolveTextUtf8(in loc, "@@loc:btn.start"u8, out ReadOnlySpan<byte> nonRef), "Double-@ is literal");
            AssertUtf8Equal("@@loc:btn.start", nonRef, "Double-@ returned unchanged");

            // @loc: reference resolves active locale and fallback locale
            Assert.True(LocalizationSystem.IsLocRef("@loc:btn.start"u8, out ReadOnlySpan<byte> keySlice), "IsLocRef extracts key slice");
            AssertUtf8Equal("btn.start", keySlice, "Extracted key slice matches");
            Assert.True(LocalizationSystem.ResolveTextUtf8(in loc, "@loc:btn.start"u8, out ReadOnlySpan<byte> jaStart), "@loc:btn.start resolves in ja");
            AssertUtf8Equal("ゲーム開始", jaStart, "@loc:btn.start returns Japanese text");
            Assert.True(LocalizationSystem.ResolveTextUtf8(in loc, "@loc:btn.only_en"u8, out ReadOnlySpan<byte> fbStart), "@loc:btn.only_en resolves via fallback");
            AssertUtf8Equal("Settings", fbStart, "@loc:btn.only_en returns English fallback");

            // Missing key policy: Empty (default)
            Assert.True(!LocalizationSystem.ResolveTextUtf8(in loc, "@loc:btn.unknown"u8, out ReadOnlySpan<byte> missEmpty), "Missing @loc returns false");
            Assert.True(missEmpty.IsEmpty, "Empty policy returns empty span");
            Assert.True(!LocalizationSystem.ResolveTextUtf8(in loc, "@loc:"u8, out ReadOnlySpan<byte> emptyKey), "Empty @loc: key returns false");
            Assert.True(emptyKey.IsEmpty, "Empty @loc: key returns empty span");

            // Missing key policy: KeyName
            LocalizationSystem.SetMissingKeyPolicy(ref loc, LocMissingKeyPolicy.KeyName);
            Assert.True(!LocalizationSystem.ResolveTextUtf8(in loc, "@loc:ui.missing_label"u8, out ReadOnlySpan<byte> missKey), "Missing @loc returns false under KeyName");
            AssertUtf8Equal("ui.missing_label", missKey, "KeyName policy returns exact key name");

            // Registered key missing in active+fallback locales returns stored key text via GetUtf8 under KeyName policy
            LocalizationSystem.SetEntry(ref loc, "de", "de.only_key", "Nur Deutsch");
            AssertUtf8Equal("de.only_key", LocalizationSystem.GetUtf8(in loc, StringId.Hash("de.only_key")), "GetUtf8 returns registered key name under KeyName policy");

            // Missing key policy: MissingIndicator
            LocalizationSystem.SetMissingKeyPolicy(ref loc, LocMissingKeyPolicy.MissingIndicator);
            Assert.True(!LocalizationSystem.ResolveTextUtf8(in loc, "@loc:ui.missing_label"u8, out ReadOnlySpan<byte> missInd), "Missing @loc returns false under MissingIndicator");
            AssertUtf8Equal("[MISSING]", missInd, "MissingIndicator policy returns [MISSING]");
            AssertUtf8Equal("[MISSING]", LocalizationSystem.GetUtf8(in loc, StringId.Hash("does.not.exist")), "GetUtf8 honors MissingIndicator policy");
            AssertUtf8Equal("CustomFallback", LocalizationSystem.GetUtf8(in loc, StringId.Hash("does.not.exist"), "CustomFallback"u8), "Explicit fallback overrides MissingKeyPolicy");
        }
        finally
        {
            loc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after ResolveTextUtf8 test");
    }

    private static void TestFormatUtf8AndTruncation()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "en", fallbackLocale: "en");

        try
        {
            byte[] csv = Encoding.UTF8.GetBytes(
                "key,en,ja,zh-CN\n" +
                "item.sword,Iron Sword,鉄の剣,铁剑\n" +
                "combat.hit,\"{0} hit {1} with {2} for {3:F1} dmg!\",\"{0}は{2}で{1}に{3:F1}ダメージ！\",\"{0}用{2}对{1}造成{3:F1}点伤害！\"\n" +
                "combat.named,\"Hero={hero}, HP={hp:D4}, Crit={crit}, Rate={rate:F2}, Raw={raw}, {{braces}}\",,,\n" +
                "combat.edge,\"{99} {missing} {{ok}} {unclosed\",,,\n" +
                "cjk.long,\"日本語と简体中文のテスト文字列です。\",,,\n");

            Assert.True(LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, csv).IsSuccess, "Loaded formatting CSV");

            Span<byte> dst = stackalloc byte[256];
            ReadOnlySpan<LocArg> posArgs = stackalloc LocArg[]
            {
                LocArg.FromChars("Akira"),
                LocArg.FromUtf8("Slime"u8),
                LocArg.FromLocKey(StringId.Hash("item.sword")),
                LocArg.FromFloat(42.5f),
            };

            // English positional + nested LocKey
            Assert.True(LocalizationSystem.FormatUtf8(in loc, "combat.hit", dst, posArgs, out int written), "EN FormatUtf8 fit");
            AssertUtf8Equal("Akira hit Slime with Iron Sword for 42.5 dmg!", dst.Slice(0, written), "EN positional + nested LocKey format");

            // Japanese reordered positional args + nested LocKey switches automatically!
            LocalizationSystem.SetLocale(ref loc, "ja");
            Assert.True(LocalizationSystem.FormatUtf8(in loc, "combat.hit", dst, posArgs, out written), "JA FormatUtf8 fit");
            AssertUtf8Equal("Akiraは鉄の剣でSlimeに42.5ダメージ！", dst.Slice(0, written), "JA reordered positional + nested LocKey");

            // Simplified Chinese reordered positional args + nested LocKey
            LocalizationSystem.SetLocale(ref loc, "zh-CN");
            Assert.True(LocalizationSystem.FormatUtf8(in loc, "combat.hit", dst, posArgs, out written), "zh-CN FormatUtf8 fit");
            AssertUtf8Equal("Akira用铁剑对Slime造成42.5点伤害！", dst.Slice(0, written), "zh-CN reordered positional + nested LocKey");

            // Named args + Utf8Ptr + Bool + Int64 + Double + escaped braces
            LocalizationSystem.SetLocale(ref loc, "en");
            byte[] rawBytes = Encoding.UTF8.GetBytes("RAW_PTR");
            fixed (byte* rawPtr = rawBytes)
            {
                ReadOnlySpan<LocArg> namedArgs = stackalloc LocArg[]
                {
                    LocArg.FromChars("hero", "Kaito"),
                    LocArg.FromInt("hp", 75),
                    LocArg.FromBool("crit", true),
                    LocArg.FromDouble("rate", 1.256),
                    LocArg.FromUtf8Ptr("raw", rawPtr, rawBytes.Length),
                };

                Assert.True(LocalizationSystem.FormatUtf8(in loc, "combat.named", dst, namedArgs, out written), "Named FormatUtf8 fit");
                AssertUtf8Equal("Hero=Kaito, HP=0075, Crit=true, Rate=1.26, Raw=RAW_PTR, {braces}", dst.Slice(0, written), "Named args + specifiers + Utf8Ptr + escaped braces");
            }

            // Unknown placeholders & unclosed braces handled gracefully without throwing
            Assert.True(LocalizationSystem.FormatUtf8(in loc, "combat.edge", dst, ReadOnlySpan<LocArg>.Empty, out written), "Edge template formatted safely");
            AssertUtf8Equal("{99} {missing} {ok} {unclosed", dst.Slice(0, written), "Unknown placeholders & unclosed brace emitted literally");

            // Exhaustive UTF-8 codepoint-boundary truncation safety test across EVERY buffer size 0..fullLen+2!
            ReadOnlySpan<byte> fullCjk = LocalizationSystem.GetUtf8(in loc, "cjk.long");
            Span<byte> truncBuf = stackalloc byte[128];
            for (int cap = 0; cap <= fullCjk.Length + 2; cap++)
            {
                bool fit = LocalizationSystem.FormatUtf8(in loc, "cjk.long", truncBuf.Slice(0, cap), ReadOnlySpan<LocArg>.Empty, out int truncLen);
                Assert.True(truncLen <= cap, $"Truncated length {truncLen} <= cap {cap}");
                Assert.True(Utf8.IsValid(truncBuf.Slice(0, truncLen)), $"Truncated CJK UTF-8 is strictly valid at cap={cap}");
                if (cap >= fullCjk.Length)
                {
                    Assert.True(fit, $"Full fit at cap={cap}");
                    Assert.Equal(fullCjk.Length, truncLen, $"Exact full length at cap={cap}");
                }
                else
                {
                    Assert.True(!fit, $"Truncated returns false at cap={cap}");
                }
            }
        }
        finally
        {
            loc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after FormatUtf8 test");
    }

    private static void TestBpackRawBlobRoundTrip()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 256 * 1024, 1 * 1024 * 1024, 64 * 1024);
        var bundles = BundleManager.Create(ref alloc.Persistent, 8);
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "ja", fallbackLocale: "en");

        string tempRoot = Path.Combine(Path.GetTempPath(), $"bring_loc_bpack_{Guid.NewGuid():N}");
        string rawDir = Path.Combine(tempRoot, "raw");
        string bpackPath = Path.Combine(tempRoot, "loc.bpack");

        try
        {
            Directory.CreateDirectory(Path.Combine(rawDir, "loc"));
            File.WriteAllText(
                Path.Combine(rawDir, "loc", "strings.csv"),
                "key,en,ja,zh-CN\nbpack.hello,Hello from bpack,bpackからこんにちは,来自bpack的你好\n",
                Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(rawDir, "loc", "extra_ja.csv"),
                "key,value\nbpack.extra,追加テキスト\n",
                Encoding.UTF8);

            AssetPackBuildSummary summary = AssetPackBuilder.BuildPackFromDirectory(rawDir, bpackPath, PackCompressionMode.Brotli);
            Assert.Equal(2, summary.RawBlobCount, "Packed 2 CSV files as RawBlob entries in .bpack");

            // Load via BundleManager + BundleId
            BundleId locBundle = BundleSystem.RegisterPack(ref bundles, "loc_pack", 512 * 1024, bpackPath);
            LocLoadResult r1 = LocalizationSystem.LoadMultiColumnCsvFromBundle(
                ref loc, in bundles, locBundle, StringId.Hash("loc/strings.csv"), ref alloc.Scratch);
            Assert.True(r1.IsSuccess, $"LoadMultiColumnCsvFromBundle succeeded ({r1.ErrorMessage})");
            Assert.Equal((nuint)0, alloc.Scratch.Offset, "ScratchArena rolled back cleanly after .bpack load");

            // Load per-locale CSV from in-memory .bpack bytes
            byte[] bpackBytes = File.ReadAllBytes(bpackPath);
            LocLoadResult r2 = LocalizationSystem.LoadPerLocaleCsvFromBpackMemory(
                ref loc, "ja", bpackBytes, StringId.Hash("loc/extra_ja.csv"), ref alloc.Scratch);
            Assert.True(r2.IsSuccess, $"LoadPerLocaleCsvFromBpackMemory succeeded ({r2.ErrorMessage})");
            Assert.Equal((nuint)0, alloc.Scratch.Offset, "ScratchArena rolled back cleanly after memory .bpack load");

            AssertUtf8Equal("bpackからこんにちは", LocalizationSystem.GetUtf8(in loc, "bpack.hello"), "ja string loaded from .bpack RawBlob");
            AssertUtf8Equal("追加テキスト", LocalizationSystem.GetUtf8(in loc, "bpack.extra"), "ja per-locale string loaded from .bpack RawBlob");

            LocalizationSystem.SetLocale(ref loc, "zh-CN");
            AssertUtf8Equal("来自bpack的你好", LocalizationSystem.GetUtf8(in loc, "bpack.hello"), "zh-CN string loaded from .bpack RawBlob");

            // Missing RawBlob entry fails cleanly without crashing
            LocLoadResult miss = LocalizationSystem.LoadMultiColumnCsvFromBpack(ref loc, bpackPath, StringId.Hash("loc/missing.csv"), ref alloc.Scratch);
            Assert.True(!miss.IsSuccess, "Missing .bpack RawBlob entry returns failure cleanly");
        }
        finally
        {
            loc.Dispose();
            alloc.Dispose();
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after .bpack RawBlob test");
    }

    private static void TestPrewarmLocaleGlyphsAndLogging()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 256 * 1024, 1 * 1024 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        var assets = AssetRegistry.Create(ref alloc.Persistent, 64, 64, 64, 16, 16, 64);
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "tr", fallbackLocale: "en");

        string logDir = Path.Combine(Path.GetTempPath(), $"bring_loc_log_{Guid.NewGuid():N}");
        LogState* log = alloc.Persistent.Alloc<LogState>(1, 64);
        LogSystem.Start(log, ref alloc.Persistent, appName: "LocTest", directoryOverride: logDir, minLevel: LogLevel.Info);

        try
        {
            byte[] csv = Encoding.UTF8.GetBytes(
                "key,en,tr,ja\n" +
                "greet,Hello Champion,Merhaba Şampiyon ğüşıöç,こんにちは世界\n" +
                "greet,Hello Champion 2,Merhaba Şampiyon ğüşıöç,こんにちは世界\n" +
                "only_en,Fallback Text,,\n");

            LocLoadResult loadRes = LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, csv, log: log, sourceName: "prewarm.csv");
            Assert.True(loadRes.IsSuccess, "Loaded prewarm CSV with LogSystem");
            Assert.True(loadRes.DuplicateKeyCount > 0, "Duplicate key counted for selective warning log");

            BundleId bId = BundleId.Create(1, 1);
            FontHandle fh = SdfFontLoader.BakeSdfFromSystemOrFile(
                null,
                ref bundleArena,
                ref assets,
                bId,
                StringId.Hash("loc_prewarm_font"),
                pixelSize: 36f,
                atlasSize: 1024,
                sdfPadding: 6,
                maxUnicodeGlyphs: 256,
                prebakeRanges: default,
                log: log);

            FontAssetData* font = AssetSystem.TryGetFont(in assets, fh);
            Assert.True(font != null, "Font baked successfully");

            int warmed = LocalizationSystem.PrewarmLocaleGlyphs(in loc, ref *font, ref assets, log: log);
            Assert.True(warmed > 0, "PrewarmLocaleGlyphs resolved glyphs for active locale + fallback chain");

            // Also test specific locale overload
            int warmedJa = LocalizationSystem.PrewarmLocaleGlyphs(in loc, "ja", ref *font, ref assets, log: log);
            Assert.True(warmedJa >= 0, "Specific-locale PrewarmLocaleGlyphs completed cleanly");

            // Exercise missing-locale warning log path
            LocalizationSystem.SetLocale(ref loc, "pt-BR", log: log);

            // AuditAllLocales with logger
            Span<LocCoverageReport> reports = stackalloc LocCoverageReport[8];
            int totalMissing = LocalizationSystem.AuditAllLocales(in loc, reports, out int reportCount, log: log);
            Assert.Equal(3, reportCount, "Audited 3 locales");
            Assert.Equal(2, totalMissing, "tr and ja each missing only_en (2 total missing)");

            AssetSystem.UnloadByBundle(ref assets, bId);

            LogSystem.Flush(log);
            string logPath = LogSystem.GetFilePath(log);
            LogSystem.Stop(log);

            string logContent = File.ReadAllText(logPath);
            Assert.True(logContent.Contains("prewarm.csv"), "Log recorded CSV load summary");
            Assert.True(logContent.Contains("duplicate key"), "Log recorded selective duplicate-key warning");
            Assert.True(logContent.Contains("pt-BR"), "Log recorded missing-locale fallback warning");
            Assert.True(logContent.Contains("prewarmed glyphs"), "Log recorded glyph prewarm summary");
        }
        finally
        {
            if (log->Active != 0)
            {
                LogSystem.Stop(log);
            }

            loc.Dispose();
            bundleArena.Dispose();
            alloc.Dispose();
            if (Directory.Exists(logDir))
            {
                Directory.Delete(logDir, recursive: true);
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after PrewarmLocaleGlyphs & Logging test");
    }

    private static void TestMissingKeyCoverageAudit()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "zh-CN", fallbackLocale: "en");

        try
        {
            byte[] csv = Encoding.UTF8.GetBytes(
                "key,en,zh,zh-CN,ja\n" +
                "k1,One,一,一,一\n" +
                "k2,Two,二,,二\n" +
                "k3,Three,,,三\n" +
                "k4,,,,四だけ\n");

            Assert.True(LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, csv).IsSuccess, "Loaded audit CSV");

            Span<LocMissingKeyEntry> missing = stackalloc LocMissingKeyEntry[16];
            LocCoverageReport zhCnRep = LocalizationSystem.AuditLocaleCoverage(in loc, "zh-CN", missing, out int written);

            Assert.Equal(4, zhCnRep.TotalKeys, "TotalKeys == 4");
            Assert.Equal(1, zhCnRep.TranslatedKeys, "zh-CN has 1 direct translation (k1)");
            Assert.Equal(3, zhCnRep.MissingKeys, "zh-CN missing 3 keys (k2, k3, k4)");
            Assert.Equal(2, zhCnRep.FallbackCoveredKeys, "k2 (via zh) and k3 (via en) are fallback-covered");
            Assert.Equal(1, zhCnRep.UncoveredKeys, "k4 is uncovered (only in ja)");
            Assert.Near(0.25f, zhCnRep.CoverageRatio, 1e-4f, "CoverageRatio == 0.25");
            Assert.Equal(3, written, "3 missing key entries written");

            AssertUtf8Equal("k2", LocalizationSystem.GetKeyNameUtf8(in loc, in missing[0]), "Missing[0] is k2");
            Assert.Equal((byte)1, missing[0].CoveredByFallback, "k2 covered by fallback (zh)");
            AssertUtf8Equal("k3", LocalizationSystem.GetKeyNameUtf8(in loc, in missing[1]), "Missing[1] is k3");
            Assert.Equal((byte)1, missing[1].CoveredByFallback, "k3 covered by fallback (en)");
            AssertUtf8Equal("k4", LocalizationSystem.GetKeyNameUtf8(in loc, in missing[2]), "Missing[2] is k4");
            Assert.Equal((byte)0, missing[2].CoveredByFallback, "k4 NOT covered by fallback");

            LocCoverageReport jaRep = LocalizationSystem.AuditLocaleCoverage(in loc, "ja", missing, out int jaMissing);
            Assert.Equal(4, jaRep.TranslatedKeys, "ja has 100% coverage (4/4)");
            Assert.Equal(0, jaRep.MissingKeys, "ja has 0 missing keys");
            Assert.Equal(0, jaMissing, "ja wrote 0 missing entries");
            Assert.Near(1f, jaRep.CoverageRatio, 1e-4f, "ja CoverageRatio == 1.0");
        }
        finally
        {
            loc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after missing-key coverage audit test");
    }

    private static void TestFormatSpecifiersAndEdgeValues()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "en", fallbackLocale: "en", missingKeyPolicy: LocMissingKeyPolicy.KeyName);

        try
        {
            byte[] csv = Encoding.UTF8.GetBytes(
                "key,en\n" +
                "int.mismatch,\"{0:F2}|{0:E2}|{0:G3}|{0:D4}|{0:X}\"\n" +
                "uint.mismatch,\"{0:F2}|{0:E2}|{0:G3}|{0:G}\"\n" +
                "flt.mismatch,\"{0:D4}|{0:X}|{0:N2}|{0:F1}\"\n" +
                "extremes,\"{0}|{1}|{2}|{3}|{4}|{5:F2}\"\n" +
                "self.ref,\"Loop={0}\"\n" +
                "triple.brace,\"{{{0}}}\"\n");

            Assert.True(LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, csv).IsSuccess, "Loaded specifier edge CSV");
            Span<byte> dst = stackalloc byte[256];

            // Int64 with float/precision-G specifiers must NEVER throw FormatException or NotSupportedException
            ReadOnlySpan<LocArg> intArgs = stackalloc LocArg[] { LocArg.FromInt(-42) };
            Assert.True(LocalizationSystem.FormatUtf8(in loc, "int.mismatch", dst, intArgs, out int len), "Int64 mismatched specs formatted cleanly");
            AssertUtf8Equal("-42|-42|-42|-0042|FFFFFFFFFFFFFFD6", dst.Slice(0, len), "Int64 unsupported specs fell back to default while valid D4/X succeeded");

            // UInt64 with float/precision-G specifiers
            ReadOnlySpan<LocArg> uintArgs = stackalloc LocArg[] { LocArg.FromUInt(ulong.MaxValue) };
            Assert.True(LocalizationSystem.FormatUtf8(in loc, "uint.mismatch", dst, uintArgs, out len), "UInt64 mismatched specs formatted cleanly");
            AssertUtf8Equal("18446744073709551615|18446744073709551615|18446744073709551615|18446744073709551615", dst.Slice(0, len), "UInt64 unsupported specs fell back cleanly");

            // Float/Double with D4/X fall back to arg.Precision (or default) without throwing; N2 and F1 succeed
            ReadOnlySpan<LocArg> fltArgs = stackalloc LocArg[] { LocArg.FromFloat(1234.56f, decimals: 2) };
            Assert.True(LocalizationSystem.FormatUtf8(in loc, "flt.mismatch", dst, fltArgs, out len), "Float mismatched specs formatted cleanly");
            AssertUtf8Equal("1234.56|1234.56|1,234.56|1234.6", dst.Slice(0, len), "Float unsupported D4/X fell back to arg.Precision while N2/F1 succeeded");

            ReadOnlySpan<LocArg> dblArgs = stackalloc LocArg[] { LocArg.FromDouble(-9876.543) };
            Assert.True(LocalizationSystem.FormatUtf8(in loc, "flt.mismatch", dst, dblArgs, out len), "Double mismatched specs formatted cleanly");
            AssertUtf8Equal("-9876.543|-9876.543|-9,876.54|-9876.5", dst.Slice(0, len), "Double unsupported D4/X fell back to default while N2/F1 succeeded");

            // Extreme values: long.MinValue, ulong.MaxValue, NaN, +Inf, -Inf, double.MaxValue with F2 (>64B tempBuf fallback!)
            ReadOnlySpan<LocArg> extremeArgs = stackalloc LocArg[]
            {
                LocArg.FromInt(long.MinValue),
                LocArg.FromUInt(ulong.MaxValue),
                LocArg.FromFloat(float.NaN),
                LocArg.FromFloat(float.PositiveInfinity),
                LocArg.FromFloat(float.NegativeInfinity),
                LocArg.FromDouble(double.MaxValue),
            };
            Assert.True(LocalizationSystem.FormatUtf8(in loc, "extremes", dst, extremeArgs, out len), "Extreme numeric values formatted cleanly");
            string extremeStr = Encoding.UTF8.GetString(dst.Slice(0, len));
            Assert.True(extremeStr.Contains("-9223372036854775808|18446744073709551615|NaN|Infinity|-Infinity|"), $"Extreme values exact prefix (got '{extremeStr}')");
            Assert.True(extremeStr.Contains("E+308"), $"double.MaxValue with F2 fell back cleanly to scientific default (got '{extremeStr}')");

            // Self-referential LocArg.FromLocKey must NOT recurse infinitely
            StringId selfKey = StringId.Hash("self.ref");
            ReadOnlySpan<LocArg> selfArgs = stackalloc LocArg[] { LocArg.FromLocKey(selfKey) };
            Assert.True(LocalizationSystem.FormatUtf8(in loc, selfKey, dst, selfArgs, out len), "Self-referential LocKey completed cleanly");
            AssertUtf8Equal("Loop=Loop={0}", dst.Slice(0, len), "Self-referential LocKey emitted literal template without recursion");

            // Triple braces {{{0}}} -> {42}
            ReadOnlySpan<LocArg> braceArgs = stackalloc LocArg[] { LocArg.FromInt(42) };
            Assert.True(LocalizationSystem.FormatUtf8(in loc, "triple.brace", dst, braceArgs, out len), "Triple braces formatted cleanly");
            AssertUtf8Equal("{42}", dst.Slice(0, len), "Escaped braces around placeholder yield {42}");

            // Missing unregistered UTF-16 key under LocMissingKeyPolicy.KeyName writes key text into dst
            Assert.True(!LocalizationSystem.FormatUtf8(in loc, "unregistered.missing.key", dst, ReadOnlySpan<LocArg>.Empty, out len), "Missing key returns false");
            AssertUtf8Equal("unregistered.missing.key", dst.Slice(0, len), "FormatUtf8(ReadOnlySpan<char>) writes key name under KeyName policy");

            // UTF-8 safe truncation when dst is tiny under KeyName policy
            Span<byte> tinyDst = stackalloc byte[4];
            Assert.True(!LocalizationSystem.FormatUtf8(in loc, "日本語キー", tinyDst, ReadOnlySpan<LocArg>.Empty, out len), "Missing CJK key returns false");
            Assert.True(len == 3 && Utf8.IsValid(tinyDst.Slice(0, len)), "Missing CJK key truncated safely at 3-byte rune boundary");
            AssertUtf8Equal("日", tinyDst.Slice(0, len), "Exact first complete CJK rune written");
        }
        finally
        {
            loc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after FormatSpecifiers test");
    }

    private static void TestTsvDelimitersAndOptions()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "ja", fallbackLocale: "en");

        try
        {
            // Multi-column TSV with quoted fields, escaped quotes, embedded newline, and empty leading column
            LocCsvOptions tsvOpts = new LocCsvOptions { Delimiter = (byte)'\t' };
            byte[] tsvMulti = Encoding.UTF8.GetBytes(
                "notes\tkey\ten\tja\n" +
                "\t\"tsv.quoted\"\t\"Hello\t\"\"World\"\"\"\t\"一行目\n二行目\"\n" +
                "note\ttsv.plain\tPlain\tプレーン\n");

            LocLoadResult rMulti = LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, tsvMulti, in tsvOpts);
            Assert.True(rMulti.IsSuccess, $"TSV multi-column load succeeded ({rMulti.ErrorMessage})");
            AssertUtf8Equal("一行目\n二行目", LocalizationSystem.GetUtf8(in loc, "tsv.quoted"), "TSV quoted multiline ja loaded");
            AssertUtf8Equal("プレーン", LocalizationSystem.GetUtf8(in loc, "tsv.plain"), "TSV plain ja loaded");
            LocalizationSystem.SetLocale(ref loc, "en");
            AssertUtf8Equal("Hello\t\"World\"", LocalizationSystem.GetUtf8(in loc, "tsv.quoted"), "TSV quoted embedded tab & escaped quotes preserved");

            // Per-locale TSV with quoted fields
            byte[] tsvPerLoc = Encoding.UTF8.GetBytes("\"key\"\t\"value\"\n\"tsv.per\"\t\"Per\tLocale\"\n");
            LocLoadResult rPer = LocalizationSystem.LoadPerLocaleCsvUtf8(ref loc, "ja", tsvPerLoc, in tsvOpts);
            Assert.True(rPer.IsSuccess, $"TSV per-locale load succeeded ({rPer.ErrorMessage})");
            LocalizationSystem.SetLocale(ref loc, "ja");
            AssertUtf8Equal("Per\tLocale", LocalizationSystem.GetUtf8(in loc, "tsv.per"), "TSV per-locale quoted tab value loaded");

            // Invalid delimiters rejected cleanly at line 1
            byte[] badDelims = new byte[] { (byte)'"', (byte)'\r', (byte)'\n' };
            for (int i = 0; i < badDelims.Length; i++)
            {
                LocCsvOptions badOpt = new LocCsvOptions { Delimiter = badDelims[i] };
                LocLoadResult badRes = LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, "key,en\na,b\n"u8, in badOpt);
                Assert.True(!badRes.IsSuccess && badRes.ErrorLine == 1, $"Invalid delimiter 0x{badDelims[i]:X2} rejected at line 1");
            }

            // Unexpected trailing character after closing quote rejected cleanly
            LocLoadResult trailErr = LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, "key,en\n\"abc\"def,val\n"u8);
            Assert.True(!trailErr.IsSuccess && trailErr.ErrorLine == 2, "Trailing character after closing quote rejected at line 2");

            // AllowEmptyValues = 1 stores explicit empty string and blocks fallback to 'en'
            LocCsvOptions allowEmptyOpts = new LocCsvOptions { AllowEmptyValues = 1 };
            byte[] emptyValCsv = Encoding.UTF8.GetBytes("key,en,ja\nempty.override,English Fallback,\n");
            Assert.True(LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, emptyValCsv, in allowEmptyOpts).IsSuccess, "AllowEmptyValues CSV loaded");
            Assert.True(LocalizationSystem.TryGetUtf8(in loc, "empty.override", out ReadOnlySpan<byte> jaEmpty) && jaEmpty.IsEmpty, "AllowEmptyValues=1 stores empty ja value and blocks en fallback");

            // DisableCommentRows = 1 parses unquoted '#' row as data
            LocCsvOptions noCommentOpts = new LocCsvOptions { DisableCommentRows = 1 };
            byte[] hashCsv = Encoding.UTF8.GetBytes("key,en\n#not.a.comment,Kept Value\n");
            Assert.True(LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, hashCsv, in noCommentOpts).IsSuccess, "DisableCommentRows CSV loaded");
            LocalizationSystem.SetLocale(ref loc, "en");
            AssertUtf8Equal("Kept Value", LocalizationSystem.GetUtf8(in loc, "#not.a.comment"), "DisableCommentRows=1 keeps unquoted '#' key");
        }
        finally
        {
            loc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after TSV & CSV options test");
    }

    private static void TestDirectoryLocaleInferenceAndHeaderlessPerLocale()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "en", fallbackLocale: "en");
        string tempDir = Path.Combine(Path.GetTempPath(), $"bring_loc_infer_{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(tempDir);

            // Regression for Finding #3: <2-or-3-letter-prefix>_<locale>.csv and POSIX tags
            File.WriteAllText(Path.Combine(tempDir, "dlc_ja.csv"), "key,value\ndlc.boss,ボス\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(tempDir, "ui_ja.csv"), "key,value\nui.bag,バッグ\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(tempDir, "ui_zh-CN.csv"), "key,value\nui.bag,背包\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(tempDir, "dialogue_zh_CN.csv"), "key,value\ndlg.hi,你好\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(tempDir, "zh_CN.csv"), "key,value\ndlc.boss,首领\n", Encoding.UTF8);

            // Regression for Finding #4: headerless 2-column per-locale CSVs whose row 1 value is a 2-3 letter word ("Ja", "OK")
            File.WriteAllText(Path.Combine(tempDir, "de.csv"), "btn.yes,Ja\nbtn.no,Nein\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(tempDir, "en.csv"), "ui.ok,OK\nbtn.yes,Yes\n", Encoding.UTF8);

            LocLoadResult res = LocalizationSystem.LoadDirectory(ref loc, tempDir);
            Assert.True(res.IsSuccess, $"Directory inference load succeeded ({res.ErrorMessage})");
            Assert.Equal(7, res.FilesLoaded, "Loaded all 7 files");
            Assert.Equal(4, loc.LocaleCount, "Loaded exactly 4 real locales (en, de, ja, zh-CN) with zero bogus locales");

            Assert.True(!LocalizationSystem.HasLocale(in loc, "dlc-JA"), "No bogus dlc-JA locale");
            Assert.True(!LocalizationSystem.HasLocale(in loc, "ui-JA"), "No bogus ui-JA locale");
            Assert.True(!LocalizationSystem.HasLocale(in loc, "ui-ZH-CN"), "No bogus ui-ZH-CN locale");
            Assert.True(!LocalizationSystem.HasLocale(in loc, "ok"), "No bogus ok locale from headerless en.csv");

            LocalizationSystem.SetLocale(ref loc, "ja");
            AssertUtf8Equal("ボス", LocalizationSystem.GetUtf8(in loc, "dlc.boss"), "dlc_ja.csv merged into ja");
            AssertUtf8Equal("バッグ", LocalizationSystem.GetUtf8(in loc, "ui.bag"), "ui_ja.csv merged into ja");

            LocalizationSystem.SetLocale(ref loc, "zh-CN");
            AssertUtf8Equal("背包", LocalizationSystem.GetUtf8(in loc, "ui.bag"), "ui_zh-CN.csv merged into zh-CN");
            AssertUtf8Equal("你好", LocalizationSystem.GetUtf8(in loc, "dlg.hi"), "dialogue_zh_CN.csv merged into zh-CN");
            AssertUtf8Equal("首领", LocalizationSystem.GetUtf8(in loc, "dlc.boss"), "zh_CN.csv merged into zh-CN");

            LocalizationSystem.SetLocale(ref loc, "de");
            AssertUtf8Equal("Ja", LocalizationSystem.GetUtf8(in loc, "btn.yes"), "Headerless de.csv preserved row 1 'btn.yes=Ja'");
            AssertUtf8Equal("Nein", LocalizationSystem.GetUtf8(in loc, "btn.no"), "Headerless de.csv loaded row 2 'btn.no=Nein'");

            LocalizationSystem.SetLocale(ref loc, "en");
            AssertUtf8Equal("OK", LocalizationSystem.GetUtf8(in loc, "ui.ok"), "Headerless en.csv preserved row 1 'ui.ok=OK'");
        }
        finally
        {
            loc.Dispose();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after directory inference test");
    }

    private static void TestLocaleCodeValidationAndUseAfterDispose()
    {
        NativeMemoryTracker.ResetStatsForTest();

        // Regression for Finding #5: malformed LocaleCode rejection & leading separator trimming
        Assert.True(LocaleCode.From("hello world").IsEmpty, "LocaleCode rejects spaces");
        Assert.True(LocaleCode.From("en/us").IsEmpty, "LocaleCode rejects slashes");
        Assert.True(LocaleCode.From("日本語").IsEmpty, "LocaleCode rejects non-ASCII");
        Assert.True(LocaleCode.FromUtf8("Speaker (NPC)"u8).IsEmpty, "LocaleCode.FromUtf8 rejects parentheses/spaces");
        Assert.True(LocaleCode.From("this-locale-tag-is-far-too-long").IsEmpty, "LocaleCode rejects >15-byte tags instead of truncating");
        Assert.Equal("zh-Hans-CN", LocaleCode.From("---zh-Hans-CN---").ToString(), "Leading/trailing separators stripped before length cap");

        // LocalizationSystem.Create falls back to "en" when given whitespace/malformed locale strings
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "   ", fallbackLocale: "bad/locale");
        Assert.Equal("en", loc.ActiveLocale.ToString(), "Whitespace activeLocale defaults to en");
        Assert.Equal("en", loc.FallbackLocale.ToString(), "Invalid fallbackLocale defaults to en");

        // Multi-column CSV ignores unknown prose/punctuated headers cleanly
        byte[] csv = Encoding.UTF8.GetBytes("key,Max Chars,Speaker (NPC),en,ja\nline.1,40,Guard,Halt!,止まれ！\n");
        LocLoadResult res = LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, csv);
        Assert.True(res.IsSuccess, "CSV with prose metadata headers loaded cleanly");
        Assert.Equal(2, loc.LocaleCount, "Only en and ja created; 'Max Chars' and 'Speaker (NPC)' ignored");
        AssertUtf8Equal("Halt!", LocalizationSystem.GetUtf8(in loc, "line.1"), "en entry loaded");

        // Dispose and verify use-after-Dispose safety across ALL APIs
        loc.Dispose();
        Assert.True(!loc.IsValid && loc.IsEmpty, "Disposed table reports invalid/empty");

        Span<byte> buf = stackalloc byte[64];
        Span<LocMissingKeyEntry> miss = stackalloc LocMissingKeyEntry[4];
        var scratch = LinearArena.Create(4096);
        try
        {
            Assert.True(!LocalizationSystem.TryGetUtf8(in loc, "line.1", out _), "TryGetUtf8 safe after Dispose");
            Assert.True(LocalizationSystem.GetUtf8(in loc, "line.1").IsEmpty, "GetUtf8 safe after Dispose");
            Assert.True(LocalizationSystem.ResolveTextUtf8(in loc, "Literal"u8, out ReadOnlySpan<byte> lit) && lit.SequenceEqual("Literal"u8), "ResolveTextUtf8 literal safe after Dispose");
            Assert.True(!LocalizationSystem.ResolveTextUtf8(in loc, "@loc:line.1"u8, out _), "ResolveTextUtf8 @loc safe after Dispose");
            Assert.True(!LocalizationSystem.FormatUtf8(in loc, "line.1", buf, ReadOnlySpan<LocArg>.Empty, out int w) && w == 0, "FormatUtf8 safe after Dispose");
            Assert.True(!LocalizationSystem.SetLocale(ref loc, "ja"), "SetLocale safe after Dispose");
            Assert.True(!LocalizationSystem.SetFallbackLocale(ref loc, "en"), "SetFallbackLocale safe after Dispose");
            LocCoverageReport rep = LocalizationSystem.AuditLocaleCoverage(in loc, "en", miss, out int auditW);
            Assert.Equal(0, rep.TotalKeys, "AuditLocaleCoverage safe after Dispose");
            Assert.Equal(0, auditW, "AuditLocaleCoverage writes 0 entries after Dispose");
            Assert.True(!LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, csv).IsSuccess, "LoadMultiColumnCsvUtf8 rejected after Dispose");
            Assert.True(!LocalizationSystem.LoadMultiColumnCsvFile(ref loc, "nonexistent.csv").IsSuccess, "LoadMultiColumnCsvFile short-circuits after Dispose");
            Assert.True(!LocalizationSystem.LoadMultiColumnCsvFromBpack(ref loc, "nonexistent.bpack", StringId.Hash("a"), ref scratch).IsSuccess, "LoadMultiColumnCsvFromBpack short-circuits after Dispose");
            Assert.Equal((nuint)0, scratch.Offset, "ScratchArena untouched when table is uninitialized");
        }
        finally
        {
            scratch.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after LocaleCode validation & use-after-Dispose test");
    }

    private static void TestZeroGcAndZeroLeaks()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LocalizationTable loc = LocalizationSystem.Create(activeLocale: "zh-CN", fallbackLocale: "en");

        try
        {
            byte[] csv = Encoding.UTF8.GetBytes(
                "key,en,zh,zh-CN,ja\n" +
                "hud.score,Score: {0},分数：{0},得分：{0},スコア：{0}\n" +
                "hud.wave,Wave {wave} / {total},第 {wave}/{total} 波,,ウェーブ {wave}/{total}\n" +
                "item.potion,Potion,药水,红药水,ポーション\n" +
                "hud.pickup,Picked up {0}!,拾取了{0}！,获得了{0}！,{0}を手に入れた！\n" +
                "hud.all,\"{0:F2}|{1:D4}|{2:F2}|{3}|{4}|{5}|{6}\",,,\n");
            Assert.True(LocalizationSystem.LoadMultiColumnCsvUtf8(ref loc, csv).IsSuccess, "Loaded zero-GC test CSV");

            StringId scoreKey = StringId.Hash("hud.score");
            StringId waveKey = StringId.Hash("hud.wave");
            StringId pickupKey = StringId.Hash("hud.pickup");
            StringId potionKey = StringId.Hash("item.potion");
            StringId allArgsKey = StringId.Hash("hud.all");
            StringId waveName = StringId.Hash("wave");
            StringId totalName = StringId.Hash("total");
            LocaleCode zhCn = LocaleCode.From("zh-CN");
            LocaleCode ja = LocaleCode.From("ja");

            // Stress growth of LocNativeHashMap and NativeList (> 64 keys and > 8 locales)
            string[] extraLocales = new[] { "fr", "es", "de", "tr", "ko", "pt-BR", "it", "pl" };
            for (int l = 0; l < extraLocales.Length; l++)
            {
                Assert.True(LocalizationSystem.SetEntry(ref loc, extraLocales[l], "hud.score", $"Score-{extraLocales[l]}: {{0}}"), $"Added locale {extraLocales[l]}");
            }

            for (int k = 0; k < 200; k++)
            {
                Assert.True(LocalizationSystem.SetEntry(ref loc, "en", $"gen.key.{k}", $"Value {k}"), $"Added generated key {k}");
            }

            Assert.True(loc.LocaleCount >= 10, "Locale table grew past initial bucket capacity");
            Assert.True(loc.KeyCount >= 205, "Key table & hash maps grew past initial capacity");
            AssertUtf8Equal("Value 199", LocalizationSystem.GetUtf8(in loc, "gen.key.199"), "Lookup succeeds after hash map growth");

            Span<byte> fmtBuf = stackalloc byte[256];
            Span<LocMissingKeyEntry> auditBuf = stackalloc LocMissingKeyEntry[8];
            Span<LocArg> a1 = stackalloc LocArg[2];
            Span<LocArg> a2 = stackalloc LocArg[1];
            Span<LocArg> aAll = stackalloc LocArg[7];
            byte* rawNameBuf = stackalloc byte[8];
            rawNameBuf[0] = (byte)'P';
            rawNameBuf[1] = (byte)'T';
            rawNameBuf[2] = (byte)'R';

            // Warmup JIT before measuring GC bytes
            _ = LocalizationSystem.TryGetUtf8(in loc, scoreKey, out _);
            _ = LocalizationSystem.GetUtf8(in loc, waveKey);
            _ = LocalizationSystem.ResolveTextUtf8(in loc, "@loc:hud.score"u8, out _);
            _ = LocalizationSystem.ResolveTextUtf8(in loc, "Literal HUD"u8, out _);
            a2[0] = LocArg.FromInt(123);
            _ = LocalizationSystem.FormatUtf8(in loc, scoreKey, fmtBuf, a2, out _);
            aAll[0] = LocArg.FromInt(77);
            aAll[1] = LocArg.FromFloat(1.5f);
            aAll[2] = LocArg.FromDouble(2.75);
            aAll[3] = LocArg.FromBool(true);
            aAll[4] = LocArg.FromUtf8("U8"u8);
            aAll[5] = LocArg.FromChars("CH");
            aAll[6] = LocArg.FromUtf8Ptr(rawNameBuf, 3);
            _ = LocalizationSystem.FormatUtf8(in loc, allArgsKey, fmtBuf, aAll, out _);
            _ = LocalizationSystem.AuditLocaleCoverage(in loc, in zhCn, auditBuf, out _);
            LocalizationSystem.SetLocale(ref loc, in ja);
            LocalizationSystem.SetLocale(ref loc, in zhCn);

            long accum = 0;
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                if (LocalizationSystem.TryGetUtf8(in loc, scoreKey, out ReadOnlySpan<byte> s))
                {
                    accum += s.Length;
                }

                ReadOnlySpan<byte> w = LocalizationSystem.GetUtf8(in loc, waveKey);
                accum += w.Length;

                LocalizationSystem.ResolveTextUtf8(in loc, "@loc:item.potion"u8, out ReadOnlySpan<byte> r1);
                LocalizationSystem.ResolveTextUtf8(in loc, "Static Literal"u8, out ReadOnlySpan<byte> r2);
                accum += r1.Length + r2.Length;

                a1[0] = LocArg.FromInt(waveName, i);
                a1[1] = LocArg.FromInt(totalName, 1000);
                LocalizationSystem.FormatUtf8(in loc, waveKey, fmtBuf, a1, out int w1);
                accum += w1;

                a2[0] = LocArg.FromLocKey(potionKey);
                LocalizationSystem.FormatUtf8(in loc, pickupKey, fmtBuf, a2, out int w2);
                accum += w2;

                aAll[0] = LocArg.FromInt(i);
                aAll[1] = LocArg.FromFloat(i * 0.25f);
                aAll[2] = LocArg.FromDouble(i * 0.5);
                aAll[3] = LocArg.FromBool((i & 1) == 0);
                aAll[4] = LocArg.FromUtf8("U8"u8);
                aAll[5] = LocArg.FromChars("CH");
                aAll[6] = LocArg.FromUtf8Ptr(rawNameBuf, 3);
                LocalizationSystem.FormatUtf8(in loc, allArgsKey, fmtBuf, aAll, out int w3);
                accum += w3;

                if ((i & 63) == 0)
                {
                    LocCoverageReport rep = LocalizationSystem.AuditLocaleCoverage(in loc, in zhCn, auditBuf, out _);
                    accum += rep.TranslatedKeys;
                    if ((i & 64) == 0)
                    {
                        LocalizationSystem.SetLocale(ref loc, in ja);
                    }
                    else
                    {
                        LocalizationSystem.SetLocale(ref loc, in zhCn);
                    }
                }
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(accum > 0, "Accumulated hot-path work");
            Assert.Equal(0L, gcAfter - gcBefore, "Localization hot lookup, @loc resolve, FormatUtf8, audit, and LocaleCode switch allocate 0 GC bytes");
        }
        finally
        {
            loc.Dispose();
            loc.Dispose(); // Double-dispose must be idempotent and safe
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after zero-GC test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after zero-GC test");
    }

    private static void AssertUtf8Equal(string expected, ReadOnlySpan<byte> actualUtf8, string message)
    {
        string actual = Encoding.UTF8.GetString(actualUtf8);
        Assert.Equal(expected, actual, message);
    }
}

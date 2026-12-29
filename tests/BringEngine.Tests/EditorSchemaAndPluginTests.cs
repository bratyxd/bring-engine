using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using BringEditor;
using BringEditor.Core;
using BringEditor.Sdk;
using BringEditor.Workspaces;
using BringEngine.Assets.Data;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Camera;
using Hexa.NET.ImGui;

namespace BringEngine.Tests;

public static unsafe class EditorSchemaAndPluginTests
{
    public static void RunAll()
    {
        Console.WriteLine("\n=== Phase 3 Foundation: .bproj editor_plugins, Tier 1 .bschema.json & Tier 2 Collectible Plugin Host Tests ===");
        Assert.Run("Bproj_EditorPlugins_RoundTripBackwardCompatAndValidation", &TestBprojEditorPluginsRoundTripAndCompat);
        Assert.Run("Tier1_SchemaRegistry_MarkersAssetsDefaultsUndoSaveAndErrorHandling", &TestSchemaRegistryMarkersAssetsAndErrors);
        Assert.Run("Tier2_PluginHost_CsprojBuildShadowCopyIsolationAndCollectibleUnload", &TestPluginHostEndToEnd);
        Assert.Run("Tier2_PluginHost_B2_ContainmentRejectsTraversalAndAbsolutePaths", &TestPluginContainmentSecurity);
        Assert.Run("Tier2_PluginHost_B3_MultiAttributePartialFailureRollbackAndAlcUnload", &TestMultiAttributePartialFailureRollback);
        Assert.Run("Tier2_PluginHost_I2_ShadowCopyCleanupOnDisposeAndHelperNaming", &TestShadowCopyCleanupAndHelperNaming);
        Assert.Run("LevelWorkspace_I7_DropWorldPositionFiniteAndDegenerateGuards", &TestLevelDropWorldPositionGuards);
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"br_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static int AssertUnmanagedSize<T>() where T : unmanaged
    {
        return sizeof(T);
    }

    // =========================================================================
    // 1. .bproj "editor_plugins" Parsing, Serialization & Backward Compatibility
    // =========================================================================

    private static void TestBprojEditorPluginsRoundTripAndCompat()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("bproj_plugins");

        try
        {
            // Verify BringProjectData remains strictly unmanaged
            Assert.True(AssertUnmanagedSize<BringProjectData>() > 0, "BringProjectData remains unmanaged struct");

            // 1. Legacy .bproj without editor_plugins parses cleanly and omits editor_plugins on serialize
            string legacyJson =
                "{\n" +
                "  \"schema_version\": 1,\n" +
                "  \"name\": \"Legacy Game\",\n" +
                "  \"engine_version\": \"0.20.0\",\n" +
                "  \"project_file\": \"src/LegacyGame.csproj\",\n" +
                "  \"startup_scene\": \"assets/scenes/main.blevel.json\",\n" +
                "  \"default_workspace\": \"level\"\n" +
                "}\n";
            Assert.True(
                BringProjectSystem.TryLoadFromBytes(Encoding.UTF8.GetBytes(legacyJson), out BringProjectData legacy, out string legacyErr),
                $"Legacy .bproj without editor_plugins loads ({legacyErr})");
            Assert.Equal(0, legacy.EditorPluginCount, "Legacy .bproj has EditorPluginCount == 0");
            Assert.Equal(0, BringProjectSystem.GetEditorPluginPaths(in legacy).Length, "Legacy .bproj has empty GetEditorPluginPaths");

            string legacyReserialized = Encoding.UTF8.GetString(BringProjectSystem.SerializeToUtf8(in legacy));
            Assert.True(
                !legacyReserialized.Contains("\"editor_plugins\"", StringComparison.Ordinal),
                "Serialized .bproj omits editor_plugins when empty");

            // 2. .bproj with editor_plugins (.csproj + .dll) round-trips via bytes and disk file
            BringProjectData withPlugins = BringProjectData.Default;
            withPlugins.Name = FixedString64.From("Plugin Studio Game");
            withPlugins.ProjectFile = FixedString256.From("src/PluginGame.csproj");
            Assert.True(withPlugins.TryAddEditorPlugin("editor/PluginGame.Editor.csproj"), "Add .csproj plugin");
            Assert.True(withPlugins.TryAddEditorPlugin("  editor/ExtraTools.Editor.dll  "), "Add trimmed .dll plugin");
            Assert.True(!withPlugins.TryAddEditorPlugin("   "), "Blank plugin path rejected by TryAddEditorPlugin");
            Assert.Equal(2, withPlugins.EditorPluginCount, "EditorPluginCount == 2");

            byte[] serialized = BringProjectSystem.SerializeToUtf8(in withPlugins, indented: true);
            string serializedText = Encoding.UTF8.GetString(serialized);
            Assert.True(serializedText.Contains("\"editor_plugins\"", StringComparison.Ordinal), "Serialized .bproj contains editor_plugins");

            string bprojPath = Path.Combine(tempDir, "PluginGame.bproj");
            BringProjectSystem.SaveToFile(bprojPath, in withPlugins, indented: true);
            Assert.True(
                BringProjectSystem.TryLoadFromFile(bprojPath, out BringProjectData reloaded, out string reloadErr),
                $"Reloaded .bproj with editor_plugins ({reloadErr})");
            Assert.Equal(2, reloaded.EditorPluginCount, "Reloaded EditorPluginCount == 2");
            Assert.Equal("editor/PluginGame.Editor.csproj", reloaded.GetEditorPlugin(0).ToString(), "Plugin 0 matches");
            Assert.Equal("editor/ExtraTools.Editor.dll", reloaded.GetEditorPlugin(1).ToString(), "Plugin 1 matches");

            string[] paths = BringProjectSystem.GetEditorPluginPaths(in reloaded);
            Assert.Equal(2, paths.Length, "GetEditorPluginPaths returns 2 entries");
            Assert.Equal("editor/PluginGame.Editor.csproj", paths[0], "GetEditorPluginPaths[0]");
            Assert.Equal("editor/ExtraTools.Editor.dll", paths[1], "GetEditorPluginPaths[1]");

            // 3. Explicit null and empty array tolerated
            string nullPluginsJson = "{\"schema_version\":1,\"name\":\"NullPlugins\",\"editor_plugins\":null}";
            Assert.True(
                BringProjectSystem.TryLoadFromBytes(Encoding.UTF8.GetBytes(nullPluginsJson), out BringProjectData nullProj, out string nullErr),
                $"editor_plugins: null loads ({nullErr})");
            Assert.Equal(0, nullProj.EditorPluginCount, "editor_plugins: null gives count 0");

            string emptyPluginsJson = "{\"schema_version\":1,\"name\":\"EmptyPlugins\",\"editor_plugins\":[]}";
            Assert.True(
                BringProjectSystem.TryLoadFromBytes(Encoding.UTF8.GetBytes(emptyPluginsJson), out BringProjectData emptyProj, out string emptyErr),
                $"editor_plugins: [] loads ({emptyErr})");
            Assert.Equal(0, emptyProj.EditorPluginCount, "editor_plugins: [] gives count 0");

            // 4. Invalid editor_plugins formats fail cleanly
            Assert.True(
                !BringProjectSystem.TryLoadFromBytes("{\"schema_version\":1,\"name\":\"Bad1\",\"editor_plugins\":\"single.dll\"}"u8, out _, out string errNonArr) &&
                !string.IsNullOrEmpty(errNonArr),
                "Non-array editor_plugins rejected");
            Assert.True(
                !BringProjectSystem.TryLoadFromBytes("{\"schema_version\":1,\"name\":\"Bad2\",\"editor_plugins\":[123]}"u8, out _, out string errNumElem) &&
                !string.IsNullOrEmpty(errNumElem),
                "Non-string editor_plugins element rejected");
            Assert.True(
                !BringProjectSystem.TryLoadFromBytes("{\"schema_version\":1,\"name\":\"Bad3\",\"editor_plugins\":[\"   \"]}"u8, out _, out string errBlankElem) &&
                !string.IsNullOrEmpty(errBlankElem),
                "Whitespace editor_plugins element rejected");

            var tooManySb = new StringBuilder();
            tooManySb.Append("{\"schema_version\":1,\"name\":\"TooMany\",\"editor_plugins\":[");
            for (int i = 0; i <= BringProjectData.MaxEditorPlugins; i++)
            {
                if (i > 0)
                {
                    tooManySb.Append(',');
                }

                tooManySb.Append($"\"editor/p{i}.dll\"");
            }

            tooManySb.Append("]}");
            Assert.True(
                !BringProjectSystem.TryLoadFromBytes(Encoding.UTF8.GetBytes(tooManySb.ToString()), out _, out string errTooMany) &&
                !string.IsNullOrEmpty(errTooMany),
                "Exceeding MaxEditorPlugins rejected");

            // 5. TryDetectGameCsproj skips BringEditor.Sdk.csproj
            string sdkOnlyDir = Path.Combine(tempDir, "sdk_skip_test");
            Directory.CreateDirectory(sdkOnlyDir);
            File.WriteAllText(Path.Combine(sdkOnlyDir, "BringEditor.Sdk.csproj"), "<Project />");
            BringProjectData detectProj = BringProjectData.Default;
            Assert.True(
                !BringProjectSystem.TryDetectGameCsproj(sdkOnlyDir, in detectProj, out _),
                "TryDetectGameCsproj ignores BringEditor.Sdk.csproj");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Bproj editor_plugins test leaves 0 native bytes");
    }

    // =========================================================================
    // 2. Tier 1 .bschema.json Schemas, Marker Defaults, Custom JSON Docs & Gizmos
    // =========================================================================

    private static void TestSchemaRegistryMarkersAssetsAndErrors()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("bschema");

        try
        {
            string schemaDir = Path.Combine(tempDir, "assets", "editor");
            Directory.CreateDirectory(schemaDir);

            string markerSchemaJson =
                "{\n" +
                "  // Enemy spawner marker schema\n" +
                "  \"schemaVersion\": 1,\n" +
                "  \"id\": \"enemy_spawner\",\n" +
                "  \"title\": \"Enemy Spawner\",\n" +
                "  \"description\": \"Controls enemy wave spawning.\",\n" +
                "  \"target\": \"marker\",\n" +
                "  \"markerKind\": \"EnemySpawner\",\n" +
                "  \"gizmo\": {\n" +
                "    \"shape\": \"WireSphere\",\n" +
                "    \"color\": \"#FF6622E0\",\n" +
                "    \"radiusProperty\": \"spawnRadius\",\n" +
                "    \"radius\": 3.5\n" +
                "  },\n" +
                "  \"fields\": [\n" +
                "    { \"key\": \"spawnRadius\", \"label\": \"Radius\", \"type\": \"float\", \"default\": 4.25, \"min\": 0.5, \"max\": 25.0, \"step\": 0.25, \"tooltip\": \"Spawn radius\" },\n" +
                "    { \"key\": \"invertedRange\", \"label\": \"Inverted\", \"type\": \"float\", \"default\": 5.0, \"min\": 25.0, \"max\": 2.5 },\n" +
                "    { \"key\": \"waveCount\", \"label\": \"Waves\", \"type\": \"int\", \"default\": 3, \"min\": 1, \"max\": 20 },\n" +
                "    { \"key\": \"elite\", \"label\": \"Elite\", \"type\": \"bool\", \"default\": true },\n" +
                "    { \"key\": \"enemyType\", \"label\": \"Enemy\", \"type\": \"enum\", \"default\": \"archer\", \"choices\": [\"goblin\", \"archer\", \"boss\"] },\n" +
                "    { \"key\": \"offset\", \"label\": \"Offset\", \"type\": \"vec3\", \"default\": [1.5, 0.25, -2.0] },\n" +
                "    { \"key\": \"tint\", \"label\": \"Tint\", \"type\": \"color\", \"default\": [0.2, 0.8, 1.0, 0.9] },\n" +
                "    { \"key\": \"spawnVfx\", \"label\": \"VFX\", \"type\": \"asset\", \"assetFilter\": \".vfx.json\", \"default\": \"assets/vfx/spawn.vfx.json\" },\n" +
                "  ]\n" +
                "}\n";

            string coneSchemaJson =
                "{\n" +
                "  \"schemaVersion\": 1,\n" +
                "  \"id\": \"sentry_cone\",\n" +
                "  \"title\": \"Sentry Cone\",\n" +
                "  \"target\": \"marker\",\n" +
                "  \"markerKind\": \"Sentry\",\n" +
                "  \"gizmo\": {\n" +
                "    \"shape\": \"WireCone\",\n" +
                "    \"color\": [1.0, 0.9, 0.2, 0.85],\n" +
                "    \"angleProperty\": \"fovDeg\",\n" +
                "    \"angle\": 35.0,\n" +
                "    \"lengthProperty\": \"range\",\n" +
                "    \"length\": 6.0\n" +
                "  },\n" +
                "  \"fields\": [\n" +
                "    { \"key\": \"fovDeg\", \"type\": \"float\", \"default\": 40.0 },\n" +
                "    { \"key\": \"range\", \"type\": \"float\", \"default\": 8.0 }\n" +
                "  ]\n" +
                "}\n";

            string assetSchemaJson =
                "{\n" +
                "  \"schemaVersion\": 1,\n" +
                "  \"id\": \"wave_asset\",\n" +
                "  \"title\": \"Wave Encounter\",\n" +
                "  \"target\": \"asset\",\n" +
                "  \"extensions\": [\".wave.json\"],\n" +
                "  \"fileNames\": [\"tuning.json\"],\n" +
                "  \"fields\": [\n" +
                "    { \"key\": \"waveName\", \"label\": \"Name\", \"type\": \"string\", \"default\": \"Wave 1\" },\n" +
                "    { \"key\": \"difficulty\", \"type\": \"enum\", \"choices\": [\"Easy\", \"Normal\", \"Hard\"], \"default\": \"Normal\" },\n" +
                "    {\n" +
                "      \"key\": \"rewards\",\n" +
                "      \"label\": \"Rewards\",\n" +
                "      \"type\": \"object\",\n" +
                "      \"fields\": [\n" +
                "        { \"key\": \"gold\", \"type\": \"int\", \"default\": 150, \"min\": 0, \"max\": 9999 },\n" +
                "        { \"key\": \"color\", \"type\": \"color\", \"default\": [1.0, 0.8, 0.2, 1.0] }\n" +
                "      ]\n" +
                "    },\n" +
                "    { \"key\": \"tags\", \"type\": \"array\", \"itemType\": \"string\" },\n" +
                "    {\n" +
                "      \"key\": \"spawns\",\n" +
                "      \"type\": \"array\",\n" +
                "      \"itemType\": \"object\",\n" +
                "      \"itemFields\": [\n" +
                "        { \"key\": \"enemy\", \"type\": \"string\", \"default\": \"slime\" },\n" +
                "        { \"key\": \"count\", \"type\": \"int\", \"default\": 2, \"min\": 1, \"max\": 50 },\n" +
                "        { \"key\": \"pos\", \"type\": \"vec3\", \"default\": [0.0, 0.0, 0.0] }\n" +
                "      ]\n" +
                "    }\n" +
                "  ]\n" +
                "}\n";

            File.WriteAllText(Path.Combine(schemaDir, "spawner.bschema.json"), markerSchemaJson, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(schemaDir, "sentry.bschema.json"), coneSchemaJson, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(schemaDir, "wave.bschema.json"), assetSchemaJson, new UTF8Encoding(false));

            // Intentionally invalid schemas to verify graceful error handling without aborting valid schemas
            File.WriteAllText(Path.Combine(schemaDir, "bad_json.bschema.json"), "{ not valid json", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(schemaDir, "bad_target.bschema.json"), "{\"target\":\"unknown\"}", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(schemaDir, "bad_marker.bschema.json"), "{\"target\":\"marker\"}", new UTF8Encoding(false));

            var console = new EditorConsoleLog();
            var registry = new EditorSchemaRegistry();
            int loadedCount = registry.Reload(tempDir, console);

            Assert.Equal(3, loadedCount, "Loaded 3 valid schemas despite 3 broken sibling schemas");
            Assert.Equal(2, registry.MarkerSchemas.Count, "2 marker schemas loaded");
            Assert.Equal(1, registry.AssetSchemas.Count, "1 asset schema loaded");
            Assert.Equal(3, registry.LoadErrors.Count, "3 invalid schemas recorded in LoadErrors");
            Assert.True(registry.HasMarkerSchema("EnemySpawner"), "HasMarkerSchema finds EnemySpawner");
            Assert.True(registry.HasMarkerSchema("enemyspawner"), "HasMarkerSchema is case-insensitive");
            Assert.True(registry.HasMarkerSchema("Sentry"), "HasMarkerSchema finds Sentry");
            Assert.True(!registry.HasMarkerSchema("NonExistent"), "HasMarkerSchema false for unknown kind");

            Assert.True(registry.TryGetMarkerSchema("EnemySpawner", out EditorSchemaDefinition? spawnerSchema) && spawnerSchema != null, "TryGetMarkerSchema returns EnemySpawner");
            Assert.True(spawnerSchema!.Gizmo != null, "EnemySpawner has gizmo");
            Assert.Equal((byte)EditorSchemaGizmoShape.WireSphere, (byte)spawnerSchema.Gizmo!.Shape, "Gizmo shape is WireSphere");
            Assert.Equal("spawnRadius", spawnerSchema.Gizmo.RadiusProperty, "Gizmo radiusProperty matches");
            Assert.Near(3.5f, spawnerSchema.Gizmo.Radius, 1e-4f, "Gizmo fallback radius matches");
            Assert.Equal(8, spawnerSchema.Fields.Count, "EnemySpawner has 8 fields");
            EditorSchemaFieldDefinition invertedField = spawnerSchema.Fields[1];
            Assert.True(invertedField.HasMin && invertedField.HasMax, "Inverted min>max field preserves HasMin & HasMax");
            Assert.Near(2.5f, invertedField.Min, 1e-4f, "Inverted min>max field normalizes Min to smaller bound");
            Assert.Near(25.0f, invertedField.Max, 1e-4f, "Inverted min>max field normalizes Max to larger bound");

            Assert.True(registry.TryFindAssetSchema("assets/data/level1.wave.json", out EditorSchemaDefinition? waveSchema) && waveSchema != null, "TryFindAssetSchema matches .wave.json");
            Assert.True(registry.TryFindAssetSchema("assets/config/tuning.json", out EditorSchemaDefinition? tuningSchema) && tuningSchema != null, "TryFindAssetSchema matches tuning.json");
            Assert.Equal("wave_asset", tuningSchema!.Id, "tuning.json resolves to wave_asset schema");
            Assert.True(!registry.TryFindAssetSchema("assets/data/other.json", out _), "Unregistered .json does not match");
            Assert.Equal(1, registry.GetSupportedAssetExtensions().Count, "1 supported custom extension");
            Assert.Equal(".wave.json", registry.GetSupportedAssetExtensions()[0], "Supported extension is .wave.json");

            // Test ApplyMarkerSchemaDefaults on a LevelDocument with two markers (verifying slice preservation)
            var levelDoc = new LevelDocument();
            levelDoc.NewEmpty("schema_test");
            levelDoc.Markers.Add(new LevelMarkerData
            {
                Id = StringId.Hash("spawner_1"),
                Name = FixedString64.From("Spawner_1"),
                Kind = StringId.Hash("EnemySpawner"),
                KindText = FixedString64.From("EnemySpawner"),
                Position = new Vec3(2f, 0f, -3f),
                Scale = Vec3.One,
            });
            levelDoc.Markers.Add(new LevelMarkerData
            {
                Id = StringId.Hash("other_1"),
                Name = FixedString64.From("Other_1"),
                Kind = StringId.Hash("CustomOther"),
                KindText = FixedString64.From("CustomOther"),
                Position = new Vec3(-4f, 0f, 1f),
                Scale = Vec3.One,
            });
            levelDoc.AddMarkerProperty(1, new LevelPropertyData
            {
                Key = StringId.Hash("keepMe"),
                KeyText = FixedString64.From("keepMe"),
                Kind = LevelPropertyKind.Int,
                IntValue = 77,
                FloatValue = 77f,
            });

            Assert.True(registry.ApplyMarkerSchemaDefaults(levelDoc, 0, overwriteExisting: false), "ApplyMarkerSchemaDefaults populates marker 0");
            Assert.Equal(8, levelDoc.Markers[0].PropertyCount, "Marker 0 has 8 default properties");
            Assert.Equal(1, levelDoc.Markers[1].PropertyCount, "Marker 1 preserved 1 property");
            Assert.Equal(77, levelDoc.Properties[levelDoc.Markers[1].PropertyStart].IntValue, "Marker 1 property value intact after marker 0 slice expansion");

            // Verify vec3 & color property formatting/parsing round-trip
            Assert.True(EditorSchemaRegistry.TryParseVec3(EditorSchemaRegistry.FormatVec3(new Vec3(1.5f, 0.25f, -2.0f)), out Vec3 rtVec), "Vec3 format/parse round-trip");
            Assert.Near(1.5f, rtVec.X, 1e-3f, "Vec3.X");
            Assert.Near(0.25f, rtVec.Y, 1e-3f, "Vec3.Y");
            Assert.Near(-2.0f, rtVec.Z, 1e-3f, "Vec3.Z");
            Assert.True(EditorSchemaRegistry.TryParseColor("#336699CC", out ColorF hexCol), "Hex #RRGGBBAA parse");
            Assert.Near(0x33 / 255f, hexCol.R, 1e-3f, "Hex R");
            Assert.Near(0xCC / 255f, hexCol.A, 1e-3f, "Hex A");

            // Headless null-drawlist safety for DrawMarkerGizmos + EditorViewportContext projection math
            Mat4 view = Mat4.CreateLookAt(new Vec3(0f, 5f, 10f), Vec3.Zero, Vec3.Up);
            Mat4 proj = Mat4.CreatePerspective(60f * DetMath.Deg2Rad, 16f / 9f, 0.1f, 200f);
            Mat4 viewProj = proj * view;
            registry.DrawMarkerGizmos(default, in viewProj, Vector2.Zero, new Vector2(1280f, 720f), levelDoc, selectedMarkerIndex: 0);

            var pluginCtx = new EditorPluginContext(tempDir);
            var vpCtx = new EditorViewportContext(in viewProj, new Vec3(0f, 5f, 10f), Vector2.Zero, new Vector2(1280f, 720f), default, pluginCtx);
            Assert.True(vpCtx.WorldToScreen(Vec3.Zero, out Vector2 center2D), "Origin projects to screen");
            Assert.Near(640f, center2D.X, 2.0f, "Origin screen X near center");
            Assert.Near(360f, center2D.Y, 2.0f, "Origin screen Y near center");
            Assert.True(!vpCtx.WorldToScreen(new Vec3(0f, 5f, 25f), out _), "Point behind camera rejected by WorldToScreen");
            Assert.True(vpCtx.TryProjectClippedSegment(Vec3.Zero, new Vec3(0f, 5f, 25f), out _, out _), "Segment crossing near plane clips cleanly");

            // Test CustomJsonAssetDocument load, nested edit, Undo/Redo, and atomic Save
            string wavePath = Path.Combine(tempDir, "assets", "data", "stage1.wave.json");
            Directory.CreateDirectory(Path.GetDirectoryName(wavePath)!);
            File.WriteAllText(
                wavePath,
                "{\n  // stage 1 wave\n  \"waveName\": \"Opening Ambush\",\n  \"rewards\": { \"gold\": 250 },\n  \"tags\": [\"intro\"],\n  \"spawns\": [{ \"enemy\": \"goblin\", \"count\": 4, \"pos\": [1, 0, 2] }],\n}\n",
                new UTF8Encoding(false));

            var customDoc = new CustomJsonAssetDocument(waveSchema!);
            Assert.True(customDoc.TryLoadFromFile(wavePath, waveSchema!, out string loadWaveErr), $"CustomJsonAssetDocument loaded ({loadWaveErr})");
            Assert.Equal("Opening Ambush", customDoc.Root["waveName"]!.GetValue<string>(), "Loaded waveName");
            Assert.True(!customDoc.IsDirty, "Freshly loaded custom JSON doc is not dirty");

            customDoc.ApplySchemaDefaults(overwriteExisting: false);
            Assert.Equal("Normal", customDoc.Root["difficulty"]!.GetValue<string>(), "Missing default 'difficulty' populated");
            customDoc.Root["waveName"] = "Boss Rush";
            ((JsonObject)customDoc.Root["rewards"]!)["gold"] = 999;
            ((JsonArray)customDoc.Root["spawns"]!).Add(CustomJsonAssetDocument.CreateDefaultArrayItemNode(waveSchema!.Fields[4]));
            customDoc.CommitUndo();
            Assert.True(customDoc.IsDirty, "Document marked dirty after CommitUndo");
            Assert.Equal(2, ((JsonArray)customDoc.Root["spawns"]!).Count, "Added 2nd spawn object");

            Assert.True(customDoc.TryUndo(), "TryUndo succeeded");
            Assert.Equal("Opening Ambush", customDoc.Root["waveName"]!.GetValue<string>(), "Undo restored waveName");
            Assert.Equal(1, ((JsonArray)customDoc.Root["spawns"]!).Count, "Undo restored spawns count");

            Assert.True(customDoc.TryRedo(), "TryRedo succeeded");
            Assert.Equal("Boss Rush", customDoc.Root["waveName"]!.GetValue<string>(), "Redo restored waveName");
            Assert.Equal(999, ((JsonObject)customDoc.Root["rewards"]!)["gold"]!.GetValue<int>(), "Redo restored nested gold");

            Assert.True(customDoc.Save(out string saveWaveErr), $"Atomic save succeeded ({saveWaveErr})");
            Assert.True(!customDoc.IsDirty, "Document clean after save");

            var verifyDoc = new CustomJsonAssetDocument(waveSchema!);
            Assert.True(verifyDoc.TryLoadFromFile(wavePath, waveSchema!, out string verifyErr), $"Reloaded saved JSON ({verifyErr})");
            Assert.Equal("Boss Rush", verifyDoc.Root["waveName"]!.GetValue<string>(), "Persisted waveName matches");
            Assert.Equal(999, ((JsonObject)verifyDoc.Root["rewards"]!)["gold"]!.GetValue<int>(), "Persisted nested gold matches");
            Assert.Equal(2, ((JsonArray)verifyDoc.Root["spawns"]!).Count, "Persisted spawns array length matches");

            // Test hot-reload helper on watched .bschema.json change
            int revBefore = registry.Revision;
            Assert.True(registry.TryHandleWatchedFileChanged(Path.Combine(schemaDir, "spawner.bschema.json"), tempDir, console), "Watched .bschema.json triggers reload");
            Assert.True(registry.Revision > revBefore, "Schema registry revision incremented");
            Assert.True(!registry.TryHandleWatchedFileChanged(Path.Combine(tempDir, "assets", "data", "stage1.wave.json"), tempDir, console), "Non-schema file ignored by schema hot-reload");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Tier 1 schema test leaves 0 native bytes");
    }

    // =========================================================================
    // 3. Tier 2 Collectible AssemblyLoadContext Plugin Host End-to-End Test
    // =========================================================================

    private static void TestPluginHostEndToEnd()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("editor_plugins");

        try
        {
            string baseDir = AppContext.BaseDirectory;
            string sdkDll = Path.Combine(baseDir, "BringEditor.Sdk.dll");
            string engineDll = Path.Combine(baseDir, "BringEngine.dll");
            string imguiDll = Path.Combine(baseDir, "Hexa.NET.ImGui.dll");
            string hexaGenDll = Path.Combine(baseDir, "HexaGen.Runtime.dll");
            Assert.True(File.Exists(sdkDll), $"BringEditor.Sdk.dll exists at '{sdkDll}'");
            Assert.True(File.Exists(engineDll), $"BringEngine.dll exists at '{engineDll}'");
            Assert.True(File.Exists(imguiDll), $"Hexa.NET.ImGui.dll exists at '{imguiDll}'");

            string sampleProjPath = WriteTestPluginProject(
                Path.Combine(tempDir, "editor", "SamplePlugin"),
                "Sample.Editor",
                sdkDll,
                engineDll,
                imguiDll,
                hexaGenDll,
                BuildSamplePluginSource());

            string faultyProjPath = WriteTestPluginProject(
                Path.Combine(tempDir, "editor", "FaultyPlugin"),
                "Faulty.Editor",
                sdkDll,
                engineDll,
                imguiDll,
                hexaGenDll,
                BuildFaultyPluginSource());

            BringProjectData projData = BringProjectData.Default;
            projData.Name = FixedString64.From("PluginHostTestGame");
            Assert.True(projData.TryAddEditorPlugin("editor/SamplePlugin/Sample.Editor.csproj"), "Add Sample.Editor.csproj to .bproj");
            Assert.True(projData.TryAddEditorPlugin("editor/FaultyPlugin/Faulty.Editor.csproj"), "Add Faulty.Editor.csproj to .bproj");

            var console = new EditorConsoleLog();
            using var host = new EditorPluginHost();

            // Run loading, execution, exception isolation, shadow-copy verification, and hot-reload
            // inside a NoInlining method so zero plugin references linger on this stack frame before GC!
            ExercisePluginsAndVerifyIsolation(host, tempDir, in projData, sampleProjPath, faultyProjPath, console);

            // Verify collectible AssemblyLoadContext full unload & GC reclamation
            bool fullyCollected = host.UnloadAll(waitForGcCollect: true, maxGcIterations: 15, console: console);
            Assert.Equal(0, host.LoadedPlugins.Count, "LoadedPlugins cleared after UnloadAll");
            Assert.Equal(0, host.Windows.Count, "Windows cleared after UnloadAll");
            Assert.Equal(0, host.Commands.Count, "Commands cleared after UnloadAll");
            Assert.Equal(0, host.AssetEditors.Count, "AssetEditors cleared after UnloadAll");
            Assert.Equal(0, host.AssetContextActions.Count, "AssetContextActions cleared after UnloadAll");
            Assert.Equal(0, host.MarkerInspectorCount, "MarkerInspectors cleared after UnloadAll");
            Assert.Equal(0, host.SceneGizmoCount, "SceneGizmos cleared after UnloadAll");
            Assert.True(fullyCollected, "All collectible plugin AssemblyLoadContexts were garbage-collected");
            Assert.Equal(0, host.LiveUnloadingContextCount, "LiveUnloadingContextCount == 0 after collectible unload");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Tier 2 plugin host test leaves 0 native bytes");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExercisePluginsAndVerifyIsolation(
        EditorPluginHost host,
        string projectRoot,
        in BringProjectData projData,
        string sampleProjPath,
        string faultyProjPath,
        EditorConsoleLog console)
    {
        int active = host.LoadForProject(projectRoot, in projData, hasProjectData: true, console: console, buildCsproj: true);
        Assert.Equal(2, active, $"Both .csproj test plugins built and loaded (console errors: {console.ErrorCount})");
        Assert.Equal(2, host.LoadedPlugins.Count, "LoadedPlugins reports 2 plugins");
        Assert.Equal(2, host.Windows.Count, "2 plugin windows registered");
        Assert.Equal(2, host.Commands.Count, "2 plugin commands registered");
        Assert.Equal(1, host.AssetEditors.Count, "1 plugin asset editor registered");
        Assert.Equal(1, host.AssetContextActions.Count, "1 plugin asset context action registered");
        Assert.True(host.HasMarkerInspector("EnemySpawner"), "Sample plugin registered EnemySpawner inspector");
        Assert.True(host.HasMarkerInspector("BoomMarker"), "Faulty plugin registered BoomMarker inspector");

        // Verify shadow copying: original built DLL is NOT locked on disk while loaded!
        string builtSampleDll = Path.Combine(Path.GetDirectoryName(sampleProjPath)!, "bin", "Debug", "net10.0", "Sample.Editor.dll");
        Assert.True(File.Exists(builtSampleDll), $"Built plugin DLL exists at '{builtSampleDll}'");
        byte[] originalDllBytes = File.ReadAllBytes(builtSampleDll);
        File.WriteAllBytes(builtSampleDll, originalDllBytes);

        // Wire EditorPluginContext capturing all host callbacks
        bool sceneRefreshed = false;
        bool assetsRefreshed = false;
        string openedAsset = string.Empty;
        string pushedUndoLabel = string.Empty;
        var logs = new List<string>();
        var ctx = new EditorPluginContext(
            projectRoot,
            logInfo: m => logs.Add(m),
            logWarn: m => logs.Add("WARN:" + m),
            logError: m => logs.Add("ERR:" + m),
            requestSceneRefresh: () => sceneRefreshed = true,
            requestAssetBrowserRefresh: () => assetsRefreshed = true,
            openAsset: p => openedAsset = p,
            pushUndoSnapshot: lbl => pushedUndoLabel = lbl);

        // 1. DrawWindows runs SamplePlugin window AND catches FaultyPlugin exception without crashing!
        host.DrawWindows(ctx, console);
        Assert.True(logs.Contains("sample_window_drew"), "SamplePlugin window callback executed");
        Assert.Equal("win_draw", pushedUndoLabel, "SamplePlugin window pushed undo snapshot");
        Assert.Equal(1, host.FaultedPluginCount, "FaultyPlugin automatically faulted after throwing");
        Assert.Equal(1, host.ActivePluginCount, "SamplePlugin remains active after FaultyPlugin faulted");
        Assert.True(!host.HasMarkerInspector("BoomMarker"), "Faulted plugin's marker inspector is disabled");
        Assert.True(!host.TryExecuteCommand("faulty.boom", ctx, console), "Faulted plugin's command is skipped");

        // 2. Healthy plugin command still executes cleanly
        Assert.True(host.TryExecuteCommand("sample.ping", ctx, console), "SamplePlugin command executed");
        Assert.True(sceneRefreshed, "Plugin command triggered RequestSceneRefresh");
        Assert.True(assetsRefreshed, "Plugin command triggered RequestAssetBrowserRefresh");
        Assert.Equal("assets/quests/intro.quest.json", openedAsset, "Plugin command triggered OpenAsset");
        Assert.True(logs.Contains("sample_cmd_pong"), "Plugin command logged info");

        // 3. Healthy plugin marker inspector mutates typed LevelPropertyData
        var marker = new LevelMarkerData
        {
            Id = StringId.Hash("spawner_a"),
            Name = FixedString64.From("SpawnerA"),
            Kind = StringId.Hash("EnemySpawner"),
            KindText = FixedString64.From("EnemySpawner"),
            Position = new Vec3(3f, 0f, -2f),
            Scale = Vec3.One,
        };
        var props = new List<LevelPropertyData>();
        var markerCtx = new EditorMarkerInspectorContext(in marker, props, ctx);
        Assert.True(host.TryDrawMarkerInspector(markerCtx, out bool markerMod, console), "SamplePlugin marker inspector drew");
        Assert.True(markerMod, "Marker inspector reported modification");
        Assert.Near(9.5f, markerCtx.GetFloat("radius"), 1e-4f, "Marker inspector set float 'radius'");
        Assert.Equal(6, markerCtx.GetInt("count"), "Marker inspector set int 'count'");
        Assert.True(markerCtx.GetBool("enabled"), "Marker inspector set bool 'enabled'");
        Assert.Equal("elite_orc", markerCtx.GetString("archetype"), "Marker inspector set string 'archetype'");

        // 4. Healthy plugin scene gizmo executes safely with null drawlist
        Mat4 vpMat = Mat4.Identity;
        var vpCtx = new EditorViewportContext(in vpMat, new Vec3(0f, 5f, 10f), Vector2.Zero, new Vector2(1280f, 720f), default, ctx);
        host.DrawSceneGizmos(in vpCtx, console);
        Assert.True(logs.Contains("sample_gizmo_ran"), "SamplePlugin scene gizmo ran");

        // 5. Healthy plugin custom asset editor load/draw/dirty/undo/save/close
        string questPath = Path.Combine(projectRoot, "assets", "quests", "intro.quest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(questPath)!);
        File.WriteAllText(questPath, "quest_v1", new UTF8Encoding(false));

        Assert.True(host.HasAssetEditor(questPath), "Host found .quest.json asset editor");
        var assetCtx = new EditorAssetEditorContext(questPath, "assets/quests/intro.quest.json", ctx);
        Assert.True(host.TryLoadAssetEditor(questPath, assetCtx, questPath, console), "Asset editor OnLoad succeeded");
        byte[]? snapBefore = host.TryCaptureAssetEditorUndoSnapshot(questPath, console);
        Assert.True(snapBefore != null && Encoding.UTF8.GetString(snapBefore) == "quest_v1", "Captured initial undo snapshot");

        Assert.True(host.TryDrawAssetEditor(questPath, assetCtx, console), "Asset editor OnDraw mutated state");
        Assert.True(host.IsAssetEditorDirty(questPath, console), "Asset editor reports dirty after draw");
        Assert.True(host.TrySaveAssetEditor(questPath, assetCtx, questPath, console), "Asset editor OnSave succeeded");
        Assert.Equal("quest_v1_edited", File.ReadAllText(questPath), "Asset editor wrote updated content to disk");

        Assert.True(host.TryRestoreAssetEditorUndoSnapshot(questPath, snapBefore!, console), "Asset editor restored undo snapshot");
        Assert.True(host.TrySaveAssetEditor(questPath, assetCtx, questPath, console), "Saved restored content");
        Assert.Equal("quest_v1", File.ReadAllText(questPath), "Restored undo content persisted");
        host.CloseAssetEditor(questPath, console);

        // 6. Healthy plugin asset context action filters and executes
        var actions = new List<EditorPluginAssetContextActionInfo>();
        host.CollectAssetContextActions("assets/quests/intro.quest.json", actions, console);
        Assert.Equal(1, actions.Count, "1 context action matches .quest.json");
        Assert.True(host.TryExecuteAssetContextAction(actions[0].Id, ctx, "assets/quests/intro.quest.json", console), "Asset context action executed");
        Assert.True(logs.Contains("ctx_action:assets/quests/intro.quest.json"), "Asset context action logged target path");

        host.CollectAssetContextActions("assets/textures/hero.png", actions, console);
        Assert.Equal(0, actions.Count, "0 context actions match unrelated .png");

        // 7. Hot-reload via TryHandleWatchedFileChanged on built DLL reloads cleanly & clears faults
        int revBefore = host.Revision;
        Assert.True(
            host.TryHandleWatchedFileChanged(builtSampleDll, projectRoot, in projData, hasProjectData: true, console: console),
            "Watched DLL change triggers plugin hot-reload");
        Assert.True(host.Revision > revBefore, "Host revision incremented on hot-reload");
        Assert.Equal(2, host.ActivePluginCount, "Reload restored both plugins to Loaded state");
        Assert.Equal(0, host.FaultedPluginCount, "Reload cleared previous fault state");

        // 7b. [I1] Hot-reload path filtering exempts loaded plugin output DLL under bin/ while still ignoring obj/ and unrelated bin/
        Assert.True(
            !EditorApp.IsIgnoredHotReloadPath(builtSampleDll, projectRoot, host),
            "Loaded .csproj plugin output DLL under bin/ is NOT ignored by IsIgnoredHotReloadPath");
        Assert.True(
            EditorApp.IsIgnoredHotReloadPath(Path.Combine(Path.GetDirectoryName(sampleProjPath)!, "obj", "Debug", "Sample.Editor.dll"), projectRoot, host),
            "Intermediate obj/ DLL remains ignored by IsIgnoredHotReloadPath");
        Assert.True(
            EditorApp.IsIgnoredHotReloadPath(Path.Combine(projectRoot, "bin", "Debug", "Unrelated.dll"), projectRoot, host),
            "Unrelated bin/ DLL remains ignored by IsIgnoredHotReloadPath");

        // 7c. [I1] Sibling-directory prefix must NOT match SourceProjectDir (editor/SamplePlugin2 vs editor/SamplePlugin)
        string siblingCs = Path.Combine(projectRoot, "editor", "SamplePlugin2", "Plugin.cs");
        Assert.True(
            !host.TryHandleWatchedFileChanged(siblingCs, projectRoot, in projData, hasProjectData: true, console: console),
            "Sibling-dir .cs change returns false");
        Assert.True(
            !host.HasPendingSourceChanges,
            "Sibling-dir prefix (editor/SamplePlugin2) must not trigger HasPendingSourceChanges for editor/SamplePlugin");

        // 8. Source .cs change marks HasPendingSourceChanges when AutoRebuildCsprojOnSourceChange == false
        string faultyCs = Path.Combine(Path.GetDirectoryName(faultyProjPath)!, "Plugin.cs");
        Assert.True(
            !host.TryHandleWatchedFileChanged(faultyCs, projectRoot, in projData, hasProjectData: true, console: console),
            "Source .cs change does not force synchronous rebuild by default");
        Assert.True(host.HasPendingSourceChanges, "Source .cs change flags HasPendingSourceChanges");
    }

    private static string WriteTestPluginProject(
        string dir,
        string assemblyName,
        string sdkDllPath,
        string engineDllPath,
        string imguiDllPath,
        string hexaGenDllPath,
        string csSource)
    {
        Directory.CreateDirectory(dir);
        string csprojPath = Path.Combine(dir, assemblyName + ".csproj");
        string escSdk = SecurityElement.Escape(sdkDllPath) ?? sdkDllPath;
        string escEngine = SecurityElement.Escape(engineDllPath) ?? engineDllPath;
        string escImGui = SecurityElement.Escape(imguiDllPath) ?? imguiDllPath;
        string hexaRef = File.Exists(hexaGenDllPath)
            ? $"    <Reference Include=\"HexaGen.Runtime\"><HintPath>{SecurityElement.Escape(hexaGenDllPath) ?? hexaGenDllPath}</HintPath><Private>false</Private></Reference>\n"
            : string.Empty;
        string csproj =
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup>\n" +
            "    <TargetFramework>net10.0</TargetFramework>\n" +
            "    <ImplicitUsings>disable</ImplicitUsings>\n" +
            "    <Nullable>enable</Nullable>\n" +
            "    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>\n" +
            $"    <AssemblyName>{assemblyName}</AssemblyName>\n" +
            "  </PropertyGroup>\n" +
            "  <ItemGroup>\n" +
            $"    <Reference Include=\"BringEditor.Sdk\"><HintPath>{escSdk}</HintPath><Private>false</Private></Reference>\n" +
            $"    <Reference Include=\"BringEngine\"><HintPath>{escEngine}</HintPath><Private>false</Private></Reference>\n" +
            $"    <Reference Include=\"Hexa.NET.ImGui\"><HintPath>{escImGui}</HintPath><Private>false</Private></Reference>\n" +
            hexaRef +
            "  </ItemGroup>\n" +
            "</Project>\n";
        File.WriteAllText(csprojPath, csproj, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "Plugin.cs"), csSource, new UTF8Encoding(false));
        return csprojPath;
    }

    private static string BuildSamplePluginSource()
    {
        return
            "using System;\n" +
            "using System.IO;\n" +
            "using System.Text;\n" +
            "using BringEditor.Sdk;\n" +
            "using BringEngine.Core.Math;\n" +
            "\n" +
            "[assembly: BringEditorPlugin(typeof(SamplePluginNs.SamplePlugin), DisplayName = \"Sample Plugin\", Version = \"1.2.3\", Author = \"BringTests\")]\n" +
            "\n" +
            "namespace SamplePluginNs;\n" +
            "\n" +
            "public static class SamplePlugin\n" +
            "{\n" +
            "    private static string s_content = string.Empty;\n" +
            "    private static bool s_dirty;\n" +
            "\n" +
            "    public static void Register(EditorPluginRegistry registry)\n" +
            "    {\n" +
            "        registry.RegisterWindow(\n" +
            "            \"sample.win\",\n" +
            "            \"Sample Tool\",\n" +
            "            \"Tools/Sample Tool\",\n" +
            "            ctx =>\n" +
            "            {\n" +
            "                ctx.LogInfo(\"sample_window_drew\");\n" +
            "                ctx.PushUndoSnapshot(\"win_draw\");\n" +
            "            },\n" +
            "            defaultOpen: true);\n" +
            "\n" +
            "        registry.RegisterMarkerInspector(\n" +
            "            \"EnemySpawner\",\n" +
            "            mk =>\n" +
            "            {\n" +
            "                mk.SetFloat(\"radius\", 9.5f);\n" +
            "                mk.SetInt(\"count\", 6);\n" +
            "                mk.SetBool(\"enabled\", true);\n" +
            "                mk.SetString(\"archetype\", \"elite_orc\");\n" +
            "                return true;\n" +
            "            });\n" +
            "\n" +
            "        registry.RegisterSceneGizmo(\n" +
            "            \"sample.gizmo\",\n" +
            "            vp =>\n" +
            "            {\n" +
            "                vp.WorldToScreen(Vec3.Zero, out _);\n" +
            "                vp.DrawWireSphere(Vec3.Zero, 2f, ColorF.Cyan);\n" +
            "                vp.DrawWireBox(Vec3.Zero, Vec3.One, ColorF.Gold);\n" +
            "                vp.DrawWireCone(Vec3.Zero, Vec3.Forward, 3f, 25f, ColorF.Green);\n" +
            "                vp.DrawWireCircleXZ(Vec3.Zero, 1.5f, ColorF.White);\n" +
            "                vp.DrawArrow(Vec3.Zero, Vec3.Up, ColorF.Red);\n" +
            "                vp.DrawLabel(Vec3.Zero, \"Sample\", ColorF.White);\n" +
            "                vp.Editor.LogInfo(\"sample_gizmo_ran\");\n" +
            "            });\n" +
            "\n" +
            "        registry.RegisterCommand(\n" +
            "            \"sample.ping\",\n" +
            "            \"Sample\",\n" +
            "            \"Ping Sample Plugin\",\n" +
            "            \"Ctrl+Alt+P\",\n" +
            "            ctx =>\n" +
            "            {\n" +
            "                ctx.RequestSceneRefresh();\n" +
            "                ctx.RequestAssetBrowserRefresh();\n" +
            "                ctx.OpenAsset(\"assets/quests/intro.quest.json\");\n" +
            "                ctx.LogInfo(\"sample_cmd_pong\");\n" +
            "            });\n" +
            "\n" +
            "        registry.RegisterAssetEditor(\n" +
            "            \".quest.json\",\n" +
            "            new EditorAssetEditorCallbacks\n" +
            "            {\n" +
            "                DisplayName = \"Quest Document\",\n" +
            "                OnLoad = (ctx, path) =>\n" +
            "                {\n" +
            "                    s_content = File.ReadAllText(path);\n" +
            "                    s_dirty = false;\n" +
            "                    return true;\n" +
            "                },\n" +
            "                OnSave = (ctx, path) =>\n" +
            "                {\n" +
            "                    File.WriteAllText(path, s_content, new UTF8Encoding(false));\n" +
            "                    s_dirty = false;\n" +
            "                    ctx.IsDirty = false;\n" +
            "                    return true;\n" +
            "                },\n" +
            "                IsDirty = () => s_dirty,\n" +
            "                OnDraw = ctx =>\n" +
            "                {\n" +
            "                    s_content += \"_edited\";\n" +
            "                    s_dirty = true;\n" +
            "                    ctx.NotifyModified(commitUndo: true);\n" +
            "                },\n" +
            "                CaptureUndoSnapshot = () => Encoding.UTF8.GetBytes(s_content),\n" +
            "                RestoreUndoSnapshot = bytes =>\n" +
            "                {\n" +
            "                    s_content = Encoding.UTF8.GetString(bytes);\n" +
            "                    s_dirty = true;\n" +
            "                },\n" +
            "                OnClose = () =>\n" +
            "                {\n" +
            "                    s_content = string.Empty;\n" +
            "                    s_dirty = false;\n" +
            "                },\n" +
            "            });\n" +
            "\n" +
            "        registry.RegisterAssetContextAction(\n" +
            "            \"sample.validate_quest\",\n" +
            "            \"Validate Quest\",\n" +
            "            rel => rel.EndsWith(\".quest.json\", StringComparison.OrdinalIgnoreCase),\n" +
            "            (ctx, rel) => ctx.LogInfo(\"ctx_action:\" + rel));\n" +
            "    }\n" +
            "\n" +
            "    public static void Unregister()\n" +
            "    {\n" +
            "        s_content = string.Empty;\n" +
            "        s_dirty = false;\n" +
            "    }\n" +
            "}\n";
    }

    private static string BuildFaultyPluginSource()
    {
        return
            "using System;\n" +
            "using BringEditor.Sdk;\n" +
            "\n" +
            "[assembly: BringEditorPlugin(typeof(FaultyPluginNs.FaultyPlugin), DisplayName = \"Faulty Plugin\")]\n" +
            "\n" +
            "namespace FaultyPluginNs;\n" +
            "\n" +
            "public static class FaultyPlugin\n" +
            "{\n" +
            "    public static void Register(EditorPluginRegistry registry)\n" +
            "    {\n" +
            "        registry.RegisterWindow(\n" +
            "            \"faulty.win\",\n" +
            "            \"Faulty Tool\",\n" +
            "            \"Tools/Faulty Tool\",\n" +
            "            _ => throw new InvalidOperationException(\"Simulated window crash\"),\n" +
            "            defaultOpen: true);\n" +
            "\n" +
            "        registry.RegisterMarkerInspector(\n" +
            "            \"BoomMarker\",\n" +
            "            _ => throw new InvalidOperationException(\"Simulated marker crash\"));\n" +
            "\n" +
            "        registry.RegisterCommand(\n" +
            "            \"faulty.boom\",\n" +
            "            \"Faulty\",\n" +
            "            \"Trigger Boom\",\n" +
            "            string.Empty,\n" +
            "            _ => throw new InvalidOperationException(\"Simulated command crash\"));\n" +
            "    }\n" +
            "}\n";
    }

    // =========================================================================
    // 4. [B2] Strict Project-Root Containment Security Tests
    // =========================================================================

    private static void TestPluginContainmentSecurity()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string outerRoot = CreateTempDir("plugin_sec_outer");
        string projectRoot = Path.Combine(outerRoot, "GameProject");
        string outsideDir = Path.Combine(outerRoot, "OutsidePlugin");
        Directory.CreateDirectory(projectRoot);

        try
        {
            string baseDir = AppContext.BaseDirectory;
            string sdkDll = Path.Combine(baseDir, "BringEditor.Sdk.dll");
            string engineDll = Path.Combine(baseDir, "BringEngine.dll");
            string imguiDll = Path.Combine(baseDir, "Hexa.NET.ImGui.dll");
            string hexaGenDll = Path.Combine(baseDir, "HexaGen.Runtime.dll");

            // Create a valid plugin .csproj outside projectRoot (never built!) and a dummy .dll outside projectRoot
            string outsideCsproj = WriteTestPluginProject(
                outsideDir,
                "Outside.Editor",
                sdkDll,
                engineDll,
                imguiDll,
                hexaGenDll,
                BuildSamplePluginSource());
            string outsideDll = Path.Combine(outsideDir, "Outside.Editor.dll");
            File.WriteAllBytes(outsideDll, Array.Empty<byte>());

            BringProjectData projData = BringProjectData.Default;
            projData.Name = FixedString64.From("SecurityTestGame");
            Assert.True(projData.TryAddEditorPlugin("../OutsidePlugin/Outside.Editor.csproj"), "Add ../ traversal .csproj");
            Assert.True(projData.TryAddEditorPlugin("../OutsidePlugin/Outside.Editor.dll"), "Add ../ traversal .dll");
            Assert.True(projData.TryAddEditorPlugin(outsideCsproj), "Add absolute .csproj");
            Assert.True(projData.TryAddEditorPlugin(outsideDll), "Add absolute .dll");

            var console = new EditorConsoleLog();
            using var host = new EditorPluginHost();
            int active = host.LoadForProject(projectRoot, in projData, hasProjectData: true, console: console, buildCsproj: true);

            Assert.Equal(0, active, "No escaping or absolute editor_plugins entries may load");
            Assert.Equal(4, host.LoadedPlugins.Count, "All 4 escaping/absolute entries recorded as LoadFailed");
            for (int i = 0; i < host.LoadedPlugins.Count; i++)
            {
                Assert.Equal((byte)EditorPluginStatus.LoadFailed, (byte)host.LoadedPlugins[i].Status, $"Entry #{i} status is LoadFailed");
            }

            Assert.True(
                !Directory.Exists(Path.Combine(outsideDir, "bin")),
                "dotnet build MUST NOT be executed for .csproj outside project root");
        }
        finally
        {
            TryDeleteDir(outerRoot);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "B2 containment security test leaves 0 native bytes");
    }

    // =========================================================================
    // 5. [B3] Multi-Attribute Partial Failure Rollback & ALC Unload Test
    // =========================================================================

    private static void TestMultiAttributePartialFailureRollback()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("plugin_b3_rollback");

        try
        {
            string baseDir = AppContext.BaseDirectory;
            string sdkDll = Path.Combine(baseDir, "BringEditor.Sdk.dll");
            string engineDll = Path.Combine(baseDir, "BringEngine.dll");
            string imguiDll = Path.Combine(baseDir, "Hexa.NET.ImGui.dll");
            string hexaGenDll = Path.Combine(baseDir, "HexaGen.Runtime.dll");

            _ = WriteTestPluginProject(
                Path.Combine(tempDir, "editor", "DualAttrPlugin"),
                "DualAttr.Editor",
                sdkDll,
                engineDll,
                imguiDll,
                hexaGenDll,
                BuildDualAttributePartialFailurePluginSource());

            BringProjectData projData = BringProjectData.Default;
            projData.Name = FixedString64.From("DualAttrRollbackGame");
            Assert.True(projData.TryAddEditorPlugin("editor/DualAttrPlugin/DualAttr.Editor.csproj"), "Add dual-attribute plugin");

            var console = new EditorConsoleLog();
            using var host = new EditorPluginHost();

            LoadDualAttributeAndAssertRollback(host, tempDir, in projData, console);

            bool reclaimed = host.UnloadAll(waitForGcCollect: true, maxGcIterations: 15, console: console);
            Assert.True(reclaimed, "Collectible ALC reclaimed cleanly after partial-failure rollback");
            Assert.Equal(0, host.LiveUnloadingContextCount, "LiveUnloadingContextCount == 0 after partial-failure rollback");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "B3 multi-attribute rollback test leaves 0 native bytes");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LoadDualAttributeAndAssertRollback(
        EditorPluginHost host,
        string projectRoot,
        in BringProjectData projData,
        EditorConsoleLog console)
    {
        int active = host.LoadForProject(projectRoot, in projData, hasProjectData: true, console: console, buildCsproj: true);
        Assert.Equal(0, active, "Dual-attribute assembly with invalid 2nd Unregister() must roll back to 0 active plugins");
        Assert.Equal(0, host.Windows.Count, "Entry #1 window registration rolled back");
        Assert.Equal(0, host.Commands.Count, "Entry #1 command registration rolled back");
        Assert.Equal(0, host.AssetEditors.Count, "Entry #1 asset editor registration rolled back");
        Assert.Equal(0, host.AssetContextActions.Count, "Entry #1 context action registration rolled back");
        Assert.Equal(0, host.MarkerInspectorCount, "Entry #1 marker inspector registration rolled back");
        Assert.Equal(0, host.SceneGizmoCount, "Entry #1 scene gizmo registration rolled back");
        Assert.True(host.LoadedPlugins.Count >= 1, "LoadFailed diagnostic recorded for bad entry #2");
        for (int i = 0; i < host.LoadedPlugins.Count; i++)
        {
            Assert.Equal((byte)EditorPluginStatus.LoadFailed, (byte)host.LoadedPlugins[i].Status, $"Plugin record #{i} must be LoadFailed (no lingering Loaded entry)");
        }
    }

    private static string BuildDualAttributePartialFailurePluginSource()
    {
        return
            "using BringEditor.Sdk;\n" +
            "\n" +
            "[assembly: BringEditorPlugin(typeof(DualAttrNs.GoodFirstPlugin), DisplayName = \"Good First\")]\n" +
            "[assembly: BringEditorPlugin(typeof(DualAttrNs.BadUnregisterPlugin), DisplayName = \"Bad Second\")]\n" +
            "\n" +
            "namespace DualAttrNs;\n" +
            "\n" +
            "public static class GoodFirstPlugin\n" +
            "{\n" +
            "    public static void Register(EditorPluginRegistry registry)\n" +
            "    {\n" +
            "        registry.RegisterWindow(\"dual.win\", \"Dual Win\", \"Tools/Dual Win\", _ => { });\n" +
            "        registry.RegisterCommand(\"dual.cmd\", \"Dual\", \"Dual Cmd\", string.Empty, _ => { });\n" +
            "        registry.RegisterMarkerInspector(\"DualMarker\", _ => false);\n" +
            "        registry.RegisterSceneGizmo(\"dual.gizmo\", _ => { });\n" +
            "        registry.RegisterAssetEditor(\".dual.json\", new EditorAssetEditorCallbacks { DisplayName = \"Dual\" });\n" +
            "        registry.RegisterAssetContextAction(\"dual.ctx\", \"Dual Ctx\", _ => true, (_, _) => { });\n" +
            "    }\n" +
            "\n" +
            "    public static void Unregister()\n" +
            "    {\n" +
            "    }\n" +
            "}\n" +
            "\n" +
            "public static class BadUnregisterPlugin\n" +
            "{\n" +
            "    public static void Register(EditorPluginRegistry registry)\n" +
            "    {\n" +
            "    }\n" +
            "\n" +
            "    public static int Unregister() => 42;\n" +
            "}\n";
    }

    // =========================================================================
    // 6. [I2] Shadow-Copy Cleanup on Dispose() & Helper DLL Naming Test
    // =========================================================================

    private static void TestShadowCopyCleanupAndHelperNaming()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("plugin_i2_shadow");

        try
        {
            // Verify exact host stem filtering does not skip user helpers prefixed with BringEditor. / BringEngine.
            Assert.True(!EditorPluginHost.ShouldSkipShadowCopyFile("BringEditor.CustomHelper.dll"), "User helper BringEditor.CustomHelper.dll must be shadow-copied");
            Assert.True(!EditorPluginHost.ShouldSkipShadowCopyFile("BringEngine.MyGameHelpers.dll"), "User helper BringEngine.MyGameHelpers.dll must be shadow-copied");
            Assert.True(EditorPluginHost.ShouldSkipShadowCopyFile("BringEditor.dll"), "Host BringEditor.dll skipped");
            Assert.True(EditorPluginHost.ShouldSkipShadowCopyFile("BringEditor.Sdk.dll"), "Host BringEditor.Sdk.dll skipped");
            Assert.True(EditorPluginHost.ShouldSkipShadowCopyFile("BringEngine.dll"), "Host BringEngine.dll skipped");

            string baseDir = AppContext.BaseDirectory;
            string sdkDll = Path.Combine(baseDir, "BringEditor.Sdk.dll");
            string engineDll = Path.Combine(baseDir, "BringEngine.dll");
            string imguiDll = Path.Combine(baseDir, "Hexa.NET.ImGui.dll");
            string hexaGenDll = Path.Combine(baseDir, "HexaGen.Runtime.dll");

            string projDir = Path.Combine(tempDir, "editor", "HelperPlugin");
            _ = WriteTestPluginProject(
                projDir,
                "Helper.Editor",
                sdkDll,
                engineDll,
                imguiDll,
                hexaGenDll,
                BuildSamplePluginSource());

            BringProjectData projData = BringProjectData.Default;
            projData.Name = FixedString64.From("ShadowCleanupTest");
            Assert.True(projData.TryAddEditorPlugin("editor/HelperPlugin/Helper.Editor.csproj"), "Add Helper.Editor.csproj");

            var console = new EditorConsoleLog();

            // Build once, place sibling BringEditor.CustomHelper.dll beside built output, then reload & Dispose()
            string shadowDirToCheck = RunShadowCopyAndDisposeCycle(tempDir, projDir, in projData, console);
            Assert.True(!string.IsNullOrEmpty(shadowDirToCheck), "Shadow directory path was captured");
            Assert.True(!Directory.Exists(shadowDirToCheck), $"Shadow directory '{shadowDirToCheck}' must be deleted on Dispose()");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "I2 shadow-copy cleanup test leaves 0 native bytes");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string RunShadowCopyAndDisposeCycle(
        string projectRoot,
        string projDir,
        in BringProjectData projData,
        EditorConsoleLog console)
    {
        using (var buildHost = new EditorPluginHost())
        {
            int built = buildHost.LoadForProject(projectRoot, in projData, hasProjectData: true, console: console, buildCsproj: true);
            Assert.Equal(1, built, "Initial plugin build succeeded");
        }

        string outDir = Path.Combine(projDir, "bin", "Debug", "net10.0");
        string helperDll = Path.Combine(outDir, "BringEditor.CustomHelper.dll");
        File.WriteAllBytes(helperDll, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

        string shadowDir;
        using (var host = new EditorPluginHost())
        {
            int active = host.LoadForProject(projectRoot, in projData, hasProjectData: true, console: console, buildCsproj: false);
            Assert.Equal(1, active, "Reloaded plugin with sibling helper DLL");
            shadowDir = Path.GetDirectoryName(host.LoadedPlugins[0].ShadowAssemblyPath) ?? string.Empty;
            Assert.True(Directory.Exists(shadowDir), "Shadow directory exists while plugin is loaded");
            Assert.True(
                File.Exists(Path.Combine(shadowDir, "BringEditor.CustomHelper.dll")),
                "BringEditor.CustomHelper.dll was shadow-copied into shadow directory");
        }

        return shadowDir;
    }

    // =========================================================================
    // 7. [I7] LevelWorkspace.ComputeDropWorldPosition Finite & 2D-t Guards
    // =========================================================================

    private static void TestLevelDropWorldPositionGuards()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var levelWs = new LevelWorkspace();

        // Degenerate zero-matrix camera must never return NaN/Infinity
        CameraData zeroCam = default;
        Vec3 z3 = levelWs.ComputeDropWorldPosition(in zeroCam, new Vector2(640f, 360f), Vector2.Zero, new Vector2(1280f, 720f), renderedIs2D: false);
        Vec3 z2 = levelWs.ComputeDropWorldPosition(in zeroCam, new Vector2(640f, 360f), Vector2.Zero, new Vector2(1280f, 720f), renderedIs2D: true);
        Assert.True(float.IsFinite(z3.X) && float.IsFinite(z3.Y) && float.IsFinite(z3.Z), "3D zero-matrix camera produces finite drop position");
        Assert.True(float.IsFinite(z2.X) && float.IsFinite(z2.Y) && float.IsFinite(z2.Z), "2D zero-matrix camera produces finite drop position");

        // Parallel 2D ray (rayDir.Z == 0)
        Vec3 p2 = LevelWorkspace.ComputeDropWorldPositionFromRay(
            new Vec3(4.5f, -2.25f, 8f),
            new Vec3(1f, 0f, 0f),
            renderedIs2D: true,
            orbitDist: 10f,
            fallbackTarget: Vec3.Zero,
            snapEnabled: false,
            snapTranslate: 1f);
        Assert.Near(4.5f, p2.X, 1e-4f, "Parallel 2D ray preserves X");
        Assert.Near(-2.25f, p2.Y, 1e-4f, "Parallel 2D ray preserves Y");
        Assert.Near(0f, p2.Z, 1e-4f, "Parallel 2D ray projects onto Z=0");

        // Extreme 2D |t| > 10000f falls back to (rayOrigin.X, rayOrigin.Y, 0)
        Vec3 ext2 = LevelWorkspace.ComputeDropWorldPositionFromRay(
            new Vec3(1.5f, 2.5f, 50f),
            new Vec3(1f, 0f, 1e-4f),
            renderedIs2D: true,
            orbitDist: 10f,
            fallbackTarget: Vec3.Zero,
            snapEnabled: false,
            snapTranslate: 1f);
        Assert.Near(1.5f, ext2.X, 1e-4f, "Extreme 2D t falls back to origin X");
        Assert.Near(2.5f, ext2.Y, 1e-4f, "Extreme 2D t falls back to origin Y");
        Assert.Near(0f, ext2.Z, 1e-4f, "Extreme 2D t clamps Z=0");

        // Parallel 3D ray (rayDir.Y == 0) uses bounded fallback distance
        Vec3 p3 = LevelWorkspace.ComputeDropWorldPositionFromRay(
            new Vec3(0f, 3f, 0f),
            new Vec3(0f, 0f, -1f),
            renderedIs2D: false,
            orbitDist: 10f,
            fallbackTarget: Vec3.Zero,
            snapEnabled: false,
            snapTranslate: 1f);
        Assert.Near(3f, p3.Y, 1e-4f, "Parallel 3D ray stays at ray height");
        Assert.Near(-6f, p3.Z, 1e-4f, "Parallel 3D ray places at clamped fallback distance");

        // Behind-camera negative t in 3D (ray pointing up from above Y=0)
        Vec3 neg3 = LevelWorkspace.ComputeDropWorldPositionFromRay(
            new Vec3(0f, 5f, 0f),
            new Vec3(0f, 1f, 0f),
            renderedIs2D: false,
            orbitDist: 10f,
            fallbackTarget: Vec3.Zero,
            snapEnabled: false,
            snapTranslate: 1f);
        Assert.True(float.IsFinite(neg3.Y) && neg3.Y > 5f, "Behind-camera negative t falls back in front of ray");

        // Non-finite NaN ray falls back cleanly to finite fallbackTarget
        Vec3 nanHit = LevelWorkspace.ComputeDropWorldPositionFromRay(
            new Vec3(float.NaN, 0f, 0f),
            new Vec3(0f, float.PositiveInfinity, 0f),
            renderedIs2D: false,
            orbitDist: 10f,
            fallbackTarget: new Vec3(7f, 0f, -3f),
            snapEnabled: false,
            snapTranslate: 1f);
        Assert.Near(7f, nanHit.X, 1e-4f, "NaN ray falls back to target X");
        Assert.Near(-3f, nanHit.Z, 1e-4f, "NaN ray falls back to target Z");

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "I7 drop world position test leaves 0 native bytes");
    }
}

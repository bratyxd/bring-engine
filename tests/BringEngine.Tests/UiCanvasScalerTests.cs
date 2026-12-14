using System;
using System.Text;
using BringEngine.Assets;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;

namespace BringEngine.Tests;

public static unsafe class UiCanvasScalerTests
{
    public static void RunAll()
    {
        Console.WriteLine("\n=== UI Canvas Scaler & Aspect-Mismatch Hit-Testing Tests ===");
        Assert.Run("AllScaleModesAndResolutions", &TestAllScaleModesAndResolutions);
        Assert.Run("LayoutJsonRoundTripAndLegacyFallback", &TestLayoutJsonRoundTripAndLegacyFallback);
        Assert.Run("CameraSyncOrthographicUiAndProjectionParity", &TestCameraSyncOrthographicUiAndProjectionParity);
        Assert.Run("AspectMismatchMouseHitTesting", &TestAspectMismatchMouseHitTesting);
        Assert.Run("UiStyleSliceScaleAndImageFit", &TestUiStyleSliceScaleAndImageFit);
        Assert.Run("ZeroGcAndZeroLeaksScalerLoop", &TestZeroGcAndZeroLeaksScalerLoop);
    }

    private static void TestAllScaleModesAndResolutions()
    {
        // 1. ConstantPixelSize: virtual always equals physical window
        UiSystem.ComputeScaledViewport(1920f, 1080f, 2100f, 1080f, UiScaleMode.ConstantPixelSize, 1f, out float vw, out float vh);
        Assert.Near(2100f, vw, 1e-3f, "ConstantPixelSize 2100x1080 width");
        Assert.Near(1080f, vh, 1e-3f, "ConstantPixelSize 2100x1080 height");

        UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, UiScaleMode.ConstantPixelSize, 1f, out vw, out vh);
        Assert.Near(1280f, vw, 1e-3f, "ConstantPixelSize 1280x800 width");
        Assert.Near(800f, vh, 1e-3f, "ConstantPixelSize 1280x800 height");

        UiSystem.ComputeScaledViewport(1920f, 1080f, 3840f, 2160f, UiScaleMode.ConstantPixelSize, 1f, out vw, out vh);
        Assert.Near(3840f, vw, 1e-3f, "ConstantPixelSize 3840x2160 width");
        Assert.Near(2160f, vh, 1e-3f, "ConstantPixelSize 3840x2160 height");

        // 2. Expand: s = min(winW/refW, winH/refH) -> full reference rect visible without cropping
        UiSystem.ComputeScaledViewport(1920f, 1080f, 2100f, 1080f, UiScaleMode.Expand, 1f, out vw, out vh);
        Assert.Near(2100f, vw, 1e-3f, "Expand ref 1920x1080 on 2100x1080 -> virtualW 2100");
        Assert.Near(1080f, vh, 1e-3f, "Expand ref 1920x1080 on 2100x1080 -> virtualH 1080");

        UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, UiScaleMode.Expand, 1f, out vw, out vh);
        Assert.Near(1920f, vw, 1e-3f, "Expand ref 1920x1080 on 1280x800 Steam Deck -> virtualW 1920");
        Assert.Near(1200f, vh, 1e-3f, "Expand ref 1920x1080 on 1280x800 Steam Deck -> virtualH 1200");

        UiSystem.ComputeScaledViewport(1920f, 1080f, 3840f, 2160f, UiScaleMode.Expand, 1f, out vw, out vh);
        Assert.Near(1920f, vw, 1e-3f, "Expand ref 1920x1080 on 3840x2160 4K -> virtualW 1920");
        Assert.Near(1080f, vh, 1e-3f, "Expand ref 1920x1080 on 3840x2160 4K -> virtualH 1080");

        UiSystem.ComputeScaledViewport(1280f, 720f, 2560f, 1080f, UiScaleMode.Expand, 1f, out vw, out vh);
        Assert.Near(2560f / 1.5f, vw, 1e-2f, "Expand ref 1280x720 on 2560x1080 ultrawide -> virtualW 1706.67");
        Assert.Near(720f, vh, 1e-3f, "Expand ref 1280x720 on 2560x1080 ultrawide -> virtualH 720");

        // 3. Shrink: s = max(winW/refW, winH/refH)
        UiSystem.ComputeScaledViewport(1920f, 1080f, 2100f, 1080f, UiScaleMode.Shrink, 1f, out vw, out vh);
        Assert.Near(1920f, vw, 1e-2f, "Shrink ref 1920x1080 on 2100x1080 -> virtualW 1920");
        Assert.Near(1080f / (2100f / 1920f), vh, 1e-2f, "Shrink ref 1920x1080 on 2100x1080 -> virtualH ~987.43");

        UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, UiScaleMode.Shrink, 1f, out vw, out vh);
        Assert.Near(1728f, vw, 1e-2f, "Shrink ref 1920x1080 on 1280x800 -> virtualW 1728");
        Assert.Near(1080f, vh, 1e-3f, "Shrink ref 1920x1080 on 1280x800 -> virtualH 1080");

        UiSystem.ComputeScaledViewport(1920f, 1080f, 3840f, 2160f, UiScaleMode.Shrink, 1f, out vw, out vh);
        Assert.Near(1920f, vw, 1e-3f, "Shrink ref 1920x1080 on 3840x2160 -> virtualW 1920");
        Assert.Near(1080f, vh, 1e-3f, "Shrink ref 1920x1080 on 3840x2160 -> virtualH 1080");

        // 4. MatchWidthOrHeight: log2 blend between scaleX (0) and scaleY (1)
        UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, UiScaleMode.MatchWidthOrHeight, 0f, out vw, out vh);
        Assert.Near(1920f, vw, 1e-3f, "Match=0 ref 1920x1080 on 1280x800 locks width to 1920");
        Assert.Near(1200f, vh, 1e-3f, "Match=0 ref 1920x1080 on 1280x800 yields height 1200");

        UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, UiScaleMode.MatchWidthOrHeight, 1f, out vw, out vh);
        Assert.Near(1728f, vw, 1e-2f, "Match=1 ref 1920x1080 on 1280x800 yields width 1728");
        Assert.Near(1080f, vh, 1e-3f, "Match=1 ref 1920x1080 on 1280x800 locks height to 1080");

        float expectedDeckMidScale = MathF.Pow(2f, 0.5f * (MathF.Log2(1280f / 1920f) + MathF.Log2(800f / 1080f)));
        UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, UiScaleMode.MatchWidthOrHeight, 0.5f, out vw, out vh);
        Assert.Near(1280f / expectedDeckMidScale, vw, 1e-2f, "Match=0.5 ref 1920x1080 on 1280x800 log2-balanced width");
        Assert.Near(800f / expectedDeckMidScale, vh, 1e-2f, "Match=0.5 ref 1920x1080 on 1280x800 log2-balanced height");
        Assert.Near(1280f / 800f, vw / vh, 1e-4f, "Match=0.5 preserves window aspect ratio");

        float expectedWideMidScale = MathF.Pow(2f, 0.5f * (MathF.Log2(2100f / 1920f) + MathF.Log2(1080f / 1080f)));
        UiSystem.ComputeScaledViewport(1920f, 1080f, 2100f, 1080f, UiScaleMode.MatchWidthOrHeight, 0.5f, out vw, out vh);
        Assert.Near(2100f / expectedWideMidScale, vw, 1e-2f, "Match=0.5 ref 1920x1080 on 2100x1080 log2-balanced width");
        Assert.Near(1080f / expectedWideMidScale, vh, 1e-2f, "Match=0.5 ref 1920x1080 on 2100x1080 log2-balanced height");

        UiSystem.ComputeScaledViewport(1920f, 1080f, 3840f, 2160f, UiScaleMode.MatchWidthOrHeight, 0.5f, out vw, out vh);
        Assert.Near(1920f, vw, 1e-2f, "Match=0.5 ref 1920x1080 on 3840x2160 -> 1920");
        Assert.Near(1080f, vh, 1e-2f, "Match=0.5 ref 1920x1080 on 3840x2160 -> 1080");

        // Clamping match outside [0..1] and NaN match fallback
        UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, UiScaleMode.MatchWidthOrHeight, -5f, out vw, out vh);
        Assert.Near(1920f, vw, 1e-3f, "Match < 0 clamps to 0 (width)");
        UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, UiScaleMode.MatchWidthOrHeight, 5f, out vw, out vh);
        Assert.Near(1080f, vh, 1e-3f, "Match > 1 clamps to 1 (height)");
        UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, UiScaleMode.MatchWidthOrHeight, float.NaN, out vw, out vh);
        Assert.Near(1080f, vh, 1e-3f, "NaN match falls back to default 1.0 (height)");

        // 5. UiLayoutAsset convenience overload
        UiLayoutAsset asset = new UiLayoutAsset
        {
            SchemaVersion = UiLayoutAsset.CurrentSchemaVersion,
            ReferenceWidth = 1920f,
            ReferenceHeight = 1080f,
            ScaleMode = UiScaleMode.Expand,
            ScaleMatch = 1f,
        };
        UiSystem.ComputeScaledViewport(in asset, 1280f, 800f, out vw, out vh);
        Assert.Near(1920f, vw, 1e-3f, "UiLayoutAsset overload Steam Deck width");
        Assert.Near(1200f, vh, 1e-3f, "UiLayoutAsset overload Steam Deck height");

        // 6. Guard invalid / non-finite / zero / negative inputs & unknown enum values
        UiSystem.ComputeScaledViewport(float.NaN, -10f, 0f, float.PositiveInfinity, UiScaleMode.Expand, float.NegativeInfinity, out vw, out vh);
        Assert.True(float.IsFinite(vw) && vw > 0f && float.IsFinite(vh) && vh > 0f, "Invalid inputs return finite positive virtual viewport");
        Assert.Near(1280f, vw, 1e-3f, "Invalid ref/window falls back to 1280");
        Assert.Near(720f, vh, 1e-3f, "Invalid ref/window falls back to 720");

        UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, (UiScaleMode)99, 0.5f, out vw, out vh);
        Assert.Near(1920f, vw, 1e-3f, "Unknown UiScaleMode falls back cleanly to Expand");
        Assert.Near(1200f, vh, 1e-3f, "Unknown UiScaleMode falls back cleanly to Expand height");
    }

    private static void TestLayoutJsonRoundTripAndLegacyFallback()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LinearArena arena = LinearArena.Create(256 * 1024);

        try
        {
            // 1. Legacy .ui.json without scaleMode / scaleMatch preserves 100% backward compatibility
            ReadOnlySpan<byte> legacyJson = """
            {
              "schemaVersion": 1,
              "name": "legacy_hud",
              "referenceWidth": 1920,
              "referenceHeight": 1080,
              "nodes": [
                {
                  "id": "root",
                  "name": "Root",
                  "parentIndex": -1,
                  "kind": "Container"
                }
              ]
            }
            """u8;

            Assert.True(UiLayoutSystem.TryLoadFromBytes(legacyJson, ref arena, out UiLayoutAsset legacy, out string legacyErr), $"Legacy JSON loads cleanly ({legacyErr})");
            Assert.Near(1920f, legacy.ReferenceWidth, 1e-3f, "Legacy ReferenceWidth preserved");
            Assert.Near(1080f, legacy.ReferenceHeight, 1e-3f, "Legacy ReferenceHeight preserved");
            Assert.Equal((byte)UiScaleMode.Expand, (byte)legacy.ScaleMode, "Legacy missing scaleMode defaults to Expand");
            Assert.Near(1f, legacy.ScaleMatch, 1e-4f, "Legacy missing scaleMatch defaults to 1.0");

            // 2. Round-trip all 4 UiScaleMode values and custom ScaleMatch
            UiScaleMode[] modes =
            {
                UiScaleMode.ConstantPixelSize,
                UiScaleMode.Expand,
                UiScaleMode.MatchWidthOrHeight,
                UiScaleMode.Shrink,
            };
            float[] matches = { 0f, 1f, 0.35f, 0.75f };

            for (int i = 0; i < modes.Length; i++)
            {
                UiLayoutAsset src = new UiLayoutAsset
                {
                    SchemaVersion = UiLayoutAsset.CurrentSchemaVersion,
                    Name = FixedString64.From($"scaler_{modes[i]}"),
                    ReferenceWidth = 1920f,
                    ReferenceHeight = 1080f,
                    ScaleMode = modes[i],
                    ScaleMatch = matches[i],
                    Nodes = legacy.Nodes,
                    NodeCount = legacy.NodeCount,
                };

                byte[] utf8 = UiLayoutSystem.SerializeToUtf8(in src, indented: true);
                Assert.True(UiLayoutSystem.TryLoadFromBytes(utf8, ref arena, out UiLayoutAsset roundTripped, out string rtErr), $"Round-trip {modes[i]} succeeded ({rtErr})");
                Assert.Equal((byte)modes[i], (byte)roundTripped.ScaleMode, $"Round-trip ScaleMode {modes[i]}");
                Assert.Near(matches[i], roundTripped.ScaleMatch, 1e-4f, $"Round-trip ScaleMatch {modes[i]}");
            }

            // 3. Numeric enum encoding, snake_case aliases, clamping, and null defaults
            ReadOnlySpan<byte> variantJson = """
            {
              "schemaVersion": 1,
              "name": "variant_hud",
              "referenceWidth": 1280,
              "referenceHeight": 720,
              "scaleMode": "match_width_or_height",
              "scaleMatch": 2.5,
              "nodes": []
            }
            """u8;
            Assert.True(UiLayoutSystem.TryLoadFromBytes(variantJson, ref arena, out UiLayoutAsset variant, out string varErr), $"Variant snake_case JSON loads ({varErr})");
            Assert.Equal((byte)UiScaleMode.MatchWidthOrHeight, (byte)variant.ScaleMode, "snake_case match_width_or_height parsed");
            Assert.Near(1f, variant.ScaleMatch, 1e-4f, "Out-of-range scaleMatch > 1 clamped to 1");

            ReadOnlySpan<byte> numericModeJson = """
            {
              "schemaVersion": 1,
              "name": "numeric_mode",
              "scaleMode": 3,
              "scaleMatch": -0.5,
              "nodes": []
            }
            """u8;
            Assert.True(UiLayoutSystem.TryLoadFromBytes(numericModeJson, ref arena, out UiLayoutAsset numericMode, out string numErr), $"Numeric scaleMode JSON loads ({numErr})");
            Assert.Equal((byte)UiScaleMode.Shrink, (byte)numericMode.ScaleMode, "Numeric scaleMode 3 parsed as Shrink");
            Assert.Near(0f, numericMode.ScaleMatch, 1e-4f, "Negative scaleMatch clamped to 0");

            ReadOnlySpan<byte> nullScaleJson = """
            {
              "schemaVersion": 1,
              "name": "null_scale",
              "scaleMode": null,
              "scaleMatch": null,
              "nodes": []
            }
            """u8;
            Assert.True(UiLayoutSystem.TryLoadFromBytes(nullScaleJson, ref arena, out UiLayoutAsset nullScale, out string nullErr), $"Null scaleMode/scaleMatch loads ({nullErr})");
            Assert.Equal((byte)UiScaleMode.Expand, (byte)nullScale.ScaleMode, "Null scaleMode defaults to Expand");
            Assert.Near(1f, nullScale.ScaleMatch, 1e-4f, "Null scaleMatch defaults to 1.0");

            // 4. Invalid scaleMode / scaleMatch fails cleanly and rolls back arena
            nuint usedBeforeError = arena.Offset;
            ReadOnlySpan<byte> badModeJson = """{"schemaVersion":1,"scaleMode":"StretchBad","nodes":[{"id":"a","kind":"Container"}]}"""u8;
            Assert.True(!UiLayoutSystem.TryLoadFromBytes(badModeJson, ref arena, out _, out string badModeErr), "Invalid scaleMode rejected");
            Assert.True(!string.IsNullOrEmpty(badModeErr), "Invalid scaleMode populates error");
            Assert.Equal((ulong)usedBeforeError, (ulong)arena.Offset, "Invalid scaleMode rolls back arena");

            ReadOnlySpan<byte> badMatchJson = """{"schemaVersion":1,"scaleMatch":"half","nodes":[{"id":"a","kind":"Container"}]}"""u8;
            Assert.True(!UiLayoutSystem.TryLoadFromBytes(badMatchJson, ref arena, out _, out string badMatchErr), "Invalid scaleMatch rejected");
            Assert.True(!string.IsNullOrEmpty(badMatchErr), "Invalid scaleMatch populates error");
            Assert.Equal((ulong)usedBeforeError, (ulong)arena.Offset, "Invalid scaleMatch rolls back arena");

            // 5. NaN ScaleMatch / invalid enum sanitized on SerializeToUtf8
            UiLayoutAsset dirtyAsset = new UiLayoutAsset
            {
                SchemaVersion = 1,
                Name = FixedString64.From("dirty"),
                ReferenceWidth = 1280f,
                ReferenceHeight = 720f,
                ScaleMode = (UiScaleMode)200,
                ScaleMatch = float.NaN,
                Nodes = null,
                NodeCount = 0,
            };
            byte[] dirtyBytes = UiLayoutSystem.SerializeToUtf8(in dirtyAsset, indented: false);
            string dirtyText = Encoding.UTF8.GetString(dirtyBytes);
            Assert.True(dirtyText.Contains("\"scaleMode\":\"Expand\"", StringComparison.Ordinal), "Invalid ScaleMode serialized as Expand");
            Assert.True(UiLayoutSystem.TryLoadFromBytes(dirtyBytes, ref arena, out UiLayoutAsset sanitized, out string sanErr), $"Sanitized dirty layout reloads ({sanErr})");
            Assert.Equal((byte)UiScaleMode.Expand, (byte)sanitized.ScaleMode, "Sanitized ScaleMode is Expand");
            Assert.Near(1f, sanitized.ScaleMatch, 1e-4f, "NaN ScaleMatch sanitized to 1.0");
        }
        finally
        {
            arena.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Layout JSON round-trip test zero native leaks");
    }

    private static void TestCameraSyncOrthographicUiAndProjectionParity()
    {
        NativeMemoryTracker.ResetStatsForTest();
        EngineAllocators alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);

        try
        {
            EngineWorld world = EngineWorld.Create(ref alloc.Persistent, 64, 16);
            CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f, depthOrder: 100, layerMask: 1u << 31);

            // Preserve custom Z coordinates on Position and LookTarget
            CameraData* camPtr = CameraSystem.TryGetPtr(in world.Cameras, camH);
            Assert.True(camPtr != null, "UI camera created");
            camPtr->Position = new Vec3(640f, 360f, 25f);
            camPtr->LookTarget = new Vec3(640f, 360f, -5f);

            // Sync to Expand scaled Steam Deck viewport (ref 1920x1080 on 1280x800 -> 1920x1200)
            UiSystem.ComputeScaledViewport(1920f, 1080f, 1280f, 800f, UiScaleMode.Expand, 1f, out float vw, out float vh);
            Assert.True(CameraSystem.SyncOrthographicUI(ref world.Cameras, camH, vw, vh), "SyncOrthographicUI returned true");

            Assert.True(CameraSystem.TryReadCamera(in world.Cameras, camH, out CameraData synced), "TryReadCamera succeeded");
            Assert.Near(1200f, synced.OrthoHeight, 1e-3f, "OrthoHeight updated to virtualHeight");
            Assert.Near(960f, synced.Position.X, 1e-3f, "Position.X updated to virtualWidth*0.5");
            Assert.Near(600f, synced.Position.Y, 1e-3f, "Position.Y updated to virtualHeight*0.5");
            Assert.Near(25f, synced.Position.Z, 1e-3f, "Position.Z preserved");
            Assert.Near(960f, synced.LookTarget.X, 1e-3f, "LookTarget.X updated to virtualWidth*0.5");
            Assert.Near(600f, synced.LookTarget.Y, 1e-3f, "LookTarget.Y updated to virtualHeight*0.5");
            Assert.Near(-5f, synced.LookTarget.Z, 1e-3f, "LookTarget.Z preserved");

            // Update matrices for 1280x800 window and verify WorldToScreen maps virtual corners to exact window corners
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 800f);
            Assert.True(CameraSystem.TryReadCamera(in world.Cameras, camH, out synced), "TryReadCamera after UpdateAll");

            Assert.True(CameraSystem.WorldToScreen(in synced, new Vec3(0f, 0f, 0f), 1280f, 800f, out Vec3 blScreen), "Bottom-left projects");
            Assert.Near(0f, blScreen.X, 0.05f, "Virtual (0,0) maps to window X=0");
            Assert.Near(800f, blScreen.Y, 0.05f, "Virtual (0,0) maps to window Y=800");

            Assert.True(CameraSystem.WorldToScreen(in synced, new Vec3(vw, vh, 0f), 1280f, 800f, out Vec3 trScreen), "Top-right projects");
            Assert.Near(1280f, trScreen.X, 0.05f, "Virtual (vw,vh) maps to window X=1280");
            Assert.Near(0f, trScreen.Y, 0.05f, "Virtual (vw,vh) maps to window Y=0");

            Assert.True(CameraSystem.WorldToScreen(in synced, new Vec3(vw * 0.5f, vh * 0.5f, 0f), 1280f, 800f, out Vec3 centerScreen), "Center projects");
            Assert.Near(640f, centerScreen.X, 0.05f, "Virtual center maps to window X=640");
            Assert.Near(400f, centerScreen.Y, 0.05f, "Virtual center maps to window Y=400");

            // Invalid dimensions fall back safely; invalid/destroyed handles return false
            Assert.True(CameraSystem.SyncOrthographicUI(ref world.Cameras, camH, float.NaN, -5f), "SyncOrthographicUI guards NaN/negative");
            Assert.True(CameraSystem.TryReadCamera(in world.Cameras, camH, out synced), "Read after fallback sync");
            Assert.Near(720f, synced.OrthoHeight, 1e-3f, "Fallback OrthoHeight == 720");
            Assert.Near(640f, synced.Position.X, 1e-3f, "Fallback Position.X == 640");
            Assert.Near(360f, synced.Position.Y, 1e-3f, "Fallback Position.Y == 360");

            Assert.True(!CameraSystem.SyncOrthographicUI(ref world.Cameras, CameraHandle.Invalid, 1920f, 1080f), "Invalid handle returns false");
            CameraSystem.Destroy(ref world.Cameras, camH);
            Assert.True(!CameraSystem.SyncOrthographicUI(ref world.Cameras, camH, 1920f, 1080f), "Destroyed handle returns false");
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Camera SyncOrthographicUI test zero native leaks");
    }

    private static void TestAspectMismatchMouseHitTesting()
    {
        NativeMemoryTracker.ResetStatsForTest();
        EngineAllocators alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);

        try
        {
            EngineWorld world = EngineWorld.Create(ref alloc.Persistent, 256, 32);
            UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);
            CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);

            UiStyle blBtn = UiStyle.DefaultButton(FontHandle.Invalid);
            blBtn.Width = UiSize.Fixed(120f);
            blBtn.Height = UiSize.Fixed(50f);
            blBtn.Anchor = UiAnchor.BottomLeft;

            UiStyle brBtn = UiStyle.DefaultButton(FontHandle.Invalid);
            brBtn.Width = UiSize.Fixed(120f);
            brBtn.Height = UiSize.Fixed(50f);
            brBtn.Anchor = UiAnchor.BottomRight;

            StringId idLeft = StringId.Hash("btn_left");
            StringId idRight = StringId.Hash("btn_right");

            void StepFixedUi(in InputState inp, float vpW, float vpH, float winW, float winH, out bool leftClicked, out bool rightClicked)
            {
                UiSystem.BeginFrame(ref ui, in inp, vpW, vpH, 1f / 60f, winW, winH);
                leftClicked = UiSystem.Button(ref ui, idLeft, "Left", in blBtn, in world.Assets);
                rightClicked = UiSystem.Button(ref ui, idRight, "Right", in brBtn, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in inp);
            }

            // Case A: Wider window (2100x1080) showing a fixed 1280x720 virtual UI camera
            // visibleW = 720 * (2100 / 1080) = 1400, xOrigin = (1280 - 1400) * 0.5 = -60
            const float WideWinW = 2100f;
            const float WideWinH = 1080f;
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, WideWinW, WideWinH);
            Assert.True(CameraSystem.TryReadCamera(in world.Cameras, camH, out CameraData wideCam), "Read wide camera");

            InputState input = default;
            StepFixedUi(in input, 1280f, 720f, WideWinW, WideWinH, out _, out _);

            Assert.True(UiSystem.TryGetNodeRect(in ui, idLeft, out Vec4 leftRect), "Left button rect resolved");
            Assert.True(UiSystem.TryGetNodeRect(in ui, idRight, out Vec4 rightRect), "Right button rect resolved");

            // Project left button center (60, 25) through the real orthographic UI camera to get exact screen pixel
            Vec3 leftCenterWorld = new Vec3(leftRect.X + leftRect.Z * 0.5f, leftRect.Y + leftRect.W * 0.5f, 0f);
            Assert.True(CameraSystem.WorldToScreen(in wideCam, leftCenterWorld, WideWinW, WideWinH, out Vec3 leftScreen), "Project left button");
            Assert.Near(180f, leftScreen.X, 0.1f, "Left button center projects to screenX=180 on 2100x1080");

            // Press & release at projected screen pixel -> must map back to exact (60, 25) and click btn_left
            input.BeginFrame();
            input.MouseX = leftScreen.X;
            input.MouseY = leftScreen.Y;
            input.MouseButtonsDown = 1u;
            StepFixedUi(in input, 1280f, 720f, WideWinW, WideWinH, out _, out _);
            Assert.Near(leftCenterWorld.X, ui.MouseUiPos.X, 0.05f, "MouseUiPos.X matches projected left button X");
            Assert.Near(leftCenterWorld.Y, ui.MouseUiPos.Y, 0.05f, "MouseUiPos.Y matches projected left button Y");
            Assert.Equal(idLeft, ui.HoveredId, "Mouse at projected left button hovers btn_left");

            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            StepFixedUi(in input, 1280f, 720f, WideWinW, WideWinH, out bool leftClick, out _);
            Assert.True(leftClick, "Clicking projected left button activates it on wider aspect window");

            // Project right button center (1220, 25) -> screenX = 1920 -> click hits btn_right
            Vec3 rightCenterWorld = new Vec3(rightRect.X + rightRect.Z * 0.5f, rightRect.Y + rightRect.W * 0.5f, 0f);
            Assert.True(CameraSystem.WorldToScreen(in wideCam, rightCenterWorld, WideWinW, WideWinH, out Vec3 rightScreen), "Project right button");
            Assert.Near(1920f, rightScreen.X, 0.1f, "Right button center projects to screenX=1920 on 2100x1080");

            input.BeginFrame();
            input.MouseX = rightScreen.X;
            input.MouseY = rightScreen.Y;
            input.MouseButtonsDown = 1u;
            StepFixedUi(in input, 1280f, 720f, WideWinW, WideWinH, out _, out _);
            Assert.Near(rightCenterWorld.X, ui.MouseUiPos.X, 0.05f, "MouseUiPos.X matches projected right button X");
            Assert.Equal(idRight, ui.HoveredId, "Mouse at projected right button hovers btn_right");

            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            StepFixedUi(in input, 1280f, 720f, WideWinW, WideWinH, out _, out bool rightClick);
            Assert.True(rightClick, "Clicking projected right button activates it on wider aspect window");

            // Clicking in left margin (screenX = 10 -> uiX = -53.33, outside [0..120]) MUST NOT hit btn_left
            input.BeginFrame();
            input.MouseX = 10f;
            input.MouseY = leftScreen.Y;
            input.MouseButtonsDown = 0u;
            StepFixedUi(in input, 1280f, 720f, WideWinW, WideWinH, out _, out _);
            Assert.True(ui.MouseUiPos.X < 0f, "Left margin maps to negative virtual UI X");
            Assert.Equal(StringId.Empty, ui.HoveredId, "Left margin does not falsely hover btn_left");

            // Clicking in right margin (screenX = 2050 -> uiX = 1306.67, outside [1160..1280]) MUST NOT hit btn_right
            input.BeginFrame();
            input.MouseX = 2050f;
            input.MouseY = rightScreen.Y;
            StepFixedUi(in input, 1280f, 720f, WideWinW, WideWinH, out _, out _);
            Assert.True(ui.MouseUiPos.X > 1280f, "Right margin maps past virtualWidth");
            Assert.Equal(StringId.Empty, ui.HoveredId, "Right margin does not falsely hover btn_right");

            // Case B: Narrower window (1280x800) showing a fixed 1280x720 virtual UI camera
            // visibleW = 720 * (1280 / 800) = 1152, xOrigin = (1280 - 1152) * 0.5 = 64
            const float NarrowWinW = 1280f;
            const float NarrowWinH = 800f;
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, NarrowWinW, NarrowWinH);
            Assert.True(CameraSystem.TryReadCamera(in world.Cameras, camH, out CameraData narrowCam), "Read narrow camera");

            // Point at UI x=100 (inside btn_left [0..120]) -> projected screenX = ((100 - 64)/1152)*1280 = 40
            Assert.True(CameraSystem.WorldToScreen(in narrowCam, new Vec3(100f, 25f, 0f), NarrowWinW, NarrowWinH, out Vec3 narrowScreen), "Project narrow point");
            Assert.Near(40f, narrowScreen.X, 0.1f, "Virtual x=100 projects to screenX=40 on 1280x800");

            input.BeginFrame();
            input.MouseX = narrowScreen.X;
            input.MouseY = narrowScreen.Y;
            StepFixedUi(in input, 1280f, 720f, NarrowWinW, NarrowWinH, out _, out _);
            Assert.Near(100f, ui.MouseUiPos.X, 0.05f, "Narrow aspect MouseUiPos.X matches projected virtual X");
            Assert.Equal(idLeft, ui.HoveredId, "Narrow aspect mouse hovers btn_left accurately");

            // Case C: Full scaled pipeline (ComputeScaledViewport + SyncOrthographicUI + BeginFrame) on 2100x1080
            UiSystem.ComputeScaledViewport(1920f, 1080f, WideWinW, WideWinH, UiScaleMode.Expand, 1f, out float scaledW, out float scaledH);
            CameraSystem.SyncOrthographicUI(ref world.Cameras, camH, scaledW, scaledH);
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, WideWinW, WideWinH);
            Assert.True(CameraSystem.TryReadCamera(in world.Cameras, camH, out CameraData scaledCam), "Read scaled camera");

            input.BeginFrame();
            input.MouseX = -1000f;
            input.MouseY = -1000f;
            StepFixedUi(in input, scaledW, scaledH, WideWinW, WideWinH, out _, out _);
            Assert.True(UiSystem.TryGetNodeRect(in ui, idRight, out Vec4 scaledRightRect), "Scaled right button rect resolved");
            Assert.Near(2100f - 120f, scaledRightRect.X, 0.1f, "BottomRight button anchors flush to expanded 2100px right edge");

            Vec3 scaledRightCenter = new Vec3(scaledRightRect.X + scaledRightRect.Z * 0.5f, scaledRightRect.Y + scaledRightRect.W * 0.5f, 0f);
            Assert.True(CameraSystem.WorldToScreen(in scaledCam, scaledRightCenter, WideWinW, WideWinH, out Vec3 scaledScreen), "Project scaled right button");

            input.BeginFrame();
            input.MouseX = scaledScreen.X;
            input.MouseY = scaledScreen.Y;
            input.MouseButtonsDown = 1u;
            StepFixedUi(in input, scaledW, scaledH, WideWinW, WideWinH, out _, out _);
            Assert.Equal(idRight, ui.HoveredId, "Scaled pipeline hovers right-edge anchored button");

            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            StepFixedUi(in input, scaledW, scaledH, WideWinW, WideWinH, out _, out bool scaledRightClick);
            Assert.True(scaledRightClick, "Scaled pipeline clicks right-edge anchored button cleanly");
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Aspect-mismatch hit-testing test zero native leaks");
    }

    private static void TestUiStyleSliceScaleAndImageFit()
    {
        NativeMemoryTracker.ResetStatsForTest();
        EngineAllocators alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        LinearArena bundleArena = LinearArena.Create(1 * 1024 * 1024);
        LinearArena layoutArena = LinearArena.Create(256 * 1024);

        try
        {
            EngineWorld world = EngineWorld.Create(ref alloc.Persistent, 256, 32);
            BundleId bundle = BundleId.Create(1, 1);
            TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundle, StringId.Hash("slice_white"));
            SceneId uiScene = SceneId.Create(1, 1);
            UiContext ui = UiContext.Create(ref alloc.Persistent, white);

            SpriteRegionData slicedRegion = new SpriteRegionData
            {
                Name = StringId.Hash("hd_panel"),
                AtlasTexture = white,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(128f, 64f),
                SliceBorders = new Vec4(24f, 24f, 24f, 24f),
                Valid = 1,
            };
            AssetSystem.RegisterSpriteRegion(ref world.Assets, slicedRegion);

            // 1. UiStyle.DefaultContainer sets SliceScale = 1f; JSON round-trip preserves sliceScale and legacy omits default to 1f
            Assert.Near(1f, UiStyle.DefaultContainer().SliceScale, 1e-4f, "DefaultContainer SliceScale == 1");
            Assert.Near(1f, UiStyle.DefaultPanel().SliceScale, 1e-4f, "DefaultPanel SliceScale == 1");

            ReadOnlySpan<byte> sliceJson = """
            {
              "schemaVersion": 1,
              "name": "slice_scale_test",
              "root": {
                "id": "root_panel",
                "kind": "Container",
                "atlasRegion": "hd_panel",
                "style": {
                  "direction": "Column",
                  "width": "320px",
                  "height": "120px",
                  "sliceScale": 0.5,
                  "backgroundColor": [1, 1, 1, 1]
                },
                "children": [
                  {
                    "id": "fit_min_img",
                    "kind": "Image",
                    "atlasRegion": "hd_panel",
                    "style": {
                      "width": { "mode": "Fit", "value": 40 },
                      "height": { "mode": "Fit", "value": 80 },
                      "sliceScale": 0.35
                    }
                  },
                  {
                    "id": "legacy_panel",
                    "kind": "Container",
                    "style": {
                      "width": "100px",
                      "height": "30px",
                      "backgroundColor": [0.2, 0.3, 0.4, 1]
                    }
                  }
                ]
              }
            }
            """u8;

            Assert.True(UiLayoutSystem.TryLoadFromBytes(sliceJson, ref layoutArena, out UiLayoutAsset loaded, out string loadErr), $"SliceScale JSON loaded ({loadErr})");
            Assert.Near(0.5f, loaded.Nodes[0].Style.SliceScale, 1e-4f, "Root sliceScale parsed");
            Assert.Near(0.35f, loaded.Nodes[1].Style.SliceScale, 1e-4f, "Image sliceScale parsed");
            Assert.Near(1f, loaded.Nodes[2].Style.SliceScale, 1e-4f, "Omitted sliceScale defaults to 1.0");

            byte[] reserialized = UiLayoutSystem.SerializeToUtf8(in loaded, indented: false);
            Assert.True(UiLayoutSystem.TryLoadFromBytes(reserialized, ref layoutArena, out UiLayoutAsset rtLoaded, out string rtErr), $"SliceScale round-trip loaded ({rtErr})");
            Assert.Near(0.5f, rtLoaded.Nodes[0].Style.SliceScale, 1e-4f, "Root sliceScale round-tripped");
            Assert.Near(0.35f, rtLoaded.Nodes[1].Style.SliceScale, 1e-4f, "Image sliceScale round-tripped");
            Assert.Near(1f, rtLoaded.Nodes[2].Style.SliceScale, 1e-4f, "Default sliceScale round-tripped");

            // 2. Render & SyncToWorld: Image Fit(minPixels) takes max(minPixels, region.PixelSize), and SpriteData.SliceScale matches style
            UiLayoutState state = UiLayoutSystem.CreateState(ref alloc.Persistent, in rtLoaded);
            InputState input = default;
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in rtLoaded, ref state, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);

            Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("fit_min_img"), out Vec4 imgRect), "fit_min_img resolved");
            Assert.Near(128f, imgRect.Z, 0.1f, "Image Fit(min=40) with 128px region uses max(40, 128) = 128");
            Assert.Near(80f, imgRect.W, 0.1f, "Image Fit(min=80) with 64px region uses max(80, 64) = 80");

            Assert.True(world.RenderComponents.SpriteCount >= 3, "At least 3 sprites synced");
            Assert.Equal((byte)SpriteDrawMode.Sliced, (byte)world.RenderComponents.Sprites[0].DrawMode, "Root container emits Sliced sprite");
            Assert.Near(0.5f, world.RenderComponents.Sprites[0].SliceScale, 1e-4f, "Root container propagates SliceScale=0.5");
            Assert.Equal((byte)SpriteDrawMode.Sliced, (byte)world.RenderComponents.Sprites[1].DrawMode, "Image emits Sliced sprite");
            Assert.Near(0.35f, world.RenderComponents.Sprites[1].SliceScale, 1e-4f, "Image propagates SliceScale=0.35");

            // 3. Recycled pool slot switched from sliced sprite to solid white resets SourcePixelSize and SliceScale
            UiStyle solidPanel = UiStyle.DefaultPanel(ColorF.White);
            solidPanel.Width = UiSize.Fixed(200f);
            solidPanel.Height = UiSize.Fixed(60f);
            solidPanel.SliceScale = 0.25f;

            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.Panel(ref ui, StringId.Hash("solid_reuse"), in solidPanel);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);

            SpriteData* reused = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[0]);
            Assert.True(reused != null, "Reused sprite pool slot 0 valid");
            Assert.Equal((byte)SpriteDrawMode.Simple, (byte)reused->DrawMode, "Reused solid slot DrawMode reset to Simple");
            Assert.Near(0f, reused->SourcePixelSize.X, 1e-4f, "Reused solid slot SourcePixelSize.X reset to 0");
            Assert.Near(0f, reused->SourcePixelSize.Y, 1e-4f, "Reused solid slot SourcePixelSize.Y reset to 0");
            Assert.Near(1f, reused->SliceScale, 1e-4f, "Reused solid slot SliceScale reset to 1.0");

            // 4. Non-positive sliceScale normalizes to 1f on load; invalid sliceScale fails with arena rollback
            ReadOnlySpan<byte> nonPosSliceJson = """
            {
              "schemaVersion": 1,
              "name": "non_positive_slice",
              "nodes": [
                {
                  "id": "zero_slice",
                  "kind": "Container",
                  "parentIndex": -1,
                  "style": { "sliceScale": 0 }
                },
                {
                  "id": "neg_slice",
                  "kind": "Container",
                  "parentIndex": -1,
                  "style": { "sliceScale": -2.5 }
                },
                {
                  "id": "null_slice",
                  "kind": "Container",
                  "parentIndex": -1,
                  "style": { "sliceScale": null }
                }
              ]
            }
            """u8;
            Assert.True(UiLayoutSystem.TryLoadFromBytes(nonPosSliceJson, ref layoutArena, out UiLayoutAsset nonPosLoaded, out string nonPosErr), $"Non-positive sliceScale JSON loaded ({nonPosErr})");
            Assert.Near(1f, nonPosLoaded.Nodes[0].Style.SliceScale, 1e-4f, "sliceScale 0 normalizes to 1f");
            Assert.Near(1f, nonPosLoaded.Nodes[1].Style.SliceScale, 1e-4f, "sliceScale -2.5 normalizes to 1f");
            Assert.Near(1f, nonPosLoaded.Nodes[2].Style.SliceScale, 1e-4f, "sliceScale null normalizes to 1f");

            nuint usedBeforeBadSlice = layoutArena.Offset;
            ReadOnlySpan<byte> badSliceJson = """{"schemaVersion":1,"nodes":[{"id":"bad","kind":"Container","style":{"sliceScale":"bad"}}]}"""u8;
            Assert.True(!UiLayoutSystem.TryLoadFromBytes(badSliceJson, ref layoutArena, out _, out string badSliceErr), "Invalid sliceScale string rejected");
            Assert.True(!string.IsNullOrEmpty(badSliceErr), "Invalid sliceScale string populates error");
            Assert.Equal((ulong)usedBeforeBadSlice, (ulong)layoutArena.Offset, "Invalid sliceScale string rolls back arena");

            // 5. Non-finite SliceBorders (e.g. PositiveInfinity) emit SpriteDrawMode.Simple in UiSystem.EmitPooledSprite
            SpriteRegionData nonFiniteBorderRegion = new SpriteRegionData
            {
                Name = StringId.Hash("inf_border_panel"),
                AtlasTexture = white,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(128f, 64f),
                SliceBorders = new Vec4(float.PositiveInfinity, float.NaN, float.NegativeInfinity, 0f),
                Valid = 1,
            };
            UiStyle infStyle = UiStyle.DefaultPanel(ColorF.White);
            infStyle.Width = UiSize.Fixed(200f);
            infStyle.Height = UiSize.Fixed(60f);
            infStyle.BackgroundRegion = nonFiniteBorderRegion;

            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.Panel(ref ui, StringId.Hash("inf_border_node"), in infStyle);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);

            SpriteData* infSprite = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[0]);
            Assert.True(infSprite != null, "Non-finite border sprite pool slot 0 valid");
            Assert.Equal((byte)SpriteDrawMode.Simple, (byte)infSprite->DrawMode, "PositiveInfinity SliceBorders emits SpriteDrawMode.Simple");

            UiSystem.ClearWorldPool(ref ui, ref world);
            AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        }
        finally
        {
            layoutArena.Dispose();
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "SliceScale and Image Fit test zero native leaks");
    }

    private static void TestZeroGcAndZeroLeaksScalerLoop()
    {
        NativeMemoryTracker.ResetStatsForTest();
        EngineAllocators alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        LinearArena bundleArena = LinearArena.Create(1 * 1024 * 1024);
        LinearArena layoutArena = LinearArena.Create(256 * 1024);

        try
        {
            EngineWorld world = EngineWorld.Create(ref alloc.Persistent, 256, 32);
            BundleId bundle = BundleId.Create(1, 1);
            TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundle, StringId.Hash("scaler_white"));
            SceneId uiScene = SceneId.Create(1, 1);
            CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1920f, 1080f, ownerScene: uiScene);
            UiContext ui = UiContext.Create(ref alloc.Persistent, white);

            ReadOnlySpan<byte> layoutJson = """
            {
              "schemaVersion": 1,
              "name": "zero_gc_scaler",
              "referenceWidth": 1920,
              "referenceHeight": 1080,
              "scaleMode": "MatchWidthOrHeight",
              "scaleMatch": 0.5,
              "root": {
                "id": "card",
                "kind": "Container",
                "style": {
                  "direction": "Column",
                  "anchor": "Center",
                  "width": "400px",
                  "height": "120px",
                  "backgroundColor": [0.1, 0.14, 0.22, 0.95]
                },
                "children": [
                  {
                    "id": "action_btn",
                    "kind": "Button",
                    "text": "GO",
                    "style": { "width": "180px", "height": "44px" }
                  }
                ]
              }
            }
            """u8;

            Assert.True(UiLayoutSystem.TryLoadFromBytes(layoutJson, ref layoutArena, out UiLayoutAsset layout, out string err), $"Zero-GC scaler layout loaded ({err})");
            UiLayoutState state = UiLayoutSystem.CreateState(ref alloc.Persistent, in layout);
            InputState input = default;

            float[] winWidths = { 1280f, 2100f, 1280f, 3840f };
            float[] winHeights = { 720f, 1080f, 800f, 2160f };

            void RunScalerFrame(int step)
            {
                float winW = winWidths[step & 3];
                float winH = winHeights[step & 3];
                UiSystem.ComputeScaledViewport(in layout, winW, winH, out float vw, out float vh);
                CameraSystem.SyncOrthographicUI(ref world.Cameras, camH, vw, vh);
                UiSystem.BeginFrame(ref ui, in input, vw, vh, 1f / 60f, winW, winH);
                UiLayoutSystem.Render(ref ui, in layout, ref state, in input, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in input);
                UiSystem.SyncToWorld(ref ui, ref world, uiScene);
                CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, winW, winH);
            }

            // Warmup JIT & pooled entities
            for (int w = 0; w < 4; w++)
            {
                RunScalerFrame(w);
            }

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 60; f++)
            {
                RunScalerFrame(f);
            }

            long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
            Assert.Equal(0L, gcDelta, "60 frames of ComputeScaledViewport + SyncOrthographicUI + UiLayoutSystem allocate 0 GC bytes");

            UiSystem.ClearWorldPool(ref ui, ref world);
            AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        }
        finally
        {
            layoutArena.Dispose();
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero-GC scaler loop zero native leaks");
    }
}

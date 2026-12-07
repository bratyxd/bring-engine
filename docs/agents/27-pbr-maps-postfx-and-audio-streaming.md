# Agent Guide 27 — 3D PBR Texture Maps, Post-FX Pipeline & Streaming Audio

This guide covers three production-polish subsystems added to Bring Engine:
1. **Optional 3D PBR Texture Maps** (`Normal`, `MetallicRoughness`, `Occlusion`, `Emissive`) with Cook-Torrance GGX shading.
2. **HDR + Bloom + Tone-Mapping & Custom Fullscreen Post-FX Hook** (`PostFxSettings` + `ShaderVertexLayout.FullscreenPostFx`).
3. **OGG Vorbis & Chunked WAV Audio Streaming + 3D Spatial Mixing** (`AudioStreamHandle` + `AudioSystem.ComputeSpatialMix`).

---

## 1. Optional 3D PBR Texture Maps (`MaterialAssetData` + `GltfLoader` + `pbr_mesh.hlsl`)

`MaterialAssetData` supports four optional PBR maps alongside `BaseColorTexture`. Any unset (`TextureHandle.Invalid`) map automatically binds a safe GPU fallback (`DefaultFlatNormalTexture` `(128,128,255)` for normals; `DefaultWhiteTexture` `(255,255,255)` for metallic-roughness, occlusion, and emissive), so existing single-texture materials work identically with zero changes.

```csharp
MaterialHandle mat = AssetSystem.RegisterMaterial(ref world.Assets, new MaterialAssetData
{
    OwnerBundle = bundle,
    Name = StringId.Hash("armored_wall"),
    BaseColorFactor = ColorF.White,
    BaseColorTexture = albedoTex,
    NormalTexture = normalTex,                       // Linear tangent-space RGB (glTF/OpenGL +G = up)
    NormalScale = 1.0f,                              // <= 0 defaults to 1.0
    MetallicRoughnessTexture = metallicRoughnessTex, // Linear glTF convention: G = Roughness, B = Metallic
    MetallicFactor = 1.0f,
    RoughnessFactor = 1.0f,
    OcclusionTexture = aoTex,                        // Linear: R = Ambient Occlusion
    OcclusionStrength = 0.85f,                       // <= 0 defaults to 1.0 when OcclusionTexture is set
    EmissiveTexture = emissiveTex,                   // Multiplied by EmissiveFactor (values > 1.0 bloom in HDR!)
    EmissiveFactor = new Vec3(2.0f, 1.2f, 0.3f),
});
```

### glTF 2.0 & `BringPacker` Auto-Wiring
- `GltfLoader` automatically parses `normalTexture` (`index`, `scale`), `pbrMetallicRoughness.metallicRoughnessTexture`, `occlusionTexture` (`index`, `strength`), and `emissiveTexture`, setting `Srgb = 0` for linear data maps (`normal`, `metallicRoughness`, `occlusion`) and `Srgb = 1` for color maps (`baseColor`, `emissive`).
- `PackCompressionSystem.BuildSelfContainedGlbFromFile` and `RecompressGlbEmbeddedTextures` inspect the glTF material table before encoding BRTX blocks so linear PBR maps keep `Srgb = 0` inside `.bpack` bundles.
- `pbr_mesh.hlsl` uses **Cook-Torrance GGX** specular shading + screen-space cotangent-frame normal mapping (`ddx`/`ddy`) + 6 fragment samplers (`s0/t0`..`s5/t5`). Custom 3D shaders declaring 0, 1, or 2 fragment samplers (such as `hologram_energy.hlsl`) remain 100% backwards-compatible.

---

## 2. Post-FX Pipeline Hook (`PostFxSettings` + `ShaderVertexLayout.FullscreenPostFx`)

Pass a `PostFxSettings` struct to `BatchRenderer.ExtractRenderPacket` (2-thread pipeline) or `BatchRenderer.RenderFrame` (single-threaded/offscreen). When `Enabled == 0` (`PostFxSettings.Disabled`, the default), there is **zero extra render-pass overhead**.

```csharp
PostFxSettings postFx = PostFxSettings.Default;
postFx.ToneMap = ToneMapMode.Aces; // Aces, Reinhard, or None
postFx.Exposure = 1.05f;
postFx.BloomEnabled = 1;
postFx.BloomThreshold = 1.0f;      // HDR values > 1.0 (e.g., EmissiveFactor = (3, 1.5, 0.5)) glow cleanly!
postFx.BloomSoftKnee = 0.5f;
postFx.BloomIntensity = 0.35f;
postFx.BloomBlurPasses = 2;        // Separable H+V Gaussian blur iterations (1..6)
postFx.VignetteIntensity = 0.15f;
postFx.Saturation = 1.05f;
postFx.Contrast = 1.0f;
postFx.UiCameraDepthCutoff = 50;   // Cameras with DepthOrder >= 50 bypass Post-FX and stay razor-sharp!

// 2-thread LogicCallback:
BatchRenderer.ExtractRenderPacket(in shaders, in world, in lighting, in postFx, ref alloc.Frame, ref alloc.Scratch, out packet);
```

### Render Flow When `PostFxSettings.Enabled == 1`
1. **Scene HDR Pass**: Cameras with `DepthOrder < UiCameraDepthCutoff` render into `SceneHdrTexture` (`R16G16B16A16Float` when supported, swapchain fallback otherwise) using automatically matched HDR pipeline variants; `pbr_mesh.hlsl` keeps linear HDR values unclamped.
2. **Half-Res Bloom**: Soft-knee 4-tap downsample bright-pass (`postfx_bloom_extract.hlsl`) + `BloomBlurPasses` separable 9-tap Gaussian H+V blur passes (`postfx_blur.hlsl`).
3. **Composite / Custom Post-FX Pass**: Runs `postfx_composite.hlsl` — or your custom `PostFxSettings.CustomShader` — into `SceneColorTexture` (`SwapchainFormat`).
4. **Crisp UI/HUD Pass**: Cameras with `DepthOrder >= UiCameraDepthCutoff` (like `CreateOrthographicUI` at `DepthOrder = 100` and `ProfilerOverlay`) render directly on top of `SceneColorTexture` with zero bloom bleed or vignette distortion.

### Writing a Custom Fullscreen Post-FX Shader
Compile any HLSL shader with `ShaderVertexLayout.FullscreenPostFx` (0 vertex buffers, 3-vertex fullscreen triangle via `SV_VertexID`) and assign it to `postFx.CustomShader`:

```csharp
ShaderHandle retroShader = ShaderSystem.CompileFromFile(
    ref *gpu,
    "Assets/Shaders/my_postfx.hlsl",
    "my_postfx",
    ShaderVertexLayout.FullscreenPostFx,
    SDL.GPUCullMode.None);

postFx.CustomShader = retroShader;
postFx.CustomParams0 = new Vec4(scanlineStrength, chromaticAberration, 0f, 0f);
```

Your custom fragment shader can bind 1 sampler (`s0/t0` = `SceneHdrTexture`) or 2 samplers (`s0/t0` = `SceneHdrTexture`, `s1/t1` = `BloomTexture`), and reads `cbuffer PostFxUniforms : register(b0, space3)` (`ExposureGammaBloom`, `ColorGradeVignette`, `ScreenTime`, `CustomParams0`, `CustomParams1`).

---

## 3. Streaming Audio (OGG Vorbis & WAV) + 3D Spatial Mix (`AudioSystem`)

For multi-minute music tracks, ambient beds, and voice-over lines, stream directly via `AudioStreamHandle` instead of decoding the entire track into RAM. A dedicated quarantined decoder thread (`BringEngine.AudioStreamDecoder`) decodes **OGG Vorbis** (pure-C# MIT `NVorbis`, zero extra native binaries) and **chunked WAV** (8/16/24/32-bit PCM & IEEE Float) into 64-byte aligned native SPSC ring buffers (`16384` stereo frames ≈ 128 KB per stream), while the audio mixer reads lock-free with **0 GC allocations**.

```csharp
// Open looping OGG or WAV music from disk, memory, or .bpack RawBlob (auto-detects "OggS" / "RIFF"):
AudioStreamParams bgmParams = AudioStreamParams.Music(volume: 0.7f, loop: true, fadeInSeconds: 1.5f);
AudioStreamHandle bgm = AudioSystem.OpenStreamFromFile(audio, "Assets/music/boss_theme.ogg", in bgmParams);

// Or from a compressed .bpack bundle:
AudioStreamHandle amb = AudioSystem.OpenStreamFromBpack(
    audio, "bundles/level1.bpack", StringId.Hash("audio/forest_wind.ogg"),
    ref alloc.Scratch, AudioStreamParams.Ambient(volume: 0.4f, loop: true));

// Zero-GC live controls & smooth mixer-side crossfades:
AudioSystem.SetStreamVolume(audio, bgm, 0.5f);
AudioSystem.SetStreamPitch(audio, bgm, 1.0f);
AudioSystem.SetStreamPan(audio, bgm, 0.0f);
AudioSystem.SetStreamPaused(audio, bgm, paused: false);
AudioSystem.FadeStreamVolume(audio, bgm, targetFade01: 0f, durationSeconds: 2.0f, stopWhenZero: true);

// Free native ring buffer & dispose decoder cleanly when done (or AudioSystem.Stop cleans up automatically):
AudioSystem.CloseStream(audio, bgm);
```

### 3D Spatial Audio Helper (`AudioSystem.ComputeSpatialMix`)
Compute smooth quadratic distance rolloff and stereo pan from any 3D listener (camera/player) and sound source in 0 GC:

```csharp
AudioSystem.ComputeSpatialMix(
    listenerPos: cam.ShakenPosition,
    listenerRight: cam.Right,
    sourcePos: emitterWorldPos,
    minDist: 2.5f,
    maxDist: 30.0f,
    out float vol,
    out float pan);

if (vol > 0.005f)
{
    AudioSystem.PlayOneShot(audio, explosionClip, volume: vol, pitch: 1.0f, pan: pan, bus: AudioBus.Sfx);
}
```

### Headless Deterministic Testing
In `AudioConfig.Headless` mode, `OpenStream*` synchronously pre-fills the ring buffer and `AudioSystem.PumpStreams(audio)` refills active streams deterministically between `AudioSystem.RenderMixFrames(...)` calls with zero background timing races and zero native leaks.

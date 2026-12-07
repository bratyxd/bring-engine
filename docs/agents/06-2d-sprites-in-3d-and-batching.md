# Agent Guide 06 — Unity-Style 2D Sprites in 3D World & GPU Batching

## 2D Sprites in 3D World (`SpriteData`)
Bring Engine renders 2D sprites natively inside the 3D world with full depth testing, 3D transforms, pure view-space depth sorting, sprite-sheet UVs, and billboard modes — just like Unity's `SpriteRenderer`, but 100% data-oriented and GPU-instanced!

> **Pure Z / View-Space Depth in World Space**: World sprites (`DepthTest != 0`) sort strictly by camera view-space depth — there is no `SortingLayer` or `OrderInLayer`, and `SpriteData.OverlayOrder` is ignored in world space. In 2D or HD-2D orthographic/perspective scenes, separate overlapping transparent sprites along the camera view axis (for example, `Z` increments such as `0.001f`), or use `SpriteBlendMode.AlphaCutout` for hard-alpha sprites so they write the hardware Z-buffer and batch maximally by state.

```csharp
EntityId rune = EntitySystem.Spawn(ref world.Entities, sceneId);
TransformSystem.Add(ref world.Transforms, rune, new Vec3(0, 0.05f, 0),
    Quat.FromAxisAngle(Vec3.UnitX, -DetMath.HalfPi), Vec3.One); // flat on 3D ground

SpriteHandle sh = RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
{
    Entity = rune,
    OwnerScene = sceneId,
    Texture = spriteSheetTex,
    Size = new Vec2(2.5f, 2.5f),
    Pivot = new Vec2(0.5f, 0.5f),
    UvRect = new Vec4(0f, 0.5f, 0.25f, 0.5f), // frame from 4x2 atlas
    Color = ColorF.Cyan,
    LayerMask = 1u,
    Billboard = SpriteBillboardMode.None,      // or Spherical / CylindricalY!
    BlendMode = SpriteBlendMode.Additive,      // AlphaBlend / AlphaCutout / Additive
    DepthTest = 1,
    Visible = 1,
});
```

## 2D HUD / Screen-Space Sprites & 9-Slice UI Panels
Spawn a sprite with `LayerMask = 1u << 31` (matching your Orthographic UI camera) and `DepthTest = 0`. Use `OverlayOrder` (ascending) to control exact HUD/UI draw order — `OverlayOrder` is **only** consulted when `DepthTest == 0` and is ignored for world sprites (`DepthTest != 0`).

For scalable UI panels, buttons, dialogue boxes, and frames, use **packed compressed atlas regions (`SpriteRegionData`) + 9-slicing (`SpriteDrawMode.Sliced` / `SlicedNoCenter`)**:
```csharp
// Resolve once in OnLoad (packed from raw_assets via BringPacker or AtlasPacker)
SpriteRegionData* panelReg = AssetSystem.TryGetSpriteRegion(in world.Assets, StringId.Hash("ui/panel_frame"));

EntityId panelEnt = EntitySystem.Spawn(ref world.Entities, sceneId);
TransformSystem.Add(ref world.Transforms, panelEnt, new Vec3(24f, 540f, 0f));

// Corners stay crisp at exact SliceBorders pixels; edges & center stretch cleanly;
// all 9 sub-quads batch into ONE single instanced GPU draw call with other sprites on the same atlas!
SpriteData panel = RenderComponentSystem.DefaultUiSlicedPanel(panelEnt, in *panelReg, new Vec2(320f, 140f), sceneId, overlayOrder: 10);
RenderComponentSystem.AddSprite(ref world.RenderComponents, in panel);
```
See [`docs/agents/13-asset-compression-atlases-and-9slice.md`](13-asset-compression-atlases-and-9slice.md) for `pack.json` 9-slice border configuration, `SlicedNoCenter` hollow frames, and default BC1/BC3 atlas compression.

## GPU Batching & Performance Rules
`BatchRenderer` splits rendering into two pipelined stages (`ExtractRenderPacket` on the Logic Thread and `SubmitRenderPacket` on the Main/Render Thread; or single-threaded `RenderFrame` for tests) to minimize draw calls and GPU state changes:
1. **3D Meshes**: Frustum-culled on CPU; `MaterialAlphaMode.Opaque` and `MaterialAlphaMode.Mask` meshes are deterministically state-batched by `(AlphaMode, Shader, DoubleSided, Texture, Mesh, OriginalIndex)` (hardware Z-buffer), while `MaterialAlphaMode.Blend` transparent meshes are sorted back-to-front by camera view-space depth (merging consecutive identical state/mesh runs) into **instanced draw calls** (`DrawGPUIndexedPrimitives` with `num_instances = batchCount`).
2. **2D Sprites**: Partitioned into 3 ordered buckets and drawn in 1 instanced quad call per contiguous state group (including `PipelineAdditiveNoDepth` when `DepthTest = 0` and `BlendMode = Additive`):
   - **Bucket 0 — World `AlphaCutout`** (`DepthTest != 0 && BlendMode == AlphaCutout`): state-batched by `(Shader, Texture, OriginalIndex)` (writes hardware Z-buffer).
   - **Bucket 1 — World Transparent** (`DepthTest != 0 && BlendMode != AlphaCutout`, i.e. `AlphaBlend` / `Additive`): sorted back-to-front by camera view-space depth (descending view depth with deterministic tie-breaking; 9-slice sub-quads share the sprite's depth and stay contiguous). `OverlayOrder` is ignored.
   - **Bucket 2 — Overlay / HUD** (`DepthTest == 0`): sorted strictly by `OverlayOrder` ascending, then `(BlendMode, Shader, Texture, OriginalIndex)`. Give overlapping HUD/UI sprites unique `OverlayOrder` values.
3. **Rig2D Skeletal Meshes**: Partitioned into 2 buckets — **Bucket 0 World** (`DepthTest != 0`) sorted back-to-front by camera view-space depth (preserving each rig's internal slot `DrawOrder`), and **Bucket 1 Overlay** (`DepthTest == 0`) sorted strictly by `OverlayOrder` ascending.
4. **SDF Text**: Partitioned into 2 buckets — **Bucket 0 World** (`DepthTest != 0`) sorted back-to-front by camera view-space depth (keeping all glyphs of each text grouped at its depth), and **Bucket 1 Overlay** (`DepthTest == 0`) sorted strictly by `OverlayOrder` ascending; adjacent text objects sharing a font atlas + shader + depth mode + clip rect merge into 1 instanced glyph draw call.
5. **Particles**: Gathered in `O(Emitters + Particles)` via counting/scatter; all live particles sharing `(Texture, Shader, BlendMode)` draw in 1 instanced quad call.
6. **Single Copy Pass + Dynamic Buffer Growth + Upload Clamping + Warning Latches + Decoupled Swapchain Present**: All per-frame instance, joint, sprite, glyph, and particle storage buffers upload in ONE `SDL_GPUCopyPass` (`cycle: true`) before any `SDL_GPURenderPass` (with automatic dynamic buffer/transfer growth on demand if frame counts exceed default capacities). If the transfer buffer cannot grow or `SDL_MapGPUTransferBuffer` fails, `BatchRenderer` clamps all draw loops to the exact uploaded element counts (treating skinned meshes as static if the joint upload was clamped) and latches cap/growth warnings once (`GpuContext.WarnedCapsMask` + extract cap mask) so high-load frames never spam logs at 60+ Hz. Scene & UI cameras render into `SceneColorTexture` (with `depthInfo.Cycle = 1` on initial clear and pipeline bound before storage buffers), then blit to the swapchain on a separate `cmdPresent` so VSync Present wait never pollutes pure GPU execution timing.
7. Read `gpu.LastFrameStats` (`DrawCalls`, `ShadowDrawCalls`, `SetPassCalls` = shader/material switches, `RenderPasses + CopyPasses` = hardware SDL3_gpu passes, `PipelineBinds`, `MeshInstances`, `SpriteInstances`, `GlyphInstances`, `ParticleInstances`, `Triangles`, `CulledMeshes`, `FrameArenaUsedBytes`) — or enable Bring Engine's built-in `ProfilerOverlay` (`docs/agents/11-vsync-fps-cap-and-profiling.md`) to inspect live `LOGIC` / `RENDER` / `GPU` ms, FPS, `DRAWS` (with `+NS` shadow draws), `SETPASS`, and `PASS`!

## Writing Custom HLSL Shaders
Follow `SDL_shadercross` register spaces:
- Vertex StorageBuffers: `space0` (`t0`, `t1`), UniformBuffers: `space1` (`b0` `FrameUniforms`/`CameraUniforms`, `b1` `BaseInstance`).
- Fragment Samplers/Textures: `space2` (`s0`/`t0` Albedo; optional `s1`/`t1` `ShadowMap` for custom 3D shaders that want directional shadows), UniformBuffers: `space3` (`b0` `FrameUniforms` for 3D; `SimpleCameraUniforms` for Sprite/Text; `ParticleCameraUniforms` for Particle).
- **Backwards-compatible sampler binding & layout guard**: `ShaderSystem` reflects `FragmentSamplerCount` automatically via `SDL_shadercross` (`0`-sampler procedural shaders skip fragment sampler binding; `1`-sampler shaders receive `[Albedo]`; `>= 2`-sampler 3D shaders receive `[Albedo, ShadowMap]` and can declare trailing `float4x4 LightViewProj; float4 ShadowParams;` fields). `BatchRenderer` validates `ShaderVertexLayout` (`Mesh3D` vs `InstancedQuad`) before binding and falls back to the built-in shader on mismatch.
- Always start with `#pragma pack_matrix(column_major)` and index `Instances[BaseInstance + instanceId]`.
- For `ShaderVertexLayout.Mesh3D` custom shaders, keep all 7 `VSInput` attributes (`TEXCOORD0..TEXCOORD6`) and `AlbedoTex`/`JointPalette` referenced so SPIR-V/DXIL reflection preserves the exact vertex layout on D3D12, Vulkan, and Metal (see `src/ShowcaseGame/assets/shaders/hologram_energy.hlsl` as the canonical template).
- Compile with `ShaderSystem.CompileFromFile(ref gpu, "assets/shaders/my_shader.hlsl", "my_shader", ShaderVertexLayout.Mesh3D)` and unload anytime via `ShaderSystem.ReleaseShader(ref gpu, handle)`.

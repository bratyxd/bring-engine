using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Gpu;
using SDL3;

namespace BringEngine.Rendering.Shaders;

/// <summary>
/// Canonical registry names and cached <see cref="StringId"/> hashes for Bring Engine's built-in reusable UI shaders.
/// </summary>
public static class BuiltInUiShaders
{
    public const string RoundedPanel = "builtin/ui_rounded_panel";
    public const string Sheen = "builtin/ui_sheen";
    public const string RadialFill = "builtin/ui_radial_fill";
    public const string Gradient = "builtin/ui_gradient";

    public static readonly StringId RoundedPanelId = StringId.Hash(RoundedPanel);
    public static readonly StringId SheenId = StringId.Hash(Sheen);
    public static readonly StringId RadialFillId = StringId.Hash(RadialFill);
    public static readonly StringId GradientId = StringId.Hash(Gradient);
}

/// <summary>
/// Cross-platform HLSL shader compiler &amp; pipeline builder powered by SDL_shadercross.
/// Compiles a single HLSL source into SPIR-V -&gt; auto-reflects bindings -&gt; builds DXIL/SPIR-V/MSL
/// SDL_GPUShader + cached Opaque / AlphaBlend / Additive / NoDepth / CullNone pipelines.
/// </summary>
public static unsafe class ShaderSystem
{
    public static void CompileBuiltinShaders(ref GpuContext ctx, string? shadersDir = null, LogState* log = null)
    {
        LogState* activeLog = log != null ? log : ctx.Log;
        if (ctx.Log == null && log != null)
        {
            ctx.Log = log;
        }

        string baseDir;
        if (shadersDir != null)
        {
            baseDir = shadersDir;
        }
        else
        {
            baseDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            if (!Directory.Exists(baseDir))
            {
                baseDir = Path.Combine(Directory.GetCurrentDirectory(), "Shaders");
            }
        }

        ctx.BuiltinPbrShader = CompileFromFile(ref ctx, Path.Combine(baseDir, "pbr_mesh.hlsl"), "builtin_pbr", ShaderVertexLayout.Mesh3D, SDL.GPUCullMode.Back);
        ctx.BuiltinSpriteShader = CompileFromFile(ref ctx, Path.Combine(baseDir, "sprite_3d.hlsl"), "builtin_sprite", ShaderVertexLayout.InstancedQuad, SDL.GPUCullMode.None);
        ctx.BuiltinRig2DShader = CompileFromFile(ref ctx, Path.Combine(baseDir, "rig_2d.hlsl"), "builtin_rig_2d", ShaderVertexLayout.Rig2DMesh, SDL.GPUCullMode.None);
        ctx.BuiltinSdfTextShader = CompileFromFile(ref ctx, Path.Combine(baseDir, "sdf_text.hlsl"), "builtin_sdf_text", ShaderVertexLayout.InstancedQuad, SDL.GPUCullMode.None);
        ctx.BuiltinParticleShader = CompileFromFile(ref ctx, Path.Combine(baseDir, "particle.hlsl"), "builtin_particle", ShaderVertexLayout.InstancedQuad, SDL.GPUCullMode.None);

        string bloomExtractPath = Path.Combine(baseDir, "postfx_bloom_extract.hlsl");
        if (File.Exists(bloomExtractPath))
        {
            ctx.BuiltinPostFxBloomExtractShader = CompileFromFile(ref ctx, bloomExtractPath, "builtin_postfx_bloom_extract", ShaderVertexLayout.FullscreenPostFx, SDL.GPUCullMode.None);
        }

        string blurPath = Path.Combine(baseDir, "postfx_blur.hlsl");
        if (File.Exists(blurPath))
        {
            ctx.BuiltinPostFxBlurShader = CompileFromFile(ref ctx, blurPath, "builtin_postfx_blur", ShaderVertexLayout.FullscreenPostFx, SDL.GPUCullMode.None);
        }

        string compositePath = Path.Combine(baseDir, "postfx_composite.hlsl");
        if (File.Exists(compositePath))
        {
            ctx.BuiltinPostFxCompositeShader = CompileFromFile(ref ctx, compositePath, "builtin_postfx_composite", ShaderVertexLayout.FullscreenPostFx, SDL.GPUCullMode.None);
        }

        string uiRoundedPath = Path.Combine(baseDir, "ui_rounded_panel.hlsl");
        if (File.Exists(uiRoundedPath))
        {
            ctx.BuiltinUiRoundedPanelShader = CompileFromFile(ref ctx, uiRoundedPath, BuiltInUiShaders.RoundedPanel, ShaderVertexLayout.InstancedQuad, SDL.GPUCullMode.None);
        }

        string uiSheenPath = Path.Combine(baseDir, "ui_sheen.hlsl");
        if (File.Exists(uiSheenPath))
        {
            ctx.BuiltinUiSheenShader = CompileFromFile(ref ctx, uiSheenPath, BuiltInUiShaders.Sheen, ShaderVertexLayout.InstancedQuad, SDL.GPUCullMode.None);
        }

        string uiRadialPath = Path.Combine(baseDir, "ui_radial_fill.hlsl");
        if (File.Exists(uiRadialPath))
        {
            ctx.BuiltinUiRadialFillShader = CompileFromFile(ref ctx, uiRadialPath, BuiltInUiShaders.RadialFill, ShaderVertexLayout.InstancedQuad, SDL.GPUCullMode.None);
        }

        string uiGradientPath = Path.Combine(baseDir, "ui_gradient.hlsl");
        if (File.Exists(uiGradientPath))
        {
            ctx.BuiltinUiGradientShader = CompileFromFile(ref ctx, uiGradientPath, BuiltInUiShaders.Gradient, ShaderVertexLayout.InstancedQuad, SDL.GPUCullMode.None);
        }

        if (ctx.ShadowMapSupported == 0)
        {
            if (activeLog != null)
            {
                LogSystem.Warn(activeLog, "Directional shadow mapping disabled: D32Float DepthStencil+Sampler format unsupported on this GPU");
            }
        }
        else
        {
            string shadowPath = Path.Combine(baseDir, "shadow_depth.hlsl");
            if (File.Exists(shadowPath))
            {
                CompileShadowVariant(ref ctx, File.ReadAllText(shadowPath), "builtin_shadow_depth",
                    out ctx.ShadowVertexShader, out ctx.ShadowFragmentShader,
                    out ctx.ShadowPipeline, out ctx.ShadowPipelineCullNone);
            }
            else if (activeLog != null)
            {
                LogSystem.Warn(activeLog, $"Builtin shadow shader missing at '{shadowPath}'; directional shadow pass disabled");
            }

            string shadowMaskPath = Path.Combine(baseDir, "shadow_depth_mask.hlsl");
            if (File.Exists(shadowMaskPath))
            {
                CompileShadowVariant(ref ctx, File.ReadAllText(shadowMaskPath), "builtin_shadow_depth_mask",
                    out ctx.ShadowMaskVertexShader, out ctx.ShadowMaskFragmentShader,
                    out ctx.ShadowMaskPipeline, out ctx.ShadowMaskPipelineCullNone);
            }
            else if (activeLog != null)
            {
                LogSystem.Warn(activeLog, $"Masked shadow shader missing at '{shadowMaskPath}'; alpha-masked shadow cutouts disabled");
            }
        }

        if (activeLog != null)
        {
            LogSystem.Info(activeLog, $"Builtin shaders compiled from '{baseDir}' (shadows={(ctx.ShadowPipeline != nint.Zero ? "ON" : "OFF")}, maskShadows={(ctx.ShadowMaskPipeline != nint.Zero ? "ON" : "OFF")}, uiShaders={(ctx.BuiltinUiRoundedPanelShader.IsValid ? 1 : 0) + (ctx.BuiltinUiSheenShader.IsValid ? 1 : 0) + (ctx.BuiltinUiRadialFillShader.IsValid ? 1 : 0) + (ctx.BuiltinUiGradientShader.IsValid ? 1 : 0)}/4)");
        }
    }

    /// <summary>
    /// Registers all compiled built-in UI shaders from <paramref name="gpu"/> into <paramref name="assets"/>
    /// under their canonical <see cref="BuiltInUiShaders"/> names (0 GC).
    /// Returns the number of valid built-in UI shaders registered.
    /// </summary>
    public static int RegisterBuiltInUiShaders(in GpuContext gpu, ref AssetRegistry assets)
    {
        int registered = 0;
        if (gpu.BuiltinUiRoundedPanelShader.IsValid &&
            AssetSystem.RegisterShader(ref assets, BuiltInUiShaders.RoundedPanelId, gpu.BuiltinUiRoundedPanelShader))
        {
            registered++;
        }

        if (gpu.BuiltinUiSheenShader.IsValid &&
            AssetSystem.RegisterShader(ref assets, BuiltInUiShaders.SheenId, gpu.BuiltinUiSheenShader))
        {
            registered++;
        }

        if (gpu.BuiltinUiRadialFillShader.IsValid &&
            AssetSystem.RegisterShader(ref assets, BuiltInUiShaders.RadialFillId, gpu.BuiltinUiRadialFillShader))
        {
            registered++;
        }

        if (gpu.BuiltinUiGradientShader.IsValid &&
            AssetSystem.RegisterShader(ref assets, BuiltInUiShaders.GradientId, gpu.BuiltinUiGradientShader))
        {
            registered++;
        }

        return registered;
    }

    /// <summary>
    /// Zero-GC lookup of a compiled built-in UI shader on <paramref name="gpu"/> by canonical
    /// <see cref="BuiltInUiShaders"/> <see cref="StringId"/>.
    /// </summary>
    public static bool TryGetBuiltInUiShader(in GpuContext gpu, StringId name, out ShaderHandle handle)
    {
        if (!name.IsValid)
        {
            handle = ShaderHandle.Invalid;
            return false;
        }

        if (name == BuiltInUiShaders.RoundedPanelId)
        {
            handle = gpu.BuiltinUiRoundedPanelShader;
            return handle.IsValid;
        }

        if (name == BuiltInUiShaders.SheenId)
        {
            handle = gpu.BuiltinUiSheenShader;
            return handle.IsValid;
        }

        if (name == BuiltInUiShaders.RadialFillId)
        {
            handle = gpu.BuiltinUiRadialFillShader;
            return handle.IsValid;
        }

        if (name == BuiltInUiShaders.GradientId)
        {
            handle = gpu.BuiltinUiGradientShader;
            return handle.IsValid;
        }

        handle = ShaderHandle.Invalid;
        return false;
    }

    private static void CompileShadowVariant(
        ref GpuContext ctx,
        string hlslSource,
        string debugName,
        out nint outVs,
        out nint outPs,
        out nint outPipeBack,
        out nint outPipeCullNone)
    {
        nint vs = nint.Zero, ps = nint.Zero, pipeBack = nint.Zero, pipeCullNone = nint.Zero;
        try
        {
            vs = CompileStage(ctx.Device, hlslSource, "VSMain", ShaderCross.ShaderStage.Vertex, debugName, ShaderVertexLayout.Mesh3D, out _, ctx.Log);
            ps = CompileStage(ctx.Device, hlslSource, "PSMain", ShaderCross.ShaderStage.Fragment, debugName, ShaderVertexLayout.Mesh3D, out _, ctx.Log);

            var depthState = new SDL.GPUDepthStencilState
            {
                CompareOp = SDL.GPUCompareOp.LessOrEqual,
                EnableDepthTest = true,
                EnableDepthWrite = true,
            };

            var rasterBack = new SDL.GPURasterizerState
            {
                FillMode = SDL.GPUFillMode.Fill,
                CullMode = SDL.GPUCullMode.Back,
                FrontFace = SDL.GPUFrontFace.CounterClockwise,
                EnableDepthClip = true,
                EnableDepthBias = true,
                DepthBiasConstantFactor = 1.25f,
                DepthBiasSlopeFactor = 1.75f,
                DepthBiasClamp = 0.0f,
            };

            var rasterNone = rasterBack;
            rasterNone.CullMode = SDL.GPUCullMode.None;

            var targetInfo = new SDL.GPUGraphicsPipelineTargetInfo
            {
                NumColorTargets = 0,
                ColorTargetDescriptions = nint.Zero,
                DepthStencilFormat = ctx.DepthFormat,
                HasDepthStencilTarget = true,
            };

            var vBufDesc = new SDL.GPUVertexBufferDescription
            {
                Slot = 0,
                Pitch = (uint)sizeof(Vertex3D),
                InputRate = SDL.GPUVertexInputRate.Vertex,
            };

            SDL.GPUVertexAttribute* attrs = stackalloc SDL.GPUVertexAttribute[7];
            attrs[0] = new SDL.GPUVertexAttribute { Location = 0, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float3, Offset = 0 };
            attrs[1] = new SDL.GPUVertexAttribute { Location = 1, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float3, Offset = 12 };
            attrs[2] = new SDL.GPUVertexAttribute { Location = 2, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float2, Offset = 24 };
            attrs[3] = new SDL.GPUVertexAttribute { Location = 3, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Ubyte4Norm, Offset = 32 };
            attrs[4] = new SDL.GPUVertexAttribute { Location = 4, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Uint, Offset = 36 };
            attrs[5] = new SDL.GPUVertexAttribute { Location = 5, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float4, Offset = 40 };
            attrs[6] = new SDL.GPUVertexAttribute { Location = 6, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float2, Offset = 56 };

            var vertInput = new SDL.GPUVertexInputState
            {
                NumVertexBuffers = 1,
                VertexBufferDescriptions = (nint)(&vBufDesc),
                NumVertexAttributes = 7,
                VertexAttributes = (nint)attrs,
            };

            var pipeInfo = new SDL.GPUGraphicsPipelineCreateInfo
            {
                VertexShader = vs,
                FragmentShader = ps,
                VertexInputState = vertInput,
                PrimitiveType = SDL.GPUPrimitiveType.TriangleList,
                RasterizerState = rasterBack,
                DepthStencilState = depthState,
                TargetInfo = targetInfo,
            };

            pipeBack = SDL.CreateGPUGraphicsPipeline(ctx.Device, in pipeInfo);
            if (pipeBack == nint.Zero)
            {
                string err = SDL.GetError();
                if (ctx.Log != null)
                {
                    LogSystem.Error(ctx.Log, $"SDL_CreateGPUGraphicsPipeline({debugName}, CullBack) failed: {err}");
                }

                throw new InvalidOperationException($"SDL_CreateGPUGraphicsPipeline({debugName}) failed: {err}");
            }

            pipeInfo.RasterizerState = rasterNone;
            pipeCullNone = SDL.CreateGPUGraphicsPipeline(ctx.Device, in pipeInfo);
            if (pipeCullNone == nint.Zero)
            {
                string err = SDL.GetError();
                if (ctx.Log != null)
                {
                    LogSystem.Error(ctx.Log, $"SDL_CreateGPUGraphicsPipeline({debugName}, CullNone) failed: {err}");
                }

                throw new InvalidOperationException($"SDL_CreateGPUGraphicsPipeline({debugName} CullNone) failed: {err}");
            }

            outVs = vs;
            outPs = ps;
            outPipeBack = pipeBack;
            outPipeCullNone = pipeCullNone;
        }
        catch
        {
            if (pipeBack != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeBack);
            }

            if (pipeCullNone != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeCullNone);
            }

            if (vs != nint.Zero)
            {
                SDL.ReleaseGPUShader(ctx.Device, vs);
            }

            if (ps != nint.Zero)
            {
                SDL.ReleaseGPUShader(ctx.Device, ps);
            }

            throw;
        }
    }

    public static ShaderHandle CompileFromFile(
        ref GpuContext ctx,
        string hlslFilePath,
        string shaderName,
        ShaderVertexLayout layout = ShaderVertexLayout.Mesh3D,
        SDL.GPUCullMode cullMode = SDL.GPUCullMode.Back,
        string vsEntry = "VSMain",
        string psEntry = "PSMain")
    {
        if (!File.Exists(hlslFilePath))
        {
            if (ctx.Log != null)
            {
                LogSystem.Error(ctx.Log, $"Shader file not found for '{shaderName}': '{hlslFilePath}'");
            }

            throw new FileNotFoundException($"Shader file not found for '{shaderName}': '{hlslFilePath}'.", hlslFilePath);
        }
        string source = File.ReadAllText(hlslFilePath);
        try
        {
            return CompileFromSource(ref ctx, source, shaderName, layout, cullMode, vsEntry, psEntry);
        }
        catch (Exception ex)
        {
            if (ctx.Log != null)
            {
                LogSystem.Error(ctx.Log, $"Shader '{shaderName}' failed compiling file '{hlslFilePath}': {ex.Message}");
            }

            throw;
        }
    }

    public static ShaderHandle CompileFromSource(
        ref GpuContext ctx,
        string hlslSource,
        string shaderName,
        ShaderVertexLayout layout = ShaderVertexLayout.Mesh3D,
        SDL.GPUCullMode cullMode = SDL.GPUCullMode.Back,
        string vsEntry = "VSMain",
        string psEntry = "PSMain")
    {
        int slot = -1;
        for (int i = 0; i < ctx.MaxShaders; i++)
        {
            if (ctx.Shaders[i].Alive == 0)
            {
                slot = i;
                break;
            }
        }
        if (slot < 0)
        {
            if (ctx.Log != null)
            {
                LogSystem.Error(ctx.Log, $"Shader slots exhausted (MaxShaders={ctx.MaxShaders}) compiling '{shaderName}'");
            }

            throw new OutOfMemoryException("GpuContext shader slots exhausted.");
        }

        nint vs = nint.Zero, ps = nint.Zero;
        nint pipeOpaque = nint.Zero, pipeAlpha = nint.Zero, pipeAdd = nint.Zero;
        nint pipeOverlay = nint.Zero, pipeAddOverlay = nint.Zero;
        nint pipeMultiply = nint.Zero, pipeMultiplyOverlay = nint.Zero;
        nint pipeOpaqueCullNone = nint.Zero, pipeAlphaCullNone = nint.Zero;

        nint pipeOpaqueHdr = nint.Zero, pipeAlphaHdr = nint.Zero, pipeAddHdr = nint.Zero;
        nint pipeOverlayHdr = nint.Zero, pipeAddOverlayHdr = nint.Zero;
        nint pipeMultiplyHdr = nint.Zero, pipeMultiplyOverlayHdr = nint.Zero;
        nint pipeOpaqueCullNoneHdr = nint.Zero, pipeAlphaCullNoneHdr = nint.Zero;

        bool buildHdr = ctx.HdrSupported != 0 && ctx.HdrFormat != ctx.SwapchainFormat;

        try
        {
            vs = CompileStage(ctx.Device, hlslSource, vsEntry, ShaderCross.ShaderStage.Vertex, shaderName, layout, out _, ctx.Log);
            ps = CompileStage(ctx.Device, hlslSource, psEntry, ShaderCross.ShaderStage.Fragment, shaderName, layout, out uint psSamplers, ctx.Log);

            if (layout == ShaderVertexLayout.FullscreenPostFx)
            {
                pipeOpaque = CreatePipeline(ref ctx, vs, ps, layout, SDL.GPUCullMode.None, blendMode: 0, depthTest: false, depthWrite: false, ctx.SwapchainFormat);
                if (buildHdr)
                {
                    pipeOpaqueHdr = CreatePipeline(ref ctx, vs, ps, layout, SDL.GPUCullMode.None, blendMode: 0, depthTest: false, depthWrite: false, ctx.HdrFormat);
                }
            }
            else
            {
                pipeOpaque = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 0, depthTest: true, depthWrite: true, ctx.SwapchainFormat);
                pipeAlpha = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 1, depthTest: true, depthWrite: false, ctx.SwapchainFormat);
                pipeAdd = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 2, depthTest: true, depthWrite: false, ctx.SwapchainFormat);
                pipeOverlay = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 1, depthTest: false, depthWrite: false, ctx.SwapchainFormat);
                pipeAddOverlay = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 2, depthTest: false, depthWrite: false, ctx.SwapchainFormat);

                if (layout == ShaderVertexLayout.Rig2DMesh)
                {
                    pipeMultiply = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 3, depthTest: true, depthWrite: false, ctx.SwapchainFormat);
                    pipeMultiplyOverlay = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 3, depthTest: false, depthWrite: false, ctx.SwapchainFormat);
                }

                if (layout == ShaderVertexLayout.Mesh3D && cullMode != SDL.GPUCullMode.None)
                {
                    pipeOpaqueCullNone = CreatePipeline(ref ctx, vs, ps, layout, SDL.GPUCullMode.None, blendMode: 0, depthTest: true, depthWrite: true, ctx.SwapchainFormat);
                    pipeAlphaCullNone = CreatePipeline(ref ctx, vs, ps, layout, SDL.GPUCullMode.None, blendMode: 1, depthTest: true, depthWrite: false, ctx.SwapchainFormat);
                }

                if (buildHdr)
                {
                    pipeOpaqueHdr = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 0, depthTest: true, depthWrite: true, ctx.HdrFormat);
                    pipeAlphaHdr = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 1, depthTest: true, depthWrite: false, ctx.HdrFormat);
                    pipeAddHdr = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 2, depthTest: true, depthWrite: false, ctx.HdrFormat);
                    pipeOverlayHdr = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 1, depthTest: false, depthWrite: false, ctx.HdrFormat);
                    pipeAddOverlayHdr = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 2, depthTest: false, depthWrite: false, ctx.HdrFormat);

                    if (layout == ShaderVertexLayout.Rig2DMesh)
                    {
                        pipeMultiplyHdr = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 3, depthTest: true, depthWrite: false, ctx.HdrFormat);
                        pipeMultiplyOverlayHdr = CreatePipeline(ref ctx, vs, ps, layout, cullMode, blendMode: 3, depthTest: false, depthWrite: false, ctx.HdrFormat);
                    }

                    if (layout == ShaderVertexLayout.Mesh3D && cullMode != SDL.GPUCullMode.None)
                    {
                        pipeOpaqueCullNoneHdr = CreatePipeline(ref ctx, vs, ps, layout, SDL.GPUCullMode.None, blendMode: 0, depthTest: true, depthWrite: true, ctx.HdrFormat);
                        pipeAlphaCullNoneHdr = CreatePipeline(ref ctx, vs, ps, layout, SDL.GPUCullMode.None, blendMode: 1, depthTest: true, depthWrite: false, ctx.HdrFormat);
                    }
                }
            }

            var handle = ShaderHandle.Create((uint)slot, ctx.ShaderGens[slot]);
            ctx.Shaders[slot] = new GpuShaderSlot
            {
                Handle = handle,
                Name = StringId.Hash(shaderName),
                VertexShader = vs,
                FragmentShader = ps,
                PipelineOpaque = pipeOpaque,
                PipelineAlphaBlend = pipeAlpha,
                PipelineAdditive = pipeAdd,
                PipelineOverlayNoDepth = pipeOverlay,
                PipelineAdditiveNoDepth = pipeAddOverlay,
                PipelineMultiply = pipeMultiply,
                PipelineMultiplyNoDepth = pipeMultiplyOverlay,
                PipelineOpaqueCullNone = pipeOpaqueCullNone,
                PipelineAlphaBlendCullNone = pipeAlphaCullNone,
                PipelineOpaqueHdr = pipeOpaqueHdr,
                PipelineAlphaBlendHdr = pipeAlphaHdr,
                PipelineAdditiveHdr = pipeAddHdr,
                PipelineOverlayNoDepthHdr = pipeOverlayHdr,
                PipelineAdditiveNoDepthHdr = pipeAddOverlayHdr,
                PipelineMultiplyHdr = pipeMultiplyHdr,
                PipelineMultiplyNoDepthHdr = pipeMultiplyOverlayHdr,
                PipelineOpaqueCullNoneHdr = pipeOpaqueCullNoneHdr,
                PipelineAlphaBlendCullNoneHdr = pipeAlphaCullNoneHdr,
                Layout = layout,
                FragmentSamplerCount = (byte)(psSamplers > 255u ? 255u : psSamplers),
                Alive = 1,
            };
            return handle;
        }
        catch
        {
            if (pipeOpaque != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeOpaque);
            }

            if (pipeAlpha != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeAlpha);
            }

            if (pipeAdd != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeAdd);
            }

            if (pipeOverlay != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeOverlay);
            }

            if (pipeAddOverlay != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeAddOverlay);
            }

            if (pipeMultiply != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeMultiply);
            }

            if (pipeMultiplyOverlay != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeMultiplyOverlay);
            }

            if (pipeOpaqueCullNone != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeOpaqueCullNone);
            }

            if (pipeAlphaCullNone != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeAlphaCullNone);
            }

            if (pipeOpaqueHdr != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeOpaqueHdr);
            }

            if (pipeAlphaHdr != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeAlphaHdr);
            }

            if (pipeAddHdr != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeAddHdr);
            }

            if (pipeOverlayHdr != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeOverlayHdr);
            }

            if (pipeAddOverlayHdr != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeAddOverlayHdr);
            }

            if (pipeMultiplyHdr != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeMultiplyHdr);
            }

            if (pipeMultiplyOverlayHdr != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeMultiplyOverlayHdr);
            }

            if (pipeOpaqueCullNoneHdr != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeOpaqueCullNoneHdr);
            }

            if (pipeAlphaCullNoneHdr != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(ctx.Device, pipeAlphaCullNoneHdr);
            }

            if (vs != nint.Zero)
            {
                SDL.ReleaseGPUShader(ctx.Device, vs);
            }

            if (ps != nint.Zero)
            {
                SDL.ReleaseGPUShader(ctx.Device, ps);
            }

            throw;
        }
    }

    /// <summary>
    /// Waits for GPU idle and releases a compiled shader and all of its cached pipelines,
    /// freeing the slot and advancing its generational counter.
    /// </summary>
    public static bool ReleaseShader(ref GpuContext ctx, ShaderHandle handle)
    {
        if (ctx.Initialized == 0 || ctx.Device == nint.Zero)
        {
            return false;
        }

        if (handle.IsValid && (handle == ctx.BuiltinPbrShader ||
                               handle == ctx.BuiltinSpriteShader ||
                               handle == ctx.BuiltinRig2DShader ||
                               handle == ctx.BuiltinSdfTextShader ||
                               handle == ctx.BuiltinParticleShader ||
                               handle == ctx.BuiltinPostFxBloomExtractShader ||
                               handle == ctx.BuiltinPostFxBlurShader ||
                               handle == ctx.BuiltinPostFxCompositeShader ||
                               handle == ctx.BuiltinUiRoundedPanelShader ||
                               handle == ctx.BuiltinUiSheenShader ||
                               handle == ctx.BuiltinUiRadialFillShader ||
                               handle == ctx.BuiltinUiGradientShader))
        {
            if (ctx.Log != null)
            {
                LogSystem.Warn(ctx.Log, $"ShaderSystem.ReleaseShader refused to release built-in shader {handle}");
            }

            return false;
        }
        GpuShaderSlot* s = TryGetShader(in ctx, handle);
        if (s == null)
        {
            return false;
        }

        SDL.WaitForGPUIdle(ctx.Device);

        if (s->PipelineOpaque != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineOpaque);
        }

        if (s->PipelineAlphaBlend != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineAlphaBlend);
        }

        if (s->PipelineAdditive != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineAdditive);
        }

        if (s->PipelineOverlayNoDepth != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineOverlayNoDepth);
        }

        if (s->PipelineAdditiveNoDepth != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineAdditiveNoDepth);
        }

        if (s->PipelineMultiply != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineMultiply);
        }

        if (s->PipelineMultiplyNoDepth != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineMultiplyNoDepth);
        }

        if (s->PipelineOpaqueCullNone != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineOpaqueCullNone);
        }

        if (s->PipelineAlphaBlendCullNone != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineAlphaBlendCullNone);
        }

        if (s->PipelineOpaqueHdr != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineOpaqueHdr);
        }

        if (s->PipelineAlphaBlendHdr != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineAlphaBlendHdr);
        }

        if (s->PipelineAdditiveHdr != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineAdditiveHdr);
        }

        if (s->PipelineOverlayNoDepthHdr != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineOverlayNoDepthHdr);
        }

        if (s->PipelineAdditiveNoDepthHdr != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineAdditiveNoDepthHdr);
        }

        if (s->PipelineMultiplyHdr != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineMultiplyHdr);
        }

        if (s->PipelineMultiplyNoDepthHdr != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineMultiplyNoDepthHdr);
        }

        if (s->PipelineOpaqueCullNoneHdr != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineOpaqueCullNoneHdr);
        }

        if (s->PipelineAlphaBlendCullNoneHdr != nint.Zero)
        {
            SDL.ReleaseGPUGraphicsPipeline(ctx.Device, s->PipelineAlphaBlendCullNoneHdr);
        }

        if (s->VertexShader != nint.Zero)
        {
            SDL.ReleaseGPUShader(ctx.Device, s->VertexShader);
        }

        if (s->FragmentShader != nint.Zero)
        {
            SDL.ReleaseGPUShader(ctx.Device, s->FragmentShader);
        }

        uint idx = handle.Index;
        *s = default;
        ctx.ShaderGens[idx] = HandlePacking.NextGeneration(ctx.ShaderGens[idx]);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static GpuShaderSlot* TryGetShader(in GpuContext ctx, ShaderHandle handle)
    {
        if (!handle.IsValid || handle.Index >= (uint)ctx.MaxShaders)
        {
            return null;
        }

        if (ctx.Shaders[handle.Index].Alive == 0 || ctx.ShaderGens[handle.Index] != handle.Generation)
        {
            return null;
        }

        return ctx.Shaders + handle.Index;
    }

    private static nint CompileStage(
        nint device,
        string hlslSource,
        string entryPoint,
        ShaderCross.ShaderStage stage,
        string debugName,
        ShaderVertexLayout layout,
        out uint numSamplers,
        LogState* log)
    {
        numSamplers = 0;
        nint spirvPtr = ShaderCross.CompileSPIRVFromHLSL(hlslSource, entryPoint, stage, out nuint spirvSize);
        if (spirvPtr == nint.Zero || spirvSize == 0)
        {
            string err = SDL.GetError();
            if (log != null)
            {
                LogSystem.Error(log, $"ShaderCross.CompileSPIRVFromHLSL failed for '{debugName}' ({entryPoint}): {err}");
            }

            throw new InvalidOperationException($"ShaderCross.CompileSPIRVFromHLSL failed for '{debugName}' ({entryPoint}): {err}");
        }

        try
        {
            nint metaPtr = ShaderCross.ReflectGraphicsSPIRV(spirvPtr, spirvSize, 0);
            if (metaPtr == nint.Zero)
            {
                string err = SDL.GetError();
                if (log != null)
                {
                    LogSystem.Error(log, $"ShaderCross.ReflectGraphicsSPIRV failed for '{debugName}' ({entryPoint}): {err}");
                }

                throw new InvalidOperationException($"ShaderCross.ReflectGraphicsSPIRV failed for '{debugName}' ({entryPoint}): {err}");
            }

            try
            {
                var meta = *(ShaderCross.GraphicsShaderMetadata*)metaPtr;
                var resInfo = meta.ResourceInfo;
                ValidateStageMetadata(debugName, entryPoint, stage, layout, in meta, log);
                numSamplers = resInfo.NumSamplers;
                nint shader = ShaderCross.CompileGraphicsShaderFromSPIRV(
                    device, spirvPtr, spirvSize, entryPoint, stage, in resInfo, 0);

                if (shader == nint.Zero)
                {
                    string err = SDL.GetError();
                    if (log != null)
                    {
                        LogSystem.Error(log, $"ShaderCross.CompileGraphicsShaderFromSPIRV failed for '{debugName}' ({entryPoint}): {err}");
                    }

                    throw new InvalidOperationException($"ShaderCross.CompileGraphicsShaderFromSPIRV failed for '{debugName}' ({entryPoint}): {err}");
                }

                return shader;
            }
            finally
            {
                SDL.Free(metaPtr);
            }
        }
        finally
        {
            SDL.Free(spirvPtr);
        }
    }

    private static void ValidateStageMetadata(
        string debugName,
        string entryPoint,
        ShaderCross.ShaderStage stage,
        ShaderVertexLayout layout,
        in ShaderCross.GraphicsShaderMetadata meta,
        LogState* log)
    {
        ShaderCross.GraphicsShaderResourceInfo resInfo = meta.ResourceInfo;

        if (layout == ShaderVertexLayout.InstancedQuad)
        {
            if (stage == ShaderCross.ShaderStage.Vertex)
            {
                if (meta.NumInputs != 0u ||
                    resInfo.NumStorageBuffers > 1u ||
                    resInfo.NumUniformBuffers > 2u ||
                    resInfo.NumSamplers != 0u ||
                    resInfo.NumStorageTextures != 0u)
                {
                    string msg = $"Shader '{debugName}' ({entryPoint}) is incompatible with ShaderVertexLayout.InstancedQuad vertex bindings " +
                                 $"(inputs={meta.NumInputs} [max 0], storageBuffers={resInfo.NumStorageBuffers} [max 1], " +
                                 $"uniformBuffers={resInfo.NumUniformBuffers} [max 2], samplers={resInfo.NumSamplers} [max 0], " +
                                 $"storageTextures={resInfo.NumStorageTextures} [max 0]).";
                    if (log != null)
                    {
                        LogSystem.Error(log, $"{msg}");
                    }

                    throw new InvalidOperationException(msg);
                }
            }
            else if (stage == ShaderCross.ShaderStage.Fragment)
            {
                if (resInfo.NumSamplers > 1u ||
                    resInfo.NumStorageBuffers != 0u ||
                    resInfo.NumStorageTextures != 0u ||
                    resInfo.NumUniformBuffers > 1u)
                {
                    string msg = $"Shader '{debugName}' ({entryPoint}) is incompatible with ShaderVertexLayout.InstancedQuad fragment bindings " +
                                 $"(samplers={resInfo.NumSamplers} [max 1], storageBuffers={resInfo.NumStorageBuffers} [max 0], " +
                                 $"storageTextures={resInfo.NumStorageTextures} [max 0], uniformBuffers={resInfo.NumUniformBuffers} [max 1]).";
                    if (log != null)
                    {
                        LogSystem.Error(log, $"{msg}");
                    }

                    throw new InvalidOperationException(msg);
                }
            }
        }
        else if (layout == ShaderVertexLayout.FullscreenPostFx)
        {
            if (stage == ShaderCross.ShaderStage.Vertex)
            {
                if (meta.NumInputs != 0u ||
                    resInfo.NumStorageBuffers != 0u ||
                    resInfo.NumUniformBuffers != 0u ||
                    resInfo.NumSamplers != 0u ||
                    resInfo.NumStorageTextures != 0u)
                {
                    string msg = $"Shader '{debugName}' ({entryPoint}) is incompatible with ShaderVertexLayout.FullscreenPostFx vertex bindings " +
                                 $"(inputs={meta.NumInputs} [max 0], storageBuffers={resInfo.NumStorageBuffers} [max 0], " +
                                 $"uniformBuffers={resInfo.NumUniformBuffers} [max 0], samplers={resInfo.NumSamplers} [max 0], " +
                                 $"storageTextures={resInfo.NumStorageTextures} [max 0]).";
                    if (log != null)
                    {
                        LogSystem.Error(log, $"{msg}");
                    }

                    throw new InvalidOperationException(msg);
                }
            }
            else if (stage == ShaderCross.ShaderStage.Fragment)
            {
                if (resInfo.NumSamplers > 2u ||
                    resInfo.NumStorageBuffers != 0u ||
                    resInfo.NumStorageTextures != 0u ||
                    resInfo.NumUniformBuffers > 1u)
                {
                    string msg = $"Shader '{debugName}' ({entryPoint}) is incompatible with ShaderVertexLayout.FullscreenPostFx fragment bindings " +
                                 $"(samplers={resInfo.NumSamplers} [max 2], storageBuffers={resInfo.NumStorageBuffers} [max 0], " +
                                 $"storageTextures={resInfo.NumStorageTextures} [max 0], uniformBuffers={resInfo.NumUniformBuffers} [max 1]).";
                    if (log != null)
                    {
                        LogSystem.Error(log, $"{msg}");
                    }

                    throw new InvalidOperationException(msg);
                }
            }
        }
    }

    private static nint CreatePipeline(
        ref GpuContext ctx,
        nint vs,
        nint ps,
        ShaderVertexLayout layout,
        SDL.GPUCullMode cullMode,
        int blendMode, // 0 = opaque, 1 = alpha blend, 2 = additive, 3 = multiply
        bool depthTest,
        bool depthWrite,
        SDL.GPUTextureFormat colorFormat)
    {
        var blend = new SDL.GPUColorTargetBlendState();
        if (blendMode == 1)
        {
            blend.EnableBlend = true;
            blend.SrcColorBlendFactor = SDL.GPUBlendFactor.SrcAlpha;
            blend.DstColorBlendFactor = SDL.GPUBlendFactor.OneMinusSrcAlpha;
            blend.ColorBlendOp = SDL.GPUBlendOp.Add;
            blend.SrcAlphaBlendFactor = SDL.GPUBlendFactor.One;
            blend.DstAlphaBlendFactor = SDL.GPUBlendFactor.OneMinusSrcAlpha;
            blend.AlphaBlendOp = SDL.GPUBlendOp.Add;
        }
        else if (blendMode == 2)
        {
            blend.EnableBlend = true;
            blend.SrcColorBlendFactor = SDL.GPUBlendFactor.SrcAlpha;
            blend.DstColorBlendFactor = SDL.GPUBlendFactor.One;
            blend.ColorBlendOp = SDL.GPUBlendOp.Add;
            blend.SrcAlphaBlendFactor = SDL.GPUBlendFactor.One;
            blend.DstAlphaBlendFactor = SDL.GPUBlendFactor.One;
            blend.AlphaBlendOp = SDL.GPUBlendOp.Add;
        }
        else if (blendMode == 3)
        {
            // Alpha-safe Multiply blend: shader outputs (rgb * alpha, alpha)
            blend.EnableBlend = true;
            blend.SrcColorBlendFactor = SDL.GPUBlendFactor.DstColor;
            blend.DstColorBlendFactor = SDL.GPUBlendFactor.OneMinusSrcAlpha;
            blend.ColorBlendOp = SDL.GPUBlendOp.Add;
            blend.SrcAlphaBlendFactor = SDL.GPUBlendFactor.One;
            blend.DstAlphaBlendFactor = SDL.GPUBlendFactor.OneMinusSrcAlpha;
            blend.AlphaBlendOp = SDL.GPUBlendOp.Add;
        }

        var colorTarget = new SDL.GPUColorTargetDescription
        {
            Format = colorFormat,
            BlendState = blend,
        };

        bool hasDepth = layout != ShaderVertexLayout.FullscreenPostFx;
        var depthState = new SDL.GPUDepthStencilState
        {
            CompareOp = SDL.GPUCompareOp.LessOrEqual,
            EnableDepthTest = hasDepth && depthTest,
            EnableDepthWrite = hasDepth && depthWrite,
        };

        var raster = new SDL.GPURasterizerState
        {
            FillMode = SDL.GPUFillMode.Fill,
            CullMode = cullMode,
            FrontFace = SDL.GPUFrontFace.CounterClockwise,
            EnableDepthClip = hasDepth,
        };

        var targetInfo = new SDL.GPUGraphicsPipelineTargetInfo
        {
            NumColorTargets = 1,
            ColorTargetDescriptions = (nint)(&colorTarget),
            DepthStencilFormat = hasDepth ? ctx.DepthFormat : default,
            HasDepthStencilTarget = hasDepth,
        };

        var vBufDesc = new SDL.GPUVertexBufferDescription
        {
            Slot = 0,
            Pitch = layout == ShaderVertexLayout.Rig2DMesh ? (uint)sizeof(Rig2DVertexGpu) : (uint)sizeof(Vertex3D),
            InputRate = SDL.GPUVertexInputRate.Vertex,
        };

        SDL.GPUVertexAttribute* attrs = stackalloc SDL.GPUVertexAttribute[7];
        SDL.GPUVertexInputState vertInput = default;
        if (layout == ShaderVertexLayout.Mesh3D)
        {
            attrs[0] = new SDL.GPUVertexAttribute { Location = 0, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float3, Offset = 0 };
            attrs[1] = new SDL.GPUVertexAttribute { Location = 1, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float3, Offset = 12 };
            attrs[2] = new SDL.GPUVertexAttribute { Location = 2, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float2, Offset = 24 };
            attrs[3] = new SDL.GPUVertexAttribute { Location = 3, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Ubyte4Norm, Offset = 32 };
            attrs[4] = new SDL.GPUVertexAttribute { Location = 4, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Uint, Offset = 36 };
            attrs[5] = new SDL.GPUVertexAttribute { Location = 5, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float4, Offset = 40 };
            attrs[6] = new SDL.GPUVertexAttribute { Location = 6, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float2, Offset = 56 };
            vertInput = new SDL.GPUVertexInputState
            {
                NumVertexBuffers = 1,
                VertexBufferDescriptions = (nint)(&vBufDesc),
                NumVertexAttributes = 7,
                VertexAttributes = (nint)attrs,
            };
        }
        else if (layout == ShaderVertexLayout.Rig2DMesh)
        {
            attrs[0] = new SDL.GPUVertexAttribute { Location = 0, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float3, Offset = 0 };
            attrs[1] = new SDL.GPUVertexAttribute { Location = 1, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float2, Offset = 12 };
            attrs[2] = new SDL.GPUVertexAttribute { Location = 2, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Ubyte4Norm, Offset = 20 };
            attrs[3] = new SDL.GPUVertexAttribute { Location = 3, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Ubyte4Norm, Offset = 24 };
            attrs[4] = new SDL.GPUVertexAttribute { Location = 4, BufferSlot = 0, Format = SDL.GPUVertexElementFormat.Float, Offset = 28 };
            vertInput = new SDL.GPUVertexInputState
            {
                NumVertexBuffers = 1,
                VertexBufferDescriptions = (nint)(&vBufDesc),
                NumVertexAttributes = 5,
                VertexAttributes = (nint)attrs,
            };
        }

        var pipeInfo = new SDL.GPUGraphicsPipelineCreateInfo
        {
            VertexShader = vs,
            FragmentShader = ps,
            VertexInputState = vertInput,
            PrimitiveType = SDL.GPUPrimitiveType.TriangleList,
            RasterizerState = raster,
            DepthStencilState = depthState,
            TargetInfo = targetInfo,
        };

        nint pipe = SDL.CreateGPUGraphicsPipeline(ctx.Device, in pipeInfo);
        if (pipe == nint.Zero)
        {
            throw new InvalidOperationException($"SDL_CreateGPUGraphicsPipeline failed: {SDL.GetError()}");
        }

        return pipe;
    }
}

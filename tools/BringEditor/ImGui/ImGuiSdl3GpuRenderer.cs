using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEditor.UI;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Gpu;
using Hexa.NET.ImGui;
using SDL3;

namespace BringEditor.ImGuiBackend;

/// <summary>
/// Pure-C# SDL3_gpu + SDL_shadercross renderer for Dear ImGui (Hexa.NET.ImGui 2.2.9 / ImGui 1.92 dynamic texture API).
/// Supports rendering ImGui draw lists directly onto the swapchain OR into <see cref="GpuContext.CaptureColorTexture"/>
/// for deterministic <c>--verify-render</c> screenshots, rendering secondary multi-monitor tear-off OS viewports on the
/// shared <c>SDL_GPUDevice</c>, and binding Bring Engine's live <c>SceneColorTexture</c> directly inside an
/// <c>ImGui.Image</c> viewport.
/// </summary>
public sealed unsafe class ImGuiSdl3GpuRenderer
{
    public const ulong ViewportTextureId = 1UL;

    private struct TextureEntry
    {
        public nint SdlTexture;
        public int Width;
        public int Height;
        public bool Owned;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ViewportRendererData
    {
        public nint Window;
        public SDL.GPUTextureFormat SwapchainFormat;
        public byte Claimed;
    }

    private static ImGuiSdl3GpuRenderer? s_activeViewportRenderer;

    private nint _device;
    private nint _mainWindow;
    private SDL.GPUTextureFormat _swapchainFormat;
    private SDL.GPUPresentMode _preferredPresentMode = SDL.GPUPresentMode.VSync;
    private nint _defaultWhiteTexture;
    private nint _vertexShader;
    private nint _fragmentShader;
    private nint _pipeline;
    private nint _sampler;

    private nint _vertexBuffer;
    private uint _vertexBufferBytes;
    private nint _indexBuffer;
    private uint _indexBufferBytes;
    private nint _transferBuffer;
    private uint _transferBufferBytes;

    private readonly Dictionary<ulong, TextureEntry> _textures = new();
    private readonly Dictionary<SDL.GPUTextureFormat, nint> _extraPipelines = new();
    private readonly HashSet<nint> _claimedSecondaryWindows = new();
    private readonly HashSet<nint> _allocatedRendererData = new();
    private ulong _nextTextureId = 16UL;
    private bool _initialized;
    private bool _multiViewportInitialized;

    public bool IsInitialized => _initialized;

    public bool IsMultiViewportInitialized => _multiViewportInitialized;

    public int ClaimedSecondaryWindowCount => _claimedSecondaryWindows.Count;

    public static ImTextureRef MakeTextureRef(ulong id) => new ImTextureRef(null, new ImTextureID((nuint)id));

    public void Initialize(in GpuContext gpu, string? shadersDir = null)
    {
        if (_initialized)
        {
            return;
        }

        if (gpu.Device == nint.Zero)
        {
            throw new InvalidOperationException("Cannot initialize ImGuiSdl3GpuRenderer without a valid SDL GPU device.");
        }

        _device = gpu.Device;
        _mainWindow = gpu.Window;
        _swapchainFormat = gpu.SwapchainFormat;
        _preferredPresentMode = gpu.ActivePresentMode;
        _defaultWhiteTexture = gpu.DefaultWhiteTexture;

        string shaderPath = ResolveShaderPath(shadersDir);
        string hlsl = File.ReadAllText(shaderPath);

        try
        {
            _vertexShader = CompileStage(_device, hlsl, "VSMain", ShaderCross.ShaderStage.Vertex);
            _fragmentShader = CompileStage(_device, hlsl, "PSMain", ShaderCross.ShaderStage.Fragment);
            _pipeline = CreateImGuiPipeline(_device, _vertexShader, _fragmentShader, gpu.SwapchainFormat);

            var sampInfo = new SDL.GPUSamplerCreateInfo
            {
                MinFilter = SDL.GPUFilter.Linear,
                MagFilter = SDL.GPUFilter.Linear,
                MipmapMode = SDL.GPUSamplerMipmapMode.Nearest,
                AddressModeU = SDL.GPUSamplerAddressMode.ClampToEdge,
                AddressModeV = SDL.GPUSamplerAddressMode.ClampToEdge,
                AddressModeW = SDL.GPUSamplerAddressMode.ClampToEdge,
            };
            _sampler = SDL.CreateGPUSampler(_device, in sampInfo);
            if (_sampler == nint.Zero)
            {
                throw new InvalidOperationException($"SDL_CreateGPUSampler(ImGui) failed: {SDL.GetError()}");
            }

            _initialized = true;

            if (ImGui.GetCurrentContext().Handle != null &&
                (ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0)
            {
                RegisterMultiViewportCallbacks();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Registers <see cref="ImGuiPlatformIO"/> renderer viewport callbacks and sets
    /// <see cref="ImGuiBackendFlags.RendererHasViewports"/> when <see cref="ImGuiConfigFlags.ViewportsEnable"/>
    /// is active on the current Dear ImGui context. Safe and idempotent to call multiple times.
    /// </summary>
    public void RegisterMultiViewportCallbacks()
    {
        if (!_initialized || _device == nint.Zero || ImGui.GetCurrentContext().Handle == null)
        {
            return;
        }

        ImGuiIOPtr io = ImGui.GetIO();
        if ((io.ConfigFlags & ImGuiConfigFlags.ViewportsEnable) == 0)
        {
            return;
        }

        s_activeViewportRenderer = this;
        io.BackendFlags |= ImGuiBackendFlags.RendererHasViewports;

        ImGuiPlatformIOPtr platformIo = ImGui.GetPlatformIO();
        platformIo.RendererCreateWindow = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, void>)&RendererCreateWindowCallback;
        platformIo.RendererDestroyWindow = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, void>)&RendererDestroyWindowCallback;
        platformIo.RendererSetWindowSize = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, Vector2, void>)&RendererSetWindowSizeCallback;
        platformIo.RendererRenderWindow = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, void*, void>)&RendererRenderWindowCallback;
        platformIo.RendererSwapBuffers = null;

        _multiViewportInitialized = true;
    }

    /// <summary>
    /// Updates and renders all secondary Dear ImGui OS platform viewports when multi-viewport mode is enabled.
    /// Safely no-ops when uninitialized, in headless/capture mode, or when <see cref="ImGuiConfigFlags.ViewportsEnable"/>
    /// or platform/renderer viewport flags are disabled.
    /// </summary>
    public void RenderPlatformWindows(bool isHeadless = false)
    {
        if (isHeadless || !_initialized || _device == nint.Zero || ImGui.GetCurrentContext().Handle == null)
        {
            return;
        }

        ImGuiIOPtr io = ImGui.GetIO();
        if ((io.ConfigFlags & ImGuiConfigFlags.ViewportsEnable) == 0)
        {
            return;
        }

        if ((io.BackendFlags & ImGuiBackendFlags.PlatformHasViewports) == 0 ||
            (io.BackendFlags & ImGuiBackendFlags.RendererHasViewports) == 0)
        {
            return;
        }

        ImGui.UpdatePlatformWindows();
        ImGui.RenderPlatformWindowsDefault();
    }

    public void SetExternalTexture(ulong id, nint sdlTexture, int width, int height)
    {
        if (sdlTexture == nint.Zero)
        {
            _textures.Remove(id);
            return;
        }

        _textures[id] = new TextureEntry
        {
            SdlTexture = sdlTexture,
            Width = width,
            Height = height,
            Owned = false,
        };
    }

    /// <summary>
    /// Creates an owned <c>R8G8B8A8Unorm</c> GPU texture for editor thumbnails/previews and returns its ImGui texture ID,
    /// or <c>0</c> if the renderer is uninitialized or upload fails.
    /// </summary>
    public ulong UploadOwnedRgbaTexture(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (!_initialized || _device == nint.Zero || width <= 0 || height <= 0)
        {
            return 0UL;
        }

        long expectedBytes = (long)width * height * 4L;
        if (expectedBytes <= 0L || expectedBytes > int.MaxValue || rgba.Length < (int)expectedBytes)
        {
            return 0UL;
        }

        var texInfo = new SDL.GPUTextureCreateInfo
        {
            Type = SDL.GPUTextureType.TextureType2D,
            Format = SDL.GPUTextureFormat.R8G8B8A8Unorm,
            Usage = SDL.GPUTextureUsageFlags.Sampler,
            Width = (uint)width,
            Height = (uint)height,
            LayerCountOrDepth = 1u,
            NumLevels = 1u,
            SampleCount = SDL.GPUSampleCount.SampleCount1,
        };

        nint gpuTex = SDL.CreateGPUTexture(_device, in texInfo);
        if (gpuTex == nint.Zero)
        {
            return 0UL;
        }

        uint uploadBytes = (uint)expectedBytes;
        var tbInfo = new SDL.GPUTransferBufferCreateInfo
        {
            Usage = SDL.GPUTransferBufferUsage.Upload,
            Size = uploadBytes,
        };
        nint tb = SDL.CreateGPUTransferBuffer(_device, in tbInfo);
        if (tb == nint.Zero)
        {
            SDL.ReleaseGPUTexture(_device, gpuTex);
            return 0UL;
        }

        bool isMapped = false;
        bool uploaded = false;
        try
        {
            nint mapped = SDL.MapGPUTransferBuffer(_device, tb, false);
            if (mapped != nint.Zero)
            {
                isMapped = true;
                fixed (byte* src = rgba)
                {
                    Buffer.MemoryCopy(src, (void*)mapped, uploadBytes, uploadBytes);
                }

                SDL.UnmapGPUTransferBuffer(_device, tb);
                isMapped = false;

                nint cmd = SDL.AcquireGPUCommandBuffer(_device);
                if (cmd != nint.Zero)
                {
                    nint copyPass = SDL.BeginGPUCopyPass(cmd);
                    if (copyPass != nint.Zero)
                    {
                        var srcInfo = new SDL.GPUTextureTransferInfo
                        {
                            TransferBuffer = tb,
                            Offset = 0u,
                            PixelsPerRow = (uint)width,
                            RowsPerLayer = (uint)height,
                        };
                        var dstRegion = new SDL.GPUTextureRegion
                        {
                            Texture = gpuTex,
                            X = 0u,
                            Y = 0u,
                            W = (uint)width,
                            H = (uint)height,
                            D = 1u,
                        };
                        SDL.UploadToGPUTexture(copyPass, in srcInfo, in dstRegion, false);
                        SDL.EndGPUCopyPass(copyPass);
                        uploaded = true;
                    }

                    SDL.SubmitGPUCommandBuffer(cmd);
                }
            }
        }
        finally
        {
            if (isMapped)
            {
                SDL.UnmapGPUTransferBuffer(_device, tb);
            }

            SDL.ReleaseGPUTransferBuffer(_device, tb);
        }

        if (!uploaded)
        {
            SDL.ReleaseGPUTexture(_device, gpuTex);
            return 0UL;
        }

        ulong id = _nextTextureId++;
        _textures[id] = new TextureEntry
        {
            SdlTexture = gpuTex,
            Width = width,
            Height = height,
            Owned = true,
        };
        return id;
    }

    public void ReleaseOwnedTexture(ulong id)
    {
        if (id == 0UL || !_textures.TryGetValue(id, out TextureEntry entry))
        {
            return;
        }

        if (entry.Owned && entry.SdlTexture != nint.Zero && _device != nint.Zero)
        {
            SDL.ReleaseGPUTexture(_device, entry.SdlTexture);
        }

        _textures.Remove(id);
    }

    public void Render(
        ref GpuContext gpu,
        ImDrawDataPtr drawData,
        bool captureToOffscreen = false,
        uint captureWidth = 0u,
        uint captureHeight = 0u,
        bool waitForFence = true)
    {
        if (!_initialized || _device == nint.Zero || drawData.Handle == null || !drawData.Valid)
        {
            return;
        }

        _mainWindow = gpu.Window;
        _defaultWhiteTexture = gpu.DefaultWhiteTexture;
        if (_preferredPresentMode != gpu.ActivePresentMode)
        {
            _preferredPresentMode = gpu.ActivePresentMode;
            SyncSecondarySwapchainPresentModes();
        }

        nint captureTex = nint.Zero;
        uint capW = 0u;
        uint capH = 0u;
        if (captureToOffscreen)
        {
            int fbWidth = (int)(drawData.DisplaySize.X * drawData.FramebufferScale.X);
            int fbHeight = (int)(drawData.DisplaySize.Y * drawData.FramebufferScale.Y);
            uint w = captureWidth > 0u ? captureWidth : (uint)Math.Max(1, fbWidth);
            uint h = captureHeight > 0u ? captureHeight : (uint)Math.Max(1, fbHeight);
            GpuSystem.EnsureCaptureTarget(ref gpu, w, h);
            captureTex = gpu.CaptureColorTexture;
            capW = gpu.CaptureWidth;
            capH = gpu.CaptureHeight;
        }

        RenderDrawDataCore(
            drawData,
            gpu.Window,
            _pipeline,
            gpu.DefaultWhiteTexture,
            captureToOffscreen,
            captureTex,
            capW,
            capH,
            waitForFence);
    }

    private void RenderDrawDataCore(
        ImDrawDataPtr drawData,
        nint windowHandle,
        nint pipeline,
        nint defaultFallbackTexture,
        bool captureToOffscreen,
        nint captureTexture,
        uint captureWidth,
        uint captureHeight,
        bool waitForFence)
    {
        if (!_initialized || _device == nint.Zero || pipeline == nint.Zero || drawData.Handle == null || !drawData.Valid)
        {
            return;
        }

        // 1. Process Dear ImGui 1.92 dynamic texture requests (font atlas creation/updates/destruction)
        ProcessImGuiTextures(drawData);

        int fbWidth = (int)(drawData.DisplaySize.X * drawData.FramebufferScale.X);
        int fbHeight = (int)(drawData.DisplaySize.Y * drawData.FramebufferScale.Y);
        if (!captureToOffscreen)
        {
            if (fbWidth <= 0 || fbHeight <= 0)
            {
                return;
            }

            if (windowHandle == nint.Zero || (SDL.GetWindowFlags(windowHandle) & SDL.WindowFlags.Minimized) != 0)
            {
                return;
            }
        }

        uint totalVtxBytes = (uint)(drawData.TotalVtxCount * sizeof(ImDrawVert));
        uint totalIdxBytes = (uint)(drawData.TotalIdxCount * sizeof(ushort));
        bool hasGeometry = drawData.TotalVtxCount > 0 && drawData.TotalIdxCount > 0 && drawData.CmdListsCount > 0;
        if (hasGeometry)
        {
            EnsureGeometryBuffers(totalVtxBytes, totalIdxBytes);
        }

        nint cmd = SDL.AcquireGPUCommandBuffer(_device);
        if (cmd == nint.Zero)
        {
            return;
        }

        // 2. Upload all ImGui vertices & 16-bit indices in a single CopyPass (cycled so multi-viewport uploads never collide)
        if (hasGeometry)
        {
            nint mapped = SDL.MapGPUTransferBuffer(_device, _transferBuffer, true);
            if (mapped == nint.Zero)
            {
                SDL.SubmitGPUCommandBuffer(cmd);
                return;
            }

            uint idxByteOffset = AlignUp(totalVtxBytes, 16u);
            try
            {
                ImDrawVert* vtxDst = (ImDrawVert*)mapped;
                ushort* idxDst = (ushort*)((byte*)mapped + idxByteOffset);

                for (int n = 0; n < drawData.CmdListsCount; n++)
                {
                    ImDrawListPtr cmdList = drawData.CmdLists[n];
                    int vCount = cmdList.VtxBuffer.Size;
                    int iCount = cmdList.IdxBuffer.Size;
                    if (vCount > 0)
                    {
                        ulong bytes = (ulong)vCount * (ulong)sizeof(ImDrawVert);
                        Buffer.MemoryCopy(cmdList.VtxBuffer.Data, vtxDst, bytes, bytes);
                        vtxDst += vCount;
                    }

                    if (iCount > 0)
                    {
                        ulong bytes = (ulong)iCount * (ulong)sizeof(ushort);
                        Buffer.MemoryCopy(cmdList.IdxBuffer.Data, idxDst, bytes, bytes);
                        idxDst += iCount;
                    }
                }
            }
            finally
            {
                SDL.UnmapGPUTransferBuffer(_device, _transferBuffer);
            }

            nint copyPass = SDL.BeginGPUCopyPass(cmd);
            if (copyPass == nint.Zero)
            {
                SDL.SubmitGPUCommandBuffer(cmd);
                return;
            }

            var vSrc = new SDL.GPUTransferBufferLocation { TransferBuffer = _transferBuffer, Offset = 0u };
            var vDst = new SDL.GPUBufferRegion { Buffer = _vertexBuffer, Offset = 0u, Size = totalVtxBytes };
            SDL.UploadToGPUBuffer(copyPass, in vSrc, in vDst, true);

            var iSrc = new SDL.GPUTransferBufferLocation { TransferBuffer = _transferBuffer, Offset = idxByteOffset };
            var iDst = new SDL.GPUBufferRegion { Buffer = _indexBuffer, Offset = 0u, Size = totalIdxBytes };
            SDL.UploadToGPUBuffer(copyPass, in iSrc, in iDst, true);

            SDL.EndGPUCopyPass(copyPass);
        }

        // 3. Acquire output color target (swapchain or CaptureColorTexture)
        nint targetTex;
        uint targetW;
        uint targetH;

        if (captureToOffscreen)
        {
            targetTex = captureTexture;
            targetW = captureWidth;
            targetH = captureHeight;
        }
        else
        {
            if (!SDL.WaitAndAcquireGPUSwapchainTexture(cmd, windowHandle, out targetTex, out targetW, out targetH))
            {
                SDL.SubmitGPUCommandBuffer(cmd);
                return;
            }
        }

        if (targetTex == nint.Zero || targetW == 0u || targetH == 0u)
        {
            SDL.SubmitGPUCommandBuffer(cmd);
            return;
        }

        // 4. Record ImGui RenderPass
        Vector4 clearBg = EditorTheme.BgCanvas;
        var colorTarget = new SDL.GPUColorTargetInfo
        {
            Texture = targetTex,
            ClearColor = new SDL.FColor { R = clearBg.X, G = clearBg.Y, B = clearBg.Z, A = 1.0f },
            LoadOp = SDL.GPULoadOp.Clear,
            StoreOp = SDL.GPUStoreOp.Store,
            Cycle = captureToOffscreen,
        };

        nint renderPass = SDL.BeginGPURenderPass(cmd, (nint)(&colorTarget), 1, nint.Zero);
        if (renderPass == nint.Zero)
        {
            SDL.SubmitGPUCommandBuffer(cmd);
            return;
        }

        var viewport = new SDL.GPUViewport
        {
            X = 0f,
            Y = 0f,
            W = targetW,
            H = targetH,
            MinDepth = 0f,
            MaxDepth = 1f,
        };
        SDL.SetGPUViewport(renderPass, in viewport);

        if (hasGeometry)
        {
            SDL.BindGPUGraphicsPipeline(renderPass, pipeline);

            var vbBind = new SDL.GPUBufferBinding { Buffer = _vertexBuffer, Offset = 0u };
            var ibBind = new SDL.GPUBufferBinding { Buffer = _indexBuffer, Offset = 0u };
            SDL.BindGPUVertexBuffers(renderPass, 0u, (nint)(&vbBind), 1u);
            SDL.BindGPUIndexBuffer(renderPass, in ibBind, SDL.GPUIndexElementSize.IndexElementSize16Bit);

            float left = drawData.DisplayPos.X;
            float right = drawData.DisplayPos.X + drawData.DisplaySize.X;
            float top = drawData.DisplayPos.Y;
            float bottom = drawData.DisplayPos.Y + drawData.DisplaySize.Y;
            Mat4 ortho = Mat4.CreateOrtho(left, right, bottom, top, -1f, 1f);
            SDL.PushGPUVertexUniformData(cmd, 0u, (nint)(&ortho), (uint)sizeof(Mat4));

            Vector2 clipOff = drawData.DisplayPos;
            Vector2 clipScale = (drawData.DisplaySize.X > 0f && drawData.DisplaySize.Y > 0f)
                ? new Vector2((float)targetW / drawData.DisplaySize.X, (float)targetH / drawData.DisplaySize.Y)
                : drawData.FramebufferScale;
            nint boundTex = nint.Zero;

            int globalVtxOffset = 0;
            uint globalIdxOffset = 0u;

            for (int n = 0; n < drawData.CmdListsCount; n++)
            {
                ImDrawListPtr cmdList = drawData.CmdLists[n];
                for (int i = 0; i < cmdList.CmdBuffer.Size; i++)
                {
                    ImDrawCmd pcmd = cmdList.CmdBuffer[i];
                    if (pcmd.ElemCount == 0u)
                    {
                        continue;
                    }

                    Vector2 clipMin = new Vector2(
                        (pcmd.ClipRect.X - clipOff.X) * clipScale.X,
                        (pcmd.ClipRect.Y - clipOff.Y) * clipScale.Y);
                    Vector2 clipMax = new Vector2(
                        (pcmd.ClipRect.Z - clipOff.X) * clipScale.X,
                        (pcmd.ClipRect.W - clipOff.Y) * clipScale.Y);

                    if (!float.IsFinite(clipMin.X) || !float.IsFinite(clipMin.Y) ||
                        !float.IsFinite(clipMax.X) || !float.IsFinite(clipMax.Y))
                    {
                        continue;
                    }

                    if (clipMin.X < 0f)
                    {
                        clipMin.X = 0f;
                    }

                    if (clipMin.Y < 0f)
                    {
                        clipMin.Y = 0f;
                    }

                    if (clipMax.X > targetW)
                    {
                        clipMax.X = targetW;
                    }

                    if (clipMax.Y > targetH)
                    {
                        clipMax.Y = targetH;
                    }

                    if (clipMax.X <= clipMin.X || clipMax.Y <= clipMin.Y)
                    {
                        continue;
                    }

                    int sx = Math.Clamp((int)clipMin.X, 0, (int)targetW);
                    int sy = Math.Clamp((int)clipMin.Y, 0, (int)targetH);
                    int ex = Math.Clamp((int)clipMax.X, 0, (int)targetW);
                    int ey = Math.Clamp((int)clipMax.Y, 0, (int)targetH);
                    int sw = ex - sx;
                    int sh = ey - sy;
                    if (sw <= 0 || sh <= 0)
                    {
                        continue;
                    }

                    var scissor = new SDL.Rect { X = sx, Y = sy, W = sw, H = sh };
                    SDL.SetGPUScissor(renderPass, in scissor);

                    ulong texId = (ulong)pcmd.GetTexID().Handle;
                    nint sdlTex = defaultFallbackTexture;
                    if (texId != 0UL && _textures.TryGetValue(texId, out TextureEntry entry) && entry.SdlTexture != nint.Zero)
                    {
                        sdlTex = entry.SdlTexture;
                    }

                    if (sdlTex == nint.Zero)
                    {
                        continue;
                    }

                    if (sdlTex != boundTex)
                    {
                        var texBind = new SDL.GPUTextureSamplerBinding
                        {
                            Texture = sdlTex,
                            Sampler = _sampler,
                        };
                        SDL.BindGPUFragmentSamplers(renderPass, 0u, (nint)(&texBind), 1u);
                        boundTex = sdlTex;
                    }

                    SDL.DrawGPUIndexedPrimitives(
                        renderPass,
                        pcmd.ElemCount,
                        1u,
                        globalIdxOffset + pcmd.IdxOffset,
                        globalVtxOffset + (int)pcmd.VtxOffset,
                        0u);
                }

                globalVtxOffset += cmdList.VtxBuffer.Size;
                globalIdxOffset += (uint)cmdList.IdxBuffer.Size;
            }
        }

        SDL.EndGPURenderPass(renderPass);

        if (captureToOffscreen && waitForFence)
        {
            nint fence = SDL.SubmitGPUCommandBufferAndAcquireFence(cmd);
            if (fence != nint.Zero)
            {
                nint* fenceArr = stackalloc nint[1] { fence };
                SDL.WaitForGPUFences(_device, true, (nint)fenceArr, 1u);
                SDL.ReleaseGPUFence(_device, fence);
            }
        }
        else
        {
            SDL.SubmitGPUCommandBuffer(cmd);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RendererCreateWindowCallback(ImGuiViewport* viewport)
    {
        try
        {
            s_activeViewportRenderer?.OnRendererCreateWindow(viewport);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RendererDestroyWindowCallback(ImGuiViewport* viewport)
    {
        try
        {
            s_activeViewportRenderer?.OnRendererDestroyWindow(viewport);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RendererSetWindowSizeCallback(ImGuiViewport* viewport, Vector2 size)
    {
        try
        {
            s_activeViewportRenderer?.OnRendererSetWindowSize(viewport, size);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RendererRenderWindowCallback(ImGuiViewport* viewport, void* renderArg)
    {
        try
        {
            s_activeViewportRenderer?.OnRendererRenderWindow(viewport);
        }
        catch
        {
        }
    }

    private void OnRendererCreateWindow(ImGuiViewport* viewport)
    {
        if (viewport == null || !_initialized || _device == nint.Zero)
        {
            return;
        }

        nint sdlWindow = (nint)viewport->PlatformHandle;
        if (sdlWindow == nint.Zero || sdlWindow == _mainWindow)
        {
            return;
        }

        if (!SDL.ClaimWindowForGPUDevice(_device, sdlWindow))
        {
            Console.Error.WriteLine($"[BringEditor] SDL_ClaimWindowForGPUDevice failed for secondary viewport 0x{viewport->ID:X}: {SDL.GetError()}");
            viewport->RendererUserData = null;
            return;
        }

        SDL.GPUPresentMode chosenPresentMode = SDL.WindowSupportsGPUPresentMode(_device, sdlWindow, _preferredPresentMode)
            ? _preferredPresentMode
            : SDL.GPUPresentMode.VSync;
        if (SDL.WindowSupportsGPUSwapchainComposition(_device, sdlWindow, SDL.GPUSwapchainComposition.SDR))
        {
            if (!SDL.SetGPUSwapchainParameters(_device, sdlWindow, SDL.GPUSwapchainComposition.SDR, chosenPresentMode))
            {
                Console.Error.WriteLine($"[BringEditor] SDL_SetGPUSwapchainParameters({chosenPresentMode}) warning for secondary viewport 0x{viewport->ID:X}: {SDL.GetError()}");
            }
        }

        SDL.GPUTextureFormat vpFmt = SDL.GetGPUSwapchainTextureFormat(_device, sdlWindow);
        nint vpPipeline = GetOrCreatePipelineForFormat(vpFmt);
        if (vpPipeline == nint.Zero)
        {
            Console.Error.WriteLine($"[BringEditor] Failed to create ImGui GPU pipeline for secondary viewport format {vpFmt}; releasing secondary window.");
            SDL.ReleaseWindowFromGPUDevice(_device, sdlWindow);
            viewport->RendererUserData = null;
            return;
        }

        ViewportRendererData* rdata = (ViewportRendererData*)NativeMemoryTracker.AlignedAlloc((nuint)sizeof(ViewportRendererData), 64);
        rdata->Window = sdlWindow;
        rdata->SwapchainFormat = vpFmt;
        rdata->Claimed = 1;

        _allocatedRendererData.Add((nint)rdata);
        _claimedSecondaryWindows.Add(sdlWindow);
        viewport->RendererUserData = rdata;
    }

    private void OnRendererDestroyWindow(ImGuiViewport* viewport)
    {
        if (viewport == null)
        {
            return;
        }

        ViewportRendererData* rdata = (ViewportRendererData*)viewport->RendererUserData;
        viewport->RendererUserData = null;
        if (rdata == null)
        {
            return;
        }

        nint sdlWindow = rdata->Window;
        bool claimed = rdata->Claimed != 0;

        if (claimed && sdlWindow != nint.Zero && sdlWindow != _mainWindow && _device != nint.Zero)
        {
            SDL.WaitForGPUIdle(_device);
            SDL.ReleaseWindowFromGPUDevice(_device, sdlWindow);
            _claimedSecondaryWindows.Remove(sdlWindow);
        }

        FreeRendererData(rdata);
    }

    private void OnRendererSetWindowSize(ImGuiViewport* viewport, Vector2 size)
    {
        if (viewport == null || !_initialized || _device == nint.Zero)
        {
            return;
        }

        // SDL3_gpu automatically tracks swapchain size on the next WaitAndAcquireGPUSwapchainTexture call.
        _ = size;
    }

    private void OnRendererRenderWindow(ImGuiViewport* viewport)
    {
        if (viewport == null || !_initialized || _device == nint.Zero || viewport->DrawData == null)
        {
            return;
        }

        ViewportRendererData* rdata = (ViewportRendererData*)viewport->RendererUserData;
        if (rdata == null || rdata->Claimed == 0 || rdata->Window == nint.Zero)
        {
            return;
        }

        ImDrawDataPtr drawData = new ImDrawDataPtr(viewport->DrawData);
        if (!drawData.Valid)
        {
            return;
        }

        nint pipeline = GetOrCreatePipelineForFormat(rdata->SwapchainFormat);
        if (pipeline == nint.Zero)
        {
            return;
        }

        RenderDrawDataCore(
            drawData,
            rdata->Window,
            pipeline,
            _defaultWhiteTexture,
            captureToOffscreen: false,
            captureTexture: nint.Zero,
            captureWidth: 0u,
            captureHeight: 0u,
            waitForFence: false);
    }

    private void SyncSecondarySwapchainPresentModes()
    {
        if (_device == nint.Zero || _claimedSecondaryWindows.Count == 0)
        {
            return;
        }

        foreach (nint sdlWindow in _claimedSecondaryWindows)
        {
            if (sdlWindow == nint.Zero || sdlWindow == _mainWindow)
            {
                continue;
            }

            SDL.GPUPresentMode chosenMode = SDL.WindowSupportsGPUPresentMode(_device, sdlWindow, _preferredPresentMode)
                ? _preferredPresentMode
                : SDL.GPUPresentMode.VSync;
            if (SDL.WindowSupportsGPUSwapchainComposition(_device, sdlWindow, SDL.GPUSwapchainComposition.SDR))
            {
                SDL.SetGPUSwapchainParameters(_device, sdlWindow, SDL.GPUSwapchainComposition.SDR, chosenMode);
            }
        }
    }

    private nint GetOrCreatePipelineForFormat(SDL.GPUTextureFormat format)
    {
        if (format == _swapchainFormat)
        {
            return _pipeline;
        }

        if (_extraPipelines.TryGetValue(format, out nint cached) && cached != nint.Zero)
        {
            return cached;
        }

        if (_device == nint.Zero || _vertexShader == nint.Zero || _fragmentShader == nint.Zero)
        {
            return nint.Zero;
        }

        try
        {
            nint created = CreateImGuiPipeline(_device, _vertexShader, _fragmentShader, format);
            _extraPipelines[format] = created;
            return created;
        }
        catch
        {
            return nint.Zero;
        }
    }

    private void FreeRendererData(ViewportRendererData* data)
    {
        if (data == null)
        {
            return;
        }

        nint key = (nint)data;
        if (_allocatedRendererData.Remove(key))
        {
            NativeMemoryTracker.AlignedFree(data, (nuint)sizeof(ViewportRendererData));
        }
    }

    private void ProcessImGuiTextures(ImDrawDataPtr drawData)
    {
        ImVector<ImTextureDataPtr>* texList = drawData.Handle->Textures;
        if (texList == null || texList->Size <= 0)
        {
            return;
        }

        for (int i = 0; i < texList->Size; i++)
        {
            ImTextureDataPtr tex = texList->Data[i];
            if (tex.Handle == null || tex.Status == ImTextureStatus.Ok)
            {
                continue;
            }

            if (tex.Status == ImTextureStatus.WantCreate)
            {
                CreateAndUploadImGuiTexture(tex);
            }
            else if (tex.Status == ImTextureStatus.WantUpdates)
            {
                UpdateImGuiTexture(tex);
            }
            else if (tex.Status == ImTextureStatus.WantDestroy)
            {
                DestroyImGuiTexture(tex);
            }
        }
    }

    private void CreateAndUploadImGuiTexture(ImTextureDataPtr tex)
    {
        int w = tex.Width;
        int h = tex.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var info = new SDL.GPUTextureCreateInfo
        {
            Type = SDL.GPUTextureType.TextureType2D,
            Format = SDL.GPUTextureFormat.R8G8B8A8Unorm,
            Usage = SDL.GPUTextureUsageFlags.Sampler,
            Width = (uint)w,
            Height = (uint)h,
            LayerCountOrDepth = 1u,
            NumLevels = 1u,
            SampleCount = SDL.GPUSampleCount.SampleCount1,
        };

        nint gpuTex = SDL.CreateGPUTexture(_device, in info);
        if (gpuTex == nint.Zero)
        {
            throw new InvalidOperationException($"SDL_CreateGPUTexture(ImGui {w}x{h}) failed: {SDL.GetError()}");
        }

        if (!UploadImGuiTexturePixels(gpuTex, tex, 0, 0, w, h))
        {
            SDL.ReleaseGPUTexture(_device, gpuTex);
            return;
        }

        ulong id = _nextTextureId++;
        _textures[id] = new TextureEntry
        {
            SdlTexture = gpuTex,
            Width = w,
            Height = h,
            Owned = true,
        };

        tex.SetTexID(new ImTextureID((nuint)id));
        tex.SetStatus(ImTextureStatus.Ok);
    }

    private void UpdateImGuiTexture(ImTextureDataPtr tex)
    {
        ulong id = (ulong)tex.GetTexID().Handle;
        if (!_textures.TryGetValue(id, out TextureEntry entry) || entry.SdlTexture == nint.Zero)
        {
            CreateAndUploadImGuiTexture(tex);
            return;
        }

        if (entry.Width != tex.Width || entry.Height != tex.Height)
        {
            DestroyImGuiTexture(tex);
            CreateAndUploadImGuiTexture(tex);
            return;
        }

        ImTextureRect r = tex.UpdateRect;
        bool ok = (r.W > 0 && r.H > 0)
            ? UploadImGuiTexturePixels(entry.SdlTexture, tex, r.X, r.Y, r.W, r.H)
            : UploadImGuiTexturePixels(entry.SdlTexture, tex, 0, 0, tex.Width, tex.Height);

        if (ok)
        {
            tex.SetStatus(ImTextureStatus.Ok);
        }
    }

    private void DestroyImGuiTexture(ImTextureDataPtr tex)
    {
        ulong id = (ulong)tex.GetTexID().Handle;
        if (id != 0UL && _textures.TryGetValue(id, out TextureEntry entry))
        {
            if (entry.Owned && entry.SdlTexture != nint.Zero)
            {
                SDL.ReleaseGPUTexture(_device, entry.SdlTexture);
            }

            _textures.Remove(id);
        }

        tex.SetTexID(default);
        tex.SetStatus(ImTextureStatus.Destroyed);
    }

    private bool UploadImGuiTexturePixels(nint gpuTex, ImTextureDataPtr tex, int x, int y, int w, int h)
    {
        byte* srcBase = (byte*)tex.GetPixels();
        if (srcBase == null || tex.Width <= 0 || tex.Height <= 0 || w <= 0 || h <= 0)
        {
            return false;
        }

        int x0 = Math.Clamp(x, 0, tex.Width);
        int y0 = Math.Clamp(y, 0, tex.Height);
        int x1 = (int)Math.Clamp((long)x + w, 0L, tex.Width);
        int y1 = (int)Math.Clamp((long)y + h, 0L, tex.Height);
        int cw = x1 - x0;
        int ch = y1 - y0;
        if (cw <= 0 || ch <= 0)
        {
            return false;
        }

        int srcPitch = tex.GetPitch();
        bool isRgba = tex.Format == ImTextureFormat.Rgba32;
        int srcBytesPerPixel = isRgba ? 4 : 1;
        if (srcPitch < tex.Width * srcBytesPerPixel)
        {
            return false;
        }

        uint uploadBytes = (uint)(cw * ch * 4);
        var tbInfo = new SDL.GPUTransferBufferCreateInfo
        {
            Usage = SDL.GPUTransferBufferUsage.Upload,
            Size = uploadBytes,
        };
        nint tb = SDL.CreateGPUTransferBuffer(_device, in tbInfo);
        if (tb == nint.Zero)
        {
            return false;
        }

        bool isMapped = false;
        try
        {
            nint mapped = SDL.MapGPUTransferBuffer(_device, tb, false);
            if (mapped == nint.Zero)
            {
                return false;
            }

            isMapped = true;
            byte* dst = (byte*)mapped;

            for (int row = 0; row < ch; row++)
            {
                if (isRgba)
                {
                    byte* srcRow = srcBase + (y0 + row) * srcPitch + x0 * 4;
                    byte* dstRow = dst + row * cw * 4;
                    ulong rowBytes = (ulong)(cw * 4);
                    Buffer.MemoryCopy(srcRow, dstRow, rowBytes, rowBytes);
                }
                else
                {
                    byte* srcRow = srcBase + (y0 + row) * srcPitch + x0;
                    byte* dstRow = dst + row * cw * 4;
                    for (int col = 0; col < cw; col++)
                    {
                        int o = col * 4;
                        dstRow[o + 0] = 255;
                        dstRow[o + 1] = 255;
                        dstRow[o + 2] = 255;
                        dstRow[o + 3] = srcRow[col];
                    }
                }
            }

            SDL.UnmapGPUTransferBuffer(_device, tb);
            isMapped = false;

            nint cmd = SDL.AcquireGPUCommandBuffer(_device);
            if (cmd == nint.Zero)
            {
                return false;
            }

            nint copyPass = SDL.BeginGPUCopyPass(cmd);
            if (copyPass == nint.Zero)
            {
                SDL.SubmitGPUCommandBuffer(cmd);
                return false;
            }

            var srcInfo = new SDL.GPUTextureTransferInfo
            {
                TransferBuffer = tb,
                Offset = 0u,
                PixelsPerRow = (uint)cw,
                RowsPerLayer = (uint)ch,
            };
            var dstRegion = new SDL.GPUTextureRegion
            {
                Texture = gpuTex,
                X = (uint)x0,
                Y = (uint)y0,
                W = (uint)cw,
                H = (uint)ch,
                D = 1u,
            };
            SDL.UploadToGPUTexture(copyPass, in srcInfo, in dstRegion, false);
            SDL.EndGPUCopyPass(copyPass);
            return SDL.SubmitGPUCommandBuffer(cmd);
        }
        finally
        {
            if (isMapped)
            {
                SDL.UnmapGPUTransferBuffer(_device, tb);
            }

            SDL.ReleaseGPUTransferBuffer(_device, tb);
        }
    }

    private void EnsureGeometryBuffers(uint vtxBytes, uint idxBytes)
    {
        if (vtxBytes > _vertexBufferBytes)
        {
            if (_vertexBuffer != nint.Zero)
            {
                SDL.ReleaseGPUBuffer(_device, _vertexBuffer);
                _vertexBuffer = nint.Zero;
            }

            uint newSize = Math.Max(vtxBytes + 65536u, Math.Max(262144u, _vertexBufferBytes * 2u));
            _vertexBuffer = GpuSystem.CreateBuffer(_device, SDL.GPUBufferUsageFlags.Vertex, newSize);
            _vertexBufferBytes = newSize;
        }

        if (idxBytes > _indexBufferBytes)
        {
            if (_indexBuffer != nint.Zero)
            {
                SDL.ReleaseGPUBuffer(_device, _indexBuffer);
                _indexBuffer = nint.Zero;
            }

            uint newSize = Math.Max(idxBytes + 32768u, Math.Max(131072u, _indexBufferBytes * 2u));
            _indexBuffer = GpuSystem.CreateBuffer(_device, SDL.GPUBufferUsageFlags.Index, newSize);
            _indexBufferBytes = newSize;
        }

        uint neededTransfer = AlignUp(vtxBytes, 16u) + idxBytes;
        if (neededTransfer > _transferBufferBytes)
        {
            if (_transferBuffer != nint.Zero)
            {
                SDL.ReleaseGPUTransferBuffer(_device, _transferBuffer);
                _transferBuffer = nint.Zero;
            }

            uint newSize = Math.Max(neededTransfer + 65536u, Math.Max(524288u, _transferBufferBytes * 2u));
            var tbInfo = new SDL.GPUTransferBufferCreateInfo
            {
                Usage = SDL.GPUTransferBufferUsage.Upload,
                Size = newSize,
            };
            _transferBuffer = SDL.CreateGPUTransferBuffer(_device, in tbInfo);
            if (_transferBuffer == nint.Zero)
            {
                throw new InvalidOperationException($"SDL_CreateGPUTransferBuffer(ImGui {newSize}) failed: {SDL.GetError()}");
            }

            _transferBufferBytes = newSize;
        }
    }

    private static uint AlignUp(uint value, uint alignment)
    {
        return (value + (alignment - 1u)) & ~(alignment - 1u);
    }

    private static string ResolveShaderPath(string? shadersDir)
    {
        if (!string.IsNullOrEmpty(shadersDir))
        {
            string explicitPath = Path.Combine(shadersDir, "imgui.hlsl");
            if (File.Exists(explicitPath))
            {
                return explicitPath;
            }
        }

        string appPath = Path.Combine(AppContext.BaseDirectory, "Shaders", "imgui.hlsl");
        if (File.Exists(appPath))
        {
            return appPath;
        }

        string cwdPath = Path.Combine(Directory.GetCurrentDirectory(), "Shaders", "imgui.hlsl");
        if (File.Exists(cwdPath))
        {
            return cwdPath;
        }

        string repoPath = Path.Combine(Directory.GetCurrentDirectory(), "tools", "BringEditor", "Shaders", "imgui.hlsl");
        if (File.Exists(repoPath))
        {
            return repoPath;
        }

        throw new FileNotFoundException($"Could not locate imgui.hlsl (checked '{appPath}' and '{cwdPath}').");
    }

    private static nint CompileStage(nint device, string hlsl, string entryPoint, ShaderCross.ShaderStage stage)
    {
        nint spirvPtr = ShaderCross.CompileSPIRVFromHLSL(hlsl, entryPoint, stage, out nuint spirvSize);
        if (spirvPtr == nint.Zero || spirvSize == 0)
        {
            throw new InvalidOperationException($"ShaderCross.CompileSPIRVFromHLSL(imgui.hlsl:{entryPoint}) failed: {SDL.GetError()}");
        }

        try
        {
            nint metaPtr = ShaderCross.ReflectGraphicsSPIRV(spirvPtr, spirvSize, 0u);
            if (metaPtr == nint.Zero)
            {
                throw new InvalidOperationException($"ShaderCross.ReflectGraphicsSPIRV(imgui.hlsl:{entryPoint}) failed: {SDL.GetError()}");
            }

            try
            {
                ShaderCross.GraphicsShaderMetadata meta = *(ShaderCross.GraphicsShaderMetadata*)metaPtr;
                ShaderCross.GraphicsShaderResourceInfo resInfo = meta.ResourceInfo;
                nint shader = ShaderCross.CompileGraphicsShaderFromSPIRV(device, spirvPtr, spirvSize, entryPoint, stage, in resInfo, 0u);
                if (shader == nint.Zero)
                {
                    throw new InvalidOperationException($"ShaderCross.CompileGraphicsShaderFromSPIRV(imgui.hlsl:{entryPoint}) failed: {SDL.GetError()}");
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

    private static nint CreateImGuiPipeline(nint device, nint vs, nint ps, SDL.GPUTextureFormat colorFormat)
    {
        var blend = new SDL.GPUColorTargetBlendState
        {
            EnableBlend = true,
            SrcColorBlendFactor = SDL.GPUBlendFactor.SrcAlpha,
            DstColorBlendFactor = SDL.GPUBlendFactor.OneMinusSrcAlpha,
            ColorBlendOp = SDL.GPUBlendOp.Add,
            SrcAlphaBlendFactor = SDL.GPUBlendFactor.One,
            DstAlphaBlendFactor = SDL.GPUBlendFactor.OneMinusSrcAlpha,
            AlphaBlendOp = SDL.GPUBlendOp.Add,
        };

        var colorTarget = new SDL.GPUColorTargetDescription
        {
            Format = colorFormat,
            BlendState = blend,
        };

        var targetInfo = new SDL.GPUGraphicsPipelineTargetInfo
        {
            NumColorTargets = 1u,
            ColorTargetDescriptions = (nint)(&colorTarget),
            HasDepthStencilTarget = false,
        };

        var raster = new SDL.GPURasterizerState
        {
            FillMode = SDL.GPUFillMode.Fill,
            CullMode = SDL.GPUCullMode.None,
            FrontFace = SDL.GPUFrontFace.CounterClockwise,
            EnableDepthClip = false,
        };

        var vBufDesc = new SDL.GPUVertexBufferDescription
        {
            Slot = 0u,
            Pitch = (uint)sizeof(ImDrawVert),
            InputRate = SDL.GPUVertexInputRate.Vertex,
        };

        SDL.GPUVertexAttribute* attrs = stackalloc SDL.GPUVertexAttribute[3];
        attrs[0] = new SDL.GPUVertexAttribute { Location = 0u, BufferSlot = 0u, Format = SDL.GPUVertexElementFormat.Float2, Offset = 0u };
        attrs[1] = new SDL.GPUVertexAttribute { Location = 1u, BufferSlot = 0u, Format = SDL.GPUVertexElementFormat.Float2, Offset = 8u };
        attrs[2] = new SDL.GPUVertexAttribute { Location = 2u, BufferSlot = 0u, Format = SDL.GPUVertexElementFormat.Ubyte4Norm, Offset = 16u };

        var vertInput = new SDL.GPUVertexInputState
        {
            NumVertexBuffers = 1u,
            VertexBufferDescriptions = (nint)(&vBufDesc),
            NumVertexAttributes = 3u,
            VertexAttributes = (nint)attrs,
        };

        var pipeInfo = new SDL.GPUGraphicsPipelineCreateInfo
        {
            VertexShader = vs,
            FragmentShader = ps,
            VertexInputState = vertInput,
            PrimitiveType = SDL.GPUPrimitiveType.TriangleList,
            RasterizerState = raster,
            TargetInfo = targetInfo,
        };

        nint pipe = SDL.CreateGPUGraphicsPipeline(device, in pipeInfo);
        if (pipe == nint.Zero)
        {
            throw new InvalidOperationException($"SDL_CreateGPUGraphicsPipeline(ImGui) failed: {SDL.GetError()}");
        }

        return pipe;
    }

    public void Dispose()
    {
        if (_device != nint.Zero)
        {
            SDL.WaitForGPUIdle(_device);
        }

        if (_multiViewportInitialized)
        {
            if (ImGui.GetCurrentContext().Handle != null)
            {
                try
                {
                    ImGui.DestroyPlatformWindows();
                }
                catch
                {
                }

                ImGuiIOPtr io = ImGui.GetIO();
                io.BackendFlags &= ~ImGuiBackendFlags.RendererHasViewports;

                ImGuiPlatformIOPtr platformIo = ImGui.GetPlatformIO();
                platformIo.RendererCreateWindow = null;
                platformIo.RendererDestroyWindow = null;
                platformIo.RendererSetWindowSize = null;
                platformIo.RendererRenderWindow = null;
                platformIo.RendererSwapBuffers = null;
            }

            if (_device != nint.Zero && _claimedSecondaryWindows.Count > 0)
            {
                foreach (nint win in _claimedSecondaryWindows)
                {
                    if (win != nint.Zero && win != _mainWindow)
                    {
                        try
                        {
                            SDL.ReleaseWindowFromGPUDevice(_device, win);
                        }
                        catch
                        {
                        }
                    }
                }
            }

            _claimedSecondaryWindows.Clear();

            if (_allocatedRendererData.Count > 0)
            {
                foreach (nint rawPtr in _allocatedRendererData)
                {
                    if (rawPtr != nint.Zero)
                    {
                        NativeMemoryTracker.AlignedFree((void*)rawPtr, (nuint)sizeof(ViewportRendererData));
                    }
                }

                _allocatedRendererData.Clear();
            }

            if (ReferenceEquals(s_activeViewportRenderer, this))
            {
                s_activeViewportRenderer = null;
            }

            _multiViewportInitialized = false;
        }

        if (ImGui.GetCurrentContext().Handle != null)
        {
            ImGuiPlatformIOPtr platformIo = ImGui.GetPlatformIO();
            ImVector<ImTextureDataPtr> textures = platformIo.Textures;
            for (int i = 0; i < textures.Size; i++)
            {
                ImTextureDataPtr tex = textures.Data[i];
                if (tex.Handle == null)
                {
                    continue;
                }

                ulong id = (ulong)tex.GetTexID().Handle;
                if (id != 0UL && _textures.TryGetValue(id, out TextureEntry entry) && entry.Owned)
                {
                    tex.SetTexID(default);
                    tex.SetStatus(ImTextureStatus.Destroyed);
                }
            }
        }

        if (_device != nint.Zero)
        {
            SDL.WaitForGPUIdle(_device);

            foreach (KeyValuePair<ulong, TextureEntry> kvp in _textures)
            {
                if (kvp.Value.Owned && kvp.Value.SdlTexture != nint.Zero)
                {
                    SDL.ReleaseGPUTexture(_device, kvp.Value.SdlTexture);
                }
            }

            _textures.Clear();

            foreach (KeyValuePair<SDL.GPUTextureFormat, nint> kvp in _extraPipelines)
            {
                if (kvp.Value != nint.Zero)
                {
                    SDL.ReleaseGPUGraphicsPipeline(_device, kvp.Value);
                }
            }

            _extraPipelines.Clear();

            if (_transferBuffer != nint.Zero)
            {
                SDL.ReleaseGPUTransferBuffer(_device, _transferBuffer);
                _transferBuffer = nint.Zero;
            }

            if (_vertexBuffer != nint.Zero)
            {
                SDL.ReleaseGPUBuffer(_device, _vertexBuffer);
                _vertexBuffer = nint.Zero;
            }

            if (_indexBuffer != nint.Zero)
            {
                SDL.ReleaseGPUBuffer(_device, _indexBuffer);
                _indexBuffer = nint.Zero;
            }

            if (_sampler != nint.Zero)
            {
                SDL.ReleaseGPUSampler(_device, _sampler);
                _sampler = nint.Zero;
            }

            if (_pipeline != nint.Zero)
            {
                SDL.ReleaseGPUGraphicsPipeline(_device, _pipeline);
                _pipeline = nint.Zero;
            }

            if (_vertexShader != nint.Zero)
            {
                SDL.ReleaseGPUShader(_device, _vertexShader);
                _vertexShader = nint.Zero;
            }

            if (_fragmentShader != nint.Zero)
            {
                SDL.ReleaseGPUShader(_device, _fragmentShader);
                _fragmentShader = nint.Zero;
            }

            _device = nint.Zero;
        }

        _mainWindow = nint.Zero;
        _defaultWhiteTexture = nint.Zero;
        _vertexBufferBytes = 0u;
        _indexBufferBytes = 0u;
        _transferBufferBytes = 0u;
        _initialized = false;
    }
}

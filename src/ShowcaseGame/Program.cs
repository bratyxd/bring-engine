using System;
using System.IO;
using System.Runtime.InteropServices;
using BringEngine;
using BringEngine.Assets;
using BringEngine.Assets.Bundles;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Core.Profiling;
using BringEngine.Core.Storage;
using BringEngine.Core.Threading;
using BringEngine.Rendering;
using BringEngine.Rendering.Capture;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Platform;
using BringEngine.Rendering.Profiling;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.Scenes;
using BringEngine.Simulation.World;
using SDL3;
using ShowcaseGame.Simulation;
using ShowcaseGame.View;

namespace ShowcaseGame;

/// <summary>
/// Unmanaged context struct passed to Bring Engine's dedicated Logic/Update Thread callback.
/// Zero-OOP, zero managed references.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct GameLogicContext
{
    public EngineAllocators* EngAlloc;
    public GameAllocators* GameAlloc;
    public EngineWorld* World;
    public BundleManager* Bundles;
    public SceneManager* Scenes;
    public FrameProfiler* Profiler;
    public FramePacer* Pacer;
    public ProfilerOverlay* ProfOverlay;
    public GameSimState* Sim;
    public GameViewState* View;
    public float FixedAccumulator;
    public byte FixedSingleStepMode; // 1 in deterministic verify-render mode (1 exact 1/60s sim tick per frame)
    public byte ProfileScopesActive;

    // Input edge/delta/text/focus latch across 0-tick and multi-tick fixed-step frames
    public fixed ulong LatchedKeysPressed[8];
    public fixed ulong LatchedKeysReleased[8];
    public fixed ulong PrevTickKeysDown[8];
    public uint LatchedMousePressed;
    public uint LatchedMouseReleased;
    public uint PrevTickMouseDown;
    public fixed uint LatchedPadPressed[InputState.MaxGamepads];
    public fixed uint LatchedPadReleased[InputState.MaxGamepads];
    public fixed uint PrevTickPadDown[InputState.MaxGamepads];
    public float LatchedMouseDeltaX;
    public float LatchedMouseDeltaY;
    public float LatchedMouseWheelY;
    public fixed byte LatchedTextInputUtf8[InputState.MaxTextInputBytes];
    public byte LatchedTextInputLength;
    public byte PrevTickWindowUnfocused;
    public byte LatchedFocusLost;
    public byte LatchedFocusGained;
}

/// <summary>
/// Bring Arena — Complete playable reference game built with Bring Engine (CoreCLR .NET 10, Zero-OOP, Data + Systems).
///
/// Engine Defaults:
///   - Borderless Full Window by default (WindowMode.BorderlessFullscreen; toggle with F11 or pass --windowed)
///   - 2-Thread Pipelined Execution (Dedicated Logic Thread Frame N + Main/Render Thread Frame N-1)
///   - VSync ON + FPS Cap 60 (runtime toggleable: F1 Profiler, F2 VSync, F3 Cycle FPS Cap, F11 Borderless/Windowed)
///
/// Modes:
///   (default)                  : Interactive Borderless Full Window SDL3_gpu playable game (2-Thread Pipelined)
///   --windowed                 : Launch in resizable 1280x720 window instead of borderless full window
///   --headless [--ticks N]     : 100% headless deterministic simulation & zero-GC audit (ZERO SDL/GPU calls)
///   --verify-render [--out dir]: Renders Title scene + live Arena + Additive HUD + Common Profiler Overlay to PNGs
///   --fps N                    : Override initial FPS cap (0 = uncapped, default = 60)
///   --no-vsync                 : Start with VSync disabled (default = enabled)
/// </summary>
public static unsafe class Program
{
    public static int Main(string[] args)
    {
        bool headless = false;
        bool verifyRender = false;
        int ticks = 600;
        int targetFps = FramePacer.DefaultTargetFps; // 60 by default
        bool vsync = true;                           // ON by default
        WindowMode windowMode = WindowMode.BorderlessFullscreen; // Borderless Full Window by default!
        string outDir = AppContext.BaseDirectory;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--headless")
            {
                headless = true;
            }
            else if (args[i] == "--verify-render")
            {
                verifyRender = true;
            }
            else if (args[i] == "--no-vsync")
            {
                vsync = false;
            }
            else if (args[i] == "--windowed")
            {
                windowMode = WindowMode.Windowed;
            }
            else if (args[i] == "--fps" && i + 1 < args.Length)
            {
                int.TryParse(args[++i], out targetFps);
            }
            else if (args[i] == "--ticks" && i + 1 < args.Length)
            {
                int.TryParse(args[++i], out ticks);
            }
            else if (args[i] == "--out" && i + 1 < args.Length)
            {
                outDir = args[++i];
            }
        }

        if (!AgentCaptureSystem.ParseArgsAndEnv(args, out AgentCaptureConfig captureConfig, out string captureErr))
        {
            Console.Error.WriteLine($"[ERROR] Invalid capture arguments: {captureErr}");
            return 1;
        }

        if (headless)
        {
            return RunHeadlessVerification(ticks);
        }

        return RunPipelinedGame(verifyRender, outDir, targetFps, vsync, windowMode, in captureConfig);
    }

    private static int RunHeadlessVerification(int ticks)
    {
        Console.WriteLine($"{EngineInfo.Name} v{EngineInfo.Version} - ShowcaseGame Headless Determinism & Zero-GC Audit");
        NativeMemoryTracker.ResetStatsForTest();

        ulong hash1 = RunSingleHeadlessPass(ticks, checkZeroGc: true, out int score1, out int wave1, out long gcBytes);
        ulong hash2 = RunSingleHeadlessPass(ticks, checkZeroGc: false, out int score2, out int wave2, out _);

        Console.WriteLine($"  Run 1: ticks={ticks}, score={score1}, wave={wave1}, hash=0x{hash1:X16}, hotLoopGcBytes={gcBytes}");
        Console.WriteLine($"  Run 2: ticks={ticks}, score={score2}, wave={wave2}, hash=0x{hash2:X16}");
        Console.WriteLine($"  Native leaks after teardown: {NativeMemoryTracker.LiveBytes} bytes ({NativeMemoryTracker.LiveBlocks} blocks)");

        if (hash1 != hash2)
        {
            Console.WriteLine("  [FAIL] Determinism mismatch!");
            return 1;
        }
        if (gcBytes != 0)
        {
            Console.WriteLine($"  [FAIL] Hot loop allocated {gcBytes} GC bytes!");
            return 1;
        }
        if (NativeMemoryTracker.LiveBytes != 0)
        {
            Console.WriteLine("  [FAIL] Native memory leak!");
            return 1;
        }
        if (score1 <= 0)
        {
            Console.WriteLine("  [FAIL] Expected positive gameplay score during scripted play!");
            return 1;
        }

        Console.WriteLine("  [PASS] Bit-exact headless determinism, zero GC hot loop, and zero native leaks verified!");
        return 0;
    }

    private static ulong RunSingleHeadlessPass(int ticks, bool checkZeroGc, out int finalScore, out int finalWave, out long gcAllocated)
    {
        var gameAlloc = GameAllocators.Create();
        var sim = GameSimState.Create(ref gameAlloc.Persistent, seed: 20260417UL);
        InputState input = default;
        Fix32 dt = Fix32.FromRatio(1, 60);

        GameSimSystems.StepFixed(ref sim, in input, dt);

        long gcBefore = checkZeroGc ? GC.GetAllocatedBytesForCurrentThread() : 0;
        for (int t = 0; t < ticks; t++)
        {
            gameAlloc.BeginFrame();
            FeedScriptedGameplayInput(ref input, t);
            GameSimSystems.StepFixed(ref sim, in input, dt);
        }
        long gcAfter = checkZeroGc ? GC.GetAllocatedBytesForCurrentThread() : 0;

        gcAllocated = gcAfter - gcBefore;
        finalScore = sim.Score;
        finalWave = sim.Wave;
        ulong hash = GameSimSystems.ComputeStateHash(in sim);

        gameAlloc.Dispose();
        return hash;
    }

    private static void FeedScriptedGameplayInput(ref InputState input, int tick)
    {
        input.BeginFrame();
        int phase = (tick / 45) % 4;
        input.SetKey(KeyCode.D, phase == 0);
        input.SetKey(KeyCode.W, phase == 1);
        input.SetKey(KeyCode.A, phase == 2);
        input.SetKey(KeyCode.S, phase == 3);
        input.SetKey(KeyCode.Space, tick % 70 == 15);
    }

    /// <summary>
    /// Runs one deterministic simulation + view-sync + core-systems tick without GPU packet extraction.
    /// Shared by RunLogicFrame (2-thread pipelined frames) and --verify-render CPU warmup fast-forward.
    /// ZERO SDL3 or GPU calls allowed here.
    /// </summary>
    private static void StepLogicSimulationAndView(GameLogicContext* ctx, in PipelineFrameInput frameIn, FrameProfiler* prof)
    {
        ref var engAlloc = ref *ctx->EngAlloc;
        ref var gameAlloc = ref *ctx->GameAlloc;
        ref var world = ref *ctx->World;
        ref var bundles = ref *ctx->Bundles;
        ref var scenes = ref *ctx->Scenes;

        gameAlloc.BeginFrame();
        world.Input = frameIn.Input;
        LatchInputEdges(ctx, in frameIn.Input);

        const float FixedStep = 1f / 60f;
        Fix32 fixedDt = Fix32.FromRatio(1, 60);

        int simScope = prof != null ? ProfilerSystem.BeginScope(ref *prof, "Sim") : -1;
        if (ctx->FixedSingleStepMode != 0)
        {
            InputState tickInput = ConsumeLatchedTickInput(ctx, in frameIn.Input);
            if (ctx->View->Mode == 1)
            {
                GameSimSystems.StepFixed(ref *ctx->Sim, in tickInput, fixedDt);
            }
        }
        else
        {
            ctx->FixedAccumulator += frameIn.DeltaTime;
            while (ctx->FixedAccumulator >= FixedStep)
            {
                InputState tickInput = ConsumeLatchedTickInput(ctx, in frameIn.Input);
                if (ctx->View->Mode == 1)
                {
                    GameSimSystems.StepFixed(ref *ctx->Sim, in tickInput, fixedDt);
                }

                ctx->FixedAccumulator -= FixedStep;
            }
        }
        if (simScope >= 0)
        {
            ProfilerSystem.EndScope(ref *prof, simScope);
        }

        int viewScope = prof != null ? ProfilerSystem.BeginScope(ref *prof, "View") : -1;
        ctx->View->CachedRenderStats = frameIn.PrevRenderStats;
        SceneSystem.ViewSyncActiveScenes(ref scenes, ref world, ref engAlloc, ref bundles, frameIn.DeltaTime);
        ProfilerOverlaySystem.Update(ref *ctx->ProfOverlay, ref world, in *ctx->Profiler, in frameIn.PrevRenderStats, in *ctx->Pacer, frameIn.ViewportWidth, frameIn.ViewportHeight);
        if (viewScope >= 0)
        {
            ProfilerSystem.EndScope(ref *prof, viewScope);
        }

        int coreScope = prof != null ? ProfilerSystem.BeginScope(ref *prof, "Core") : -1;
        EngineWorldSystem.StepCoreSystems(ref world, ref engAlloc, frameIn.DeltaTime, frameIn.ViewportWidth, frameIn.ViewportHeight);
        if (coreScope >= 0)
        {
            ProfilerSystem.EndScope(ref *prof, coreScope);
        }
    }

    /// <summary>
    /// Logic/Update Thread entry point (runs Frame N concurrently with Main/Render Thread submitting Frame N-1!).
    /// ZERO SDL3 or GPU calls allowed here.
    /// </summary>
    private static void RunLogicFrame(void* userCtx, ref PipelineFrameInput frameIn, ref RenderPacket outPacket)
    {
        GameLogicContext* ctx = (GameLogicContext*)userCtx;
        ref var engAlloc = ref *ctx->EngAlloc;
        ref var world = ref *ctx->World;
        FrameProfiler* prof = ctx->ProfileScopesActive != 0 ? ctx->Profiler : null;

        StepLogicSimulationAndView(ctx, in frameIn, prof);

        // Extract immutable Frame N RenderPacket into engAlloc.Frame (pure CPU, zero GPU calls!)
        BatchRenderer.ExtractRenderPacket(
            in frameIn.BuiltinShaders, in world, in ctx->View->Lighting, in ctx->View->PostFx,
            ref engAlloc.Frame, ref engAlloc.Scratch, out outPacket, prof);
    }

    private static void LatchInputEdges(GameLogicContext* ctx, in InputState src)
    {
        for (int w = 0; w < 8; w++)
        {
            ulong down = src.KeysDown[w];
            ulong prev = src.KeysPrev[w];
            ctx->LatchedKeysPressed[w] |= down & ~prev;
            ctx->LatchedKeysReleased[w] |= ~down & prev;
        }
        ctx->LatchedMousePressed |= src.MouseButtonsDown & ~src.MouseButtonsPrev;
        ctx->LatchedMouseReleased |= ~src.MouseButtonsDown & src.MouseButtonsPrev;
        for (int g = 0; g < InputState.MaxGamepads; g++)
        {
            GamepadState gp = src.GetGamepad(g);
            ctx->LatchedPadPressed[g] |= gp.ButtonsDown & ~gp.ButtonsPrev;
            ctx->LatchedPadReleased[g] |= ~gp.ButtonsDown & gp.ButtonsPrev;
        }
        ctx->LatchedMouseDeltaX += src.MouseDeltaX;
        ctx->LatchedMouseDeltaY += src.MouseDeltaY;
        ctx->LatchedMouseWheelY += src.MouseWheelY;

        if (src.TextInputLength > 0)
        {
            int startLen = ctx->LatchedTextInputLength;
            int avail = InputState.MaxTextInputBytes - startLen;
            if (avail > 0)
            {
                int srcLen = src.TextInputLength;
                bool truncated = srcLen > avail;
                int copy = truncated ? avail : srcLen;
                for (int i = 0; i < copy; i++)
                {
                    ctx->LatchedTextInputUtf8[startLen + i] = src.TextInputUtf8[i];
                }

                int newLen = startLen + copy;
                if (truncated)
                {
                    newLen = TrimToUtf8RuneBoundary(ctx->LatchedTextInputUtf8, startLen, newLen);
                }

                ctx->LatchedTextInputLength = (byte)newLen;
            }
        }

        if (src.WasWindowFocusLost)
        {
            ctx->LatchedFocusLost = 1;
        }

        if (src.WasWindowFocusGained)
        {
            ctx->LatchedFocusGained = 1;
        }
    }

    private static int TrimToUtf8RuneBoundary(byte* buf, int start, int end)
    {
        if (end <= start)
        {
            return start;
        }

        int minSearch = end - 4;
        if (minSearch < start)
        {
            minSearch = start;
        }

        int idx = end - 1;
        while (idx >= minSearch && (buf[idx] & 0xC0) == 0x80)
        {
            idx--;
        }

        if (idx < minSearch)
        {
            return minSearch;
        }

        byte lead = buf[idx];
        int expected;
        if ((lead & 0x80) == 0)
        {
            expected = 1;
        }
        else if ((lead & 0xE0) == 0xC0)
        {
            expected = 2;
        }
        else if ((lead & 0xF0) == 0xE0)
        {
            expected = 3;
        }
        else if ((lead & 0xF8) == 0xF0)
        {
            expected = 4;
        }
        else
        {
            return idx;
        }

        int actual = end - idx;
        if (actual < expected)
        {
            return idx;
        }

        if (actual > expected)
        {
            return idx + expected;
        }

        return end;
    }

    private static InputState ConsumeLatchedTickInput(GameLogicContext* ctx, in InputState src)
    {
        InputState tick = src;
        for (int w = 0; w < 8; w++)
        {
            ulong pressed = ctx->LatchedKeysPressed[w];
            ulong released = ctx->LatchedKeysReleased[w] & ~pressed;
            ulong down = (tick.KeysDown[w] | pressed) & ~released;
            ulong prev = (ctx->PrevTickKeysDown[w] & ~pressed) | released;
            tick.KeysDown[w] = down;
            tick.KeysPrev[w] = prev;
            ctx->PrevTickKeysDown[w] = down;
            ctx->LatchedKeysPressed[w] = 0;
            ctx->LatchedKeysReleased[w] = (ctx->LatchedKeysReleased[w] & pressed) & ~src.KeysDown[w];
        }

        uint mPressed = ctx->LatchedMousePressed;
        uint mReleased = ctx->LatchedMouseReleased & ~mPressed;
        uint mDown = (tick.MouseButtonsDown | mPressed) & ~mReleased;
        uint mPrev = (ctx->PrevTickMouseDown & ~mPressed) | mReleased;
        tick.MouseButtonsDown = mDown;
        tick.MouseButtonsPrev = mPrev;
        ctx->PrevTickMouseDown = mDown;
        ctx->LatchedMousePressed = 0;
        ctx->LatchedMouseReleased = (ctx->LatchedMouseReleased & mPressed) & ~src.MouseButtonsDown;

        ConsumePadLatch(ref tick.Gamepad0, src.Gamepad0.ButtonsDown, ref ctx->LatchedPadPressed[0], ref ctx->LatchedPadReleased[0], ref ctx->PrevTickPadDown[0]);
        ConsumePadLatch(ref tick.Gamepad1, src.Gamepad1.ButtonsDown, ref ctx->LatchedPadPressed[1], ref ctx->LatchedPadReleased[1], ref ctx->PrevTickPadDown[1]);
        ConsumePadLatch(ref tick.Gamepad2, src.Gamepad2.ButtonsDown, ref ctx->LatchedPadPressed[2], ref ctx->LatchedPadReleased[2], ref ctx->PrevTickPadDown[2]);
        ConsumePadLatch(ref tick.Gamepad3, src.Gamepad3.ButtonsDown, ref ctx->LatchedPadPressed[3], ref ctx->LatchedPadReleased[3], ref ctx->PrevTickPadDown[3]);

        tick.MouseDeltaX = ctx->LatchedMouseDeltaX;
        tick.MouseDeltaY = ctx->LatchedMouseDeltaY;
        tick.MouseWheelY = ctx->LatchedMouseWheelY;
        ctx->LatchedMouseDeltaX = 0f;
        ctx->LatchedMouseDeltaY = 0f;
        ctx->LatchedMouseWheelY = 0f;

        byte textLen = ctx->LatchedTextInputLength;
        tick.TextInputLength = textLen;
        for (int i = 0; i < textLen; i++)
        {
            tick.TextInputUtf8[i] = ctx->LatchedTextInputUtf8[i];
        }

        ctx->LatchedTextInputLength = 0;

        if (ctx->PrevTickWindowUnfocused == 0 && ctx->LatchedFocusLost != 0)
        {
            tick.WindowUnfocused = 1;
            tick.WindowUnfocusedPrev = 0;
            ctx->LatchedFocusLost = 0;
        }
        else if (ctx->PrevTickWindowUnfocused != 0 && ctx->LatchedFocusGained != 0)
        {
            tick.WindowUnfocused = 0;
            tick.WindowUnfocusedPrev = 1;
            ctx->LatchedFocusGained = 0;
        }
        else if (ctx->LatchedFocusLost != 0)
        {
            tick.WindowUnfocused = 1;
            tick.WindowUnfocusedPrev = 0;
            ctx->LatchedFocusLost = 0;
        }
        else if (ctx->LatchedFocusGained != 0)
        {
            tick.WindowUnfocused = 0;
            tick.WindowUnfocusedPrev = 1;
            ctx->LatchedFocusGained = 0;
        }
        else
        {
            tick.WindowUnfocused = src.WindowUnfocused;
            tick.WindowUnfocusedPrev = ctx->PrevTickWindowUnfocused;
        }
        ctx->PrevTickWindowUnfocused = tick.WindowUnfocused;

        return tick;
    }

    private static void ConsumePadLatch(ref GamepadState pad, uint srcDown, ref uint pressedLatch, ref uint releasedLatch, ref uint prevDown)
    {
        uint pressed = pressedLatch;
        uint released = releasedLatch & ~pressed;
        uint down = (pad.ButtonsDown | pressed) & ~released;
        uint prev = (prevDown & ~pressed) | released;
        pad.ButtonsDown = down;
        pad.ButtonsPrev = prev;
        prevDown = down;
        pressedLatch = 0;
        releasedLatch = (releasedLatch & pressed) & ~srcDown;
    }

    private static int RunPipelinedGame(
        bool verifyRender,
        string outDir,
        int targetFps,
        bool vsync,
        WindowMode windowMode,
        in AgentCaptureConfig captureConfig)
    {
        Console.WriteLine($"{EngineInfo.Name} v{EngineInfo.Version} - Bring Arena ({(verifyRender ? "Verify Render Mode" : windowMode.ToString())}, 2-Thread Pipelined, VSync={(vsync ? "ON" : "OFF")}, FPS Cap={(targetFps > 0 ? targetFps.ToString() : "Uncapped")})");
        NativeMemoryTracker.ResetStatsForTest();

        var engAlloc = EngineAllocators.Create(
            persistentBytes: 12 * 1024 * 1024,
            frameBytes: 4 * 1024 * 1024,
            scratchBytes: 8 * 1024 * 1024,
            dynamicBytes: 4 * 1024 * 1024);

        GameAllocators gameAlloc = default;
        bool hasGameAlloc = false;
        LogState* log = null;
        bool logStarted = false;
        SaveSystemState* save = null;
        bool saveStarted = false;
        CaptureSystemState* capture = null;
        bool captureStarted = false;
        AgentTestSession* agentSession = null;
        bool agentSessionStarted = false;
        EngineWorld* world = null;
        bool worldInitialized = false;
        BundleManager* bundles = null;
        bool bundlesInitialized = false;
        SceneManager* scenes = null;
        bool scenesInitialized = false;
        ProfilerOverlay* profOverlay = null;
        bool overlayCreated = false;
        EnginePipelineState* pipeline = null;
        GpuContext* gpu = null;
        bool gpuInitialized = false;
        PlatformWindow window = default;

        try
        {
            gameAlloc = GameAllocators.Create();
            hasGameAlloc = true;

            // Keep top-level structs in native Persistent memory so pointers passed to Logic Thread stay 100% pinned & stable!
            log = engAlloc.Persistent.Alloc<LogState>(1, 64);
            LogSystem.Start(log, ref engAlloc.Persistent, appName: "BringArena", defaultFileName: "engine.log", minLevel: LogLevel.Info, mirrorToConsole: false);
            logStarted = true;

            save = engAlloc.Persistent.Alloc<SaveSystemState>(1, 64);
            SaveSystem.Start(save, ref engAlloc.Persistent, appName: "BringArena", log: log);
            saveStarted = true;

            capture = engAlloc.Persistent.Alloc<CaptureSystemState>(1, 64);
            CaptureSystem.Start(capture, ref engAlloc.Persistent, log: log);
            captureStarted = true;

            agentSession = engAlloc.Persistent.Alloc<AgentTestSession>(1, 64);
            if (!verifyRender && captureConfig.IsAnyCaptureFeatureActive)
            {
                if (!AgentCaptureSystem.StartSession(agentSession, capture, in captureConfig, log, out string sessionErr))
                {
                    Console.Error.WriteLine($"[ERROR] Failed starting agent capture session: {sessionErr}");
                    return 1;
                }

                agentSessionStarted = true;
            }

            world = engAlloc.Persistent.Alloc<EngineWorld>(1, 64);
            *world = EngineWorld.Create(ref engAlloc.Persistent, maxEntities: 8192, maxParticles: 8192);
            worldInitialized = true;

            bundles = engAlloc.Persistent.Alloc<BundleManager>(1, 64);
            *bundles = BundleManager.Create(ref engAlloc.Persistent, maxBundles: 16, log: log);
            bundlesInitialized = true;

            scenes = engAlloc.Persistent.Alloc<SceneManager>(1, 64);
            *scenes = SceneManager.Create(ref engAlloc.Persistent, maxDefinitions: 16, maxActiveScenes: 8, log: log);
            scenesInitialized = true;

            FrameProfiler* profiler = engAlloc.Persistent.Alloc<FrameProfiler>(1, 64);
            *profiler = FrameProfiler.Create(ref engAlloc.Persistent, enabled: true, measureGpuWithFence: true);

            FramePacer* pacer = engAlloc.Persistent.Alloc<FramePacer>(1, 64);
            *pacer = FramePacer.Create(targetFps, vsync);

            profOverlay = engAlloc.Persistent.Alloc<ProfilerOverlay>(1, 64);
            *profOverlay = default;

            ulong initialSeed = (agentSessionStarted && agentSession->EffectiveSeed != 0UL) ? agentSession->EffectiveSeed : 20260417UL;
            GameSimState* sim = gameAlloc.Persistent.Alloc<GameSimState>(1, 64);
            *sim = GameSimState.Create(ref gameAlloc.Persistent, seed: initialSeed);

            GameViewState* view = gameAlloc.Persistent.Alloc<GameViewState>(1, 64);
            *view = GameViewState.Create(ref gameAlloc.Persistent, sim);

            pipeline = engAlloc.Persistent.Alloc<EnginePipelineState>(1, 64);
            *pipeline = default;

            GameLogicContext* logicCtx = engAlloc.Persistent.Alloc<GameLogicContext>(1, 64);

            bool agentOffscreen = agentSessionStarted && agentSession->OffscreenMode != 0;
            bool hiddenWindow = verifyRender || agentOffscreen;
            int winWidth = (agentSessionStarted && agentSession->EffectiveWidth > 0u) ? (int)agentSession->EffectiveWidth : 1280;
            int winHeight = (agentSessionStarted && agentSession->EffectiveHeight > 0u) ? (int)agentSession->EffectiveHeight : 720;
            WindowMode effectiveWindowMode = hiddenWindow ? WindowMode.Windowed : windowMode;

            window = PlatformSystem.InitWindow("Bring Engine — Bring Arena", winWidth, winHeight, hidden: hiddenWindow, mode: effectiveWindowMode, log: log);
            gpu = engAlloc.Persistent.Alloc<GpuContext>(1, 64);
            GpuSystem.Init(gpu, window.Window, ref engAlloc.Persistent, ref world->Assets, debugMode: false, log: log);
            gpuInitialized = true;
            FramePacerSystem.ApplyVSync(ref *pacer, ref *gpu, agentOffscreen ? false : vsync);

            ShaderSystem.CompileBuiltinShaders(ref *gpu, log: log);
            string holoPath = Path.Combine(GameAssets.ShadersDir, "hologram_energy.hlsl");
            view->HologramShader = ShaderSystem.CompileFromFile(ref *gpu, holoPath, "hologram_energy", ShaderVertexLayout.Mesh3D, SDL.GPUCullMode.None);

            var bCommon = GameAssets.RegisterCommonBundle(ref *bundles);
            var bTitle = BundleSystem.Register(ref *bundles, "title", 1024 * 1024, &GameAssets.LoadTitleBundle);
            var bArena = BundleSystem.Register(ref *bundles, "arena", 1024 * 1024, &GameAssets.LoadArenaBundle);

            Span<BundleId> titleDeps = stackalloc BundleId[] { bCommon, bTitle };
            Span<BundleId> arenaDeps = stackalloc BundleId[] { bCommon, bArena };
            Span<BundleId> hudDeps = stackalloc BundleId[] { bCommon };

            SceneSystem.RegisterScene<GameViewState>(ref *scenes, ref engAlloc.Persistent, "Title", titleDeps, 512 * 1024,
                onLoad: &GameViewSystems.OnTitleLoad, onViewSync: &GameViewSystems.OnTitleViewSync, userData: view);
            SceneSystem.RegisterScene<GameViewState>(ref *scenes, ref engAlloc.Persistent, "Arena", arenaDeps, 1024 * 1024,
                onLoad: &GameViewSystems.OnArenaLoad, onViewSync: &GameViewSystems.OnArenaViewSync, userData: view);
            SceneSystem.RegisterScene<GameViewState>(ref *scenes, ref engAlloc.Persistent, "HUD", hudDeps, 512 * 1024,
                onLoad: &GameViewSystems.OnHudLoad, onUnload: &GameViewSystems.OnHudUnload, onViewSync: &GameViewSystems.OnHudViewSync, userData: view);

            // Load Title Scene & immediately upload scene assets on Main Thread before starting 2-thread pipeline!
            SceneSystem.LoadScene(ref *scenes, ref *world, ref engAlloc, ref *bundles, StringId.Hash("Title"), SceneLoadMode.Single);
            BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);

            FontHandle mainFont = AssetSystem.FindFont(in world->Assets, StringId.Hash("main_font"));
            TextureHandle whiteTex = AssetSystem.FindTexture(in world->Assets, StringId.Hash("white"));
            *profOverlay = ProfilerOverlaySystem.Create(ref *world, mainFont, whiteTex, window.PixelWidth, window.PixelHeight, ProfilerAnchor.TopRight, startVisible: true);
            overlayCreated = true;

            *logicCtx = new GameLogicContext
            {
                EngAlloc = &engAlloc,
                GameAlloc = &gameAlloc,
                World = world,
                Bundles = bundles,
                Scenes = scenes,
                Profiler = profiler,
                Pacer = pacer,
                ProfOverlay = profOverlay,
                Sim = sim,
                View = view,
                FixedSingleStepMode = (byte)(verifyRender || (agentSessionStarted && agentSession->DeterministicMode != 0) ? 1 : 0),
                ProfileScopesActive = 1,
            };

            RenderShaderDefaults builtinShaders = GpuSystem.GetBuiltinShaders(in *gpu);
            EnginePipelineSystem.Start(pipeline, logicCtx, &RunLogicFrame, in builtinShaders);

            if (verifyRender)
            {
                const int TitleWarmupTicks = 40;
                const int TitleTotalFrames = 48;
                const int TitleProfileStartFrame = 42;
                const int ArenaWarmupTicks = 82;
                const int ArenaTotalFrames = 92;
                const int ArenaProfileStartFrame = 84;

                Directory.CreateDirectory(outDir);
                GpuSystem.EnsureCaptureTarget(ref *gpu, 1280, 720);

                // 1. Title Scene: fast-forward 40 pure-CPU ticks (identical deterministic state), then run
                //    8 real 2-thread pipelined GPU frames (2 pipeline/GPU prime frames + 6 paced profiled frames).
                InputState scriptedInput = default;
                logicCtx->ProfileScopesActive = 0;
                for (int f = 0; f < TitleWarmupTicks; f++)
                {
                    engAlloc.BeginFrame();
                    var warmupIn = new PipelineFrameInput
                    {
                        Input = scriptedInput,
                        DeltaTime = 1f / 60f,
                        ViewportWidth = 1280f,
                        ViewportHeight = 720f,
                        PrevRenderStats = gpu->LastFrameStats,
                        PrevRenderCpuMs = pipeline->LastRenderCpuMs,
                        PrevGpuMs = pipeline->LastGpuMs,
                        BuiltinShaders = builtinShaders,
                    };
                    StepLogicSimulationAndView(logicCtx, in warmupIn, prof: null);
                }

                // Reset write frame arena cleanly before entering the 2-thread pipeline
                engAlloc.BeginFrame();

                for (int f = TitleWarmupTicks; f < TitleTotalFrames; f++)
                {
                    bool paced = f >= TitleProfileStartFrame;
                    if (f == TitleProfileStartFrame)
                    {
                        ProfilerSystem.ResetHistory(ref *profiler);
                    }

                    logicCtx->ProfileScopesActive = (byte)(paced ? 1 : 0);

                    if (paced)
                    {
                        FramePacerSystem.BeginFrame(ref *pacer);
                        ProfilerSystem.BeginFrame(ref *profiler);
                    }

                    var fin = new PipelineFrameInput
                    {
                        Input = scriptedInput,
                        DeltaTime = 1f / 60f,
                        ViewportWidth = 1280f,
                        ViewportHeight = 720f,
                        PrevRenderStats = gpu->LastFrameStats,
                        PrevRenderCpuMs = pipeline->LastRenderCpuMs,
                        PrevGpuMs = pipeline->LastGpuMs,
                        BuiltinShaders = builtinShaders,
                    };

                    EnginePipelineSystem.StepPipelinedFrame(pipeline, ref *gpu, ref engAlloc, in fin, captureToOffscreen: true, profiler: paced ? profiler : null);

                    if (paced)
                    {
                        FramePacerSystem.EndFrameAndPace(ref *pacer, useSdlPreciseDelay: true);
                        ProfilerSystem.EndFrame(ref *profiler);
                    }
                }

                string titlePng = Path.Combine(outDir, "verify_title.png");
                GpuSystem.SaveCaptureTextureToPng(ref *gpu, titlePng);
                var ts = gpu->LastFrameStats;
                Console.WriteLine($"  [Title 2T] Captured {titlePng} | FPS={profiler->CurrentFps:F1}, CPU={profiler->SmoothedLogicMs:F2}ms, RND={profiler->SmoothedRenderMs:F2}ms, GPU={profiler->SmoothedGpuMs:F2}ms, Draws={ts.DrawCalls}, SetPass={ts.SetPassCalls}, Passes={ts.RenderPasses + ts.CopyPasses}");
                Console.WriteLine($"  [Bundles] Loaded={bundles->LoadedBundleCount} (title={BundleSystem.IsLoaded(in *bundles, bTitle)}, arena={BundleSystem.IsLoaded(in *bundles, bArena)})");

                // 2. Scene Transition at clean quiescent barrier -> Arena (Single) + HUD (Additive)
                EnginePipelineSystem.FlushBeforeSceneTransition(pipeline, ref *gpu);
                GpuSystem.FlushDeferredReleases(ref *gpu);
                GameSimSystems.ResetMatch(ref *sim, 20260417UL);
                SceneSystem.LoadScene(ref *scenes, ref *world, ref engAlloc, ref *bundles, StringId.Hash("Arena"), SceneLoadMode.Single);
                SceneSystem.LoadScene(ref *scenes, ref *world, ref engAlloc, ref *bundles, StringId.Hash("HUD"), SceneLoadMode.Additive);
                GpuSystem.FlushDeferredReleases(ref *gpu);
                BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);
                Console.WriteLine($"  [Transition -> Arena+HUD] Loaded={bundles->LoadedBundleCount} (common={BundleSystem.GetRefCount(in *bundles, bCommon)}, title={BundleSystem.IsLoaded(in *bundles, bTitle)}, arena={BundleSystem.IsLoaded(in *bundles, bArena)})");

                // 3. Fast-forward 82 scripted pure-CPU gameplay ticks (identical deterministic sim + view state), then run
                //    10 real 2-thread pipelined GPU frames (2 shadow/HDR/HUD prime frames + 8 paced profiled frames).
                logicCtx->ProfileScopesActive = 0;
                for (int f = 0; f < ArenaWarmupTicks; f++)
                {
                    engAlloc.BeginFrame();
                    FeedScriptedGameplayInput(ref scriptedInput, f);
                    var warmupIn = new PipelineFrameInput
                    {
                        Input = scriptedInput,
                        DeltaTime = 1f / 60f,
                        ViewportWidth = 1280f,
                        ViewportHeight = 720f,
                        PrevRenderStats = gpu->LastFrameStats,
                        PrevRenderCpuMs = pipeline->LastRenderCpuMs,
                        PrevGpuMs = pipeline->LastGpuMs,
                        BuiltinShaders = builtinShaders,
                    };
                    StepLogicSimulationAndView(logicCtx, in warmupIn, prof: null);
                }

                // Reset write frame arena cleanly before entering the 2-thread pipeline
                engAlloc.BeginFrame();

                for (int f = ArenaWarmupTicks; f < ArenaTotalFrames; f++)
                {
                    bool paced = f >= ArenaProfileStartFrame;
                    if (f == ArenaProfileStartFrame)
                    {
                        ProfilerSystem.ResetHistory(ref *profiler);
                    }

                    logicCtx->ProfileScopesActive = (byte)(paced ? 1 : 0);

                    if (paced)
                    {
                        FramePacerSystem.BeginFrame(ref *pacer);
                        ProfilerSystem.BeginFrame(ref *profiler);
                    }

                    FeedScriptedGameplayInput(ref scriptedInput, f);
                    var fin = new PipelineFrameInput
                    {
                        Input = scriptedInput,
                        DeltaTime = 1f / 60f,
                        ViewportWidth = 1280f,
                        ViewportHeight = 720f,
                        PrevRenderStats = gpu->LastFrameStats,
                        PrevRenderCpuMs = pipeline->LastRenderCpuMs,
                        PrevGpuMs = pipeline->LastGpuMs,
                        BuiltinShaders = builtinShaders,
                    };

                    EnginePipelineSystem.StepPipelinedFrame(pipeline, ref *gpu, ref engAlloc, in fin, captureToOffscreen: true, profiler: paced ? profiler : null);

                    if (paced)
                    {
                        FramePacerSystem.EndFrameAndPace(ref *pacer, useSdlPreciseDelay: true);
                        ProfilerSystem.EndFrame(ref *profiler);
                    }
                }

                string arenaPng = Path.Combine(outDir, "verify_arena.png");
                GpuSystem.SaveCaptureTextureToPng(ref *gpu, arenaPng);
                var st = gpu->LastFrameStats;
                Console.WriteLine($"  [Arena+HUD 2T] Captured {arenaPng} | Score={sim->Score} | FPS={profiler->CurrentFps:F1}, CPU={profiler->SmoothedLogicMs:F2}ms, RND={profiler->SmoothedRenderMs:F2}ms, GPU={profiler->SmoothedGpuMs:F2}ms, Draws={st.DrawCalls}, SetPass={st.SetPassCalls}, Passes={st.RenderPasses + st.CopyPasses}, FrameArena={st.FrameArenaUsedBytes / 1024}KB");
            }
            else
            {
                // Interactive or Scripted Agent 2-Thread Pipelined Loop (Main/Render Thread + Dedicated Logic Thread)
                if (agentOffscreen)
                {
                    GpuSystem.EnsureCaptureTarget(ref *gpu, (uint)winWidth, (uint)winHeight);
                }

                InputState mainInput = default;
                InputState osInput = default;
                bool deterministicInputDriven = agentSessionStarted && (agentSession->HasScript != 0 || agentSession->IsReplayingInput != 0);
                while (window.Closed == 0 && mainInput.QuitRequested == 0 && osInput.QuitRequested == 0)
                {
                    if (agentSessionStarted && agentSession->ShouldExit != 0)
                    {
                        break;
                    }

                    FramePacerSystem.BeginFrame(ref *pacer);
                    ProfilerSystem.BeginFrame(ref *profiler);

                    float polledDt = PlatformSystem.PollDeltaSeconds(ref window);
                    if (deterministicInputDriven)
                    {
                        // Pump OS quit/resize events separately so stray desktop input never pollutes script/replay runs
                        PlatformSystem.PollEvents(ref window, ref osInput);
                        AgentCaptureSystem.ApplyInputForFrame(agentSession, ref mainInput, inputAlreadyBegun: false);
                    }
                    else
                    {
                        PlatformSystem.PollEvents(ref window, ref mainInput);
                        if (agentSessionStarted)
                        {
                            AgentCaptureSystem.ApplyInputForFrame(agentSession, ref mainInput, inputAlreadyBegun: true);
                        }
                    }

                    bool allowEscapeExit = !deterministicInputDriven;
                    if (allowEscapeExit && mainInput.IsKeyPressed(KeyCode.Escape))
                    {
                        break;
                    }

                    // Standard Engine Hotkeys (safe here at the quiescent frame barrier!)
                    if (mainInput.IsKeyPressed(KeyCode.F1))
                    {
                        ProfilerOverlaySystem.Toggle(ref *profOverlay, ref *world);
                    }

                    if (mainInput.IsKeyPressed(KeyCode.F2))
                    {
                        FramePacerSystem.ToggleVSync(ref *pacer, ref *gpu);
                    }

                    if (mainInput.IsKeyPressed(KeyCode.F3))
                    {
                        FramePacerSystem.CycleFpsCapPreset(ref *pacer);
                    }

                    if (mainInput.IsKeyPressed(KeyCode.F11))
                    {
                        PlatformSystem.ToggleBorderlessFullscreen(ref window);
                    }

                    // Scene transitions executed cleanly at the frame barrier (zero race conditions!)
                    if (view->RequestStartArena != 0)
                    {
                        view->RequestStartArena = 0;
                        EnginePipelineSystem.FlushBeforeSceneTransition(pipeline, ref *gpu);
                        GpuSystem.FlushDeferredReleases(ref *gpu);
                        ulong matchSeed = (agentSessionStarted && agentSession->EffectiveSeed != 0UL)
                            ? agentSession->EffectiveSeed
                            : (ulong)(world->TickCount + 20260417UL);
                        GameSimSystems.ResetMatch(ref *sim, matchSeed);
                        SceneSystem.LoadScene(ref *scenes, ref *world, ref engAlloc, ref *bundles, StringId.Hash("Arena"), SceneLoadMode.Single);
                        SceneSystem.LoadScene(ref *scenes, ref *world, ref engAlloc, ref *bundles, StringId.Hash("HUD"), SceneLoadMode.Additive);
                        GpuSystem.FlushDeferredReleases(ref *gpu);
                        BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);
                    }
                    else if (view->RequestReturnTitle != 0)
                    {
                        view->RequestReturnTitle = 0;
                        EnginePipelineSystem.FlushBeforeSceneTransition(pipeline, ref *gpu);
                        GpuSystem.FlushDeferredReleases(ref *gpu);
                        SceneSystem.LoadScene(ref *scenes, ref *world, ref engAlloc, ref *bundles, StringId.Hash("Title"), SceneLoadMode.Single);
                        GpuSystem.FlushDeferredReleases(ref *gpu);
                        BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);
                    }

                    float frameDt = (agentSessionStarted && agentSession->DeterministicMode != 0)
                        ? agentSession->FixedDeltaTime
                        : polledDt;
                    float vpW = agentOffscreen ? winWidth : window.PixelWidth;
                    float vpH = agentOffscreen ? winHeight : window.PixelHeight;

                    var fin = new PipelineFrameInput
                    {
                        Input = mainInput,
                        DeltaTime = frameDt,
                        ViewportWidth = vpW,
                        ViewportHeight = vpH,
                        PrevRenderStats = gpu->LastFrameStats,
                        PrevRenderCpuMs = pipeline->LastRenderCpuMs,
                        PrevGpuMs = pipeline->LastGpuMs,
                        BuiltinShaders = builtinShaders,
                    };

                    ulong prevSubmitted = pipeline->RenderFramesSubmitted;
                    // Runs Logic Thread (Frame N) concurrently with Main/Render Thread (Frame N-1) and swaps double-buffered arenas!
                    EnginePipelineSystem.StepPipelinedFrame(pipeline, ref *gpu, ref engAlloc, in fin, captureToOffscreen: agentOffscreen, profiler: profiler);

                    if (agentSessionStarted)
                    {
                        bool frameRendered = pipeline->RenderFramesSubmitted > prevSubmitted;
                        AgentCaptureSystem.PostRenderFrame(agentSession, ref *gpu, frameDt, frameWasRendered: frameRendered);
                    }

                    if (!agentOffscreen)
                    {
                        FramePacerSystem.EndFrameAndPace(ref *pacer, useSdlPreciseDelay: true);
                    }

                    ProfilerSystem.EndFrame(ref *profiler);
                }

                if (agentSessionStarted)
                {
                    AgentCaptureSystem.StopSession(agentSession);
                    agentSessionStarted = false;
                    Console.WriteLine($"  [AgentCapture] Frames={agentSession->RenderFrameIndex}, Screenshots={agentSession->ScreenshotsCompleted}/{agentSession->ScreenshotsRequested}, Videos={agentSession->VideosCompleted}");
                    if (agentSession->LastVideoOutputPath.Length > 0)
                    {
                        Console.WriteLine($"  [AgentCapture] Video/Clip: {agentSession->LastVideoOutputPath}");
                    }

                    if (agentSession->LastContactSheetPath.Length > 0)
                    {
                        Console.WriteLine($"  [AgentCapture] ContactSheet: {agentSession->LastContactSheetPath}");
                    }

                    if (agentSession->LastManifestPath.Length > 0)
                    {
                        Console.WriteLine($"  [AgentCapture] Manifest: {agentSession->LastManifestPath}");
                    }
                }
            }
        }
        finally
        {
            if (pipeline != null)
            {
                EnginePipelineSystem.Stop(pipeline);
            }

            if (agentSessionStarted && agentSession != null)
            {
                AgentCaptureSystem.StopSession(agentSession);
            }

            if (captureStarted && capture != null)
            {
                CaptureSystem.Stop(capture);
            }

            if (overlayCreated && profOverlay != null && worldInitialized && world != null)
            {
                ProfilerOverlaySystem.Destroy(ref *profOverlay, ref *world);
            }

            if (scenesInitialized && scenes != null && worldInitialized && world != null && bundlesInitialized && bundles != null)
            {
                SceneSystem.UnloadAllScenes(ref *scenes, ref *world, ref engAlloc, ref *bundles);
            }

            if (bundlesInitialized && bundles != null && worldInitialized && world != null)
            {
                BundleSystem.UnloadAll(ref *bundles, ref *world);
            }

            if (gpuInitialized && gpu != null && worldInitialized && world != null)
            {
                GpuSystem.Dispose(ref *gpu, ref world->Assets);
            }

            PlatformSystem.Shutdown(ref window);

            if (saveStarted && save != null)
            {
                SaveSystem.Stop(save);
            }

            if (logStarted && log != null)
            {
                LogSystem.Stop(log);
            }

            if (hasGameAlloc)
            {
                gameAlloc.Dispose();
            }

            engAlloc.Dispose();
        }

        Console.WriteLine($"  [Shutdown] Native leaks: {NativeMemoryTracker.LiveBytes} bytes ({NativeMemoryTracker.LiveBlocks} blocks)");
        return NativeMemoryTracker.LiveBytes == 0 ? 0 : 1;
    }
}

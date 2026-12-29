using System;
using System.IO;
using System.Reflection;
using System.Text;
using BringEditor.ImGuiBackend;
using BringEditor.UI;
using BringEngine.Assets;
using BringEngine.Assets.Data;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Platform;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.World;
using Hexa.NET.ImGui;
using SDL3;

namespace BringEngine.Tests;

public static unsafe class ParticleV2Tests
{
    public static void RunAll(bool headlessOnly = false)
    {
        Console.WriteLine("\n=== Phase 2 Particle System v2, Curves, Gradients, Bursts, Velocity Stretch & Compound VFX Tests ===");
        Assert.Run("ParticleV2_ColorGradient8AndHdrBloom", &TestColorGradient8);
        Assert.Run("ParticleV2_FloatCurve8SizeAndSpeedCurves", &TestFloatCurve8AndCurvesInStep);
        Assert.Run("ParticleV2_ScheduledBurstsCyclesProbabilityAndLoop", &TestScheduledBursts);
        Assert.Run("ParticleV2_LifecycleDelayDurationLoopingAndPrewarm", &TestLifecycleDelayDurationLoopingPrewarm);
        Assert.Run("ParticleV2_RateOverDistancePerEmitterCapAndStartRotation", &TestRateOverDistancePerEmitterCapAndStartRotation);
        Assert.Run("ParticleV2_DeterministicReseedAndFastForward", &TestDeterministicReseedAndFastForward);
        Assert.Run("ParticleV2_VelocityStretchAndCustomParamsGpuInstance", &TestVelocityStretchAndCustomParamsGpuInstance);
        Assert.Run("ParticleV2_LegacyAndV2JsonRoundTripCompoundAndLevelGpuPlumbing", &TestLegacyAndV2JsonRoundTripCompoundAndLevelGpuPlumbing);
        Assert.Run("ParticleV2_ZeroGcHotLoopAndZeroNativeLeaks", &TestZeroGcHotLoopAndZeroNativeLeaks);
        Assert.Run("ParticleV2_LoopingBurstOverflowAndStaleLoopCount", &TestLoopingBurstOverflowAndStaleLoopCount);
        Assert.Run("ParticleV2_DisabledFiniteEmitterDoesNotExpire", &TestDisabledFiniteEmitterDoesNotExpire);
        Assert.Run("ParticleV2_UnsortedCurvesSingleKeyBurstsNegativeAndNaNSafety", &TestUnsortedCurvesSingleKeyBurstsNegativeAndNaNSafety);
        Assert.Run("ParticleV2_SingleLayerDisabledCompoundRoundTrip", &TestSingleLayerDisabledCompoundRoundTrip);
        Assert.Run("ParticleV2_CrossLayoutShaderResolutionPreference", &TestCrossLayoutShaderResolutionPreference);
        Assert.Run("ParticleV2_SdlPlatform_SecondaryWindowInputFilteredFromMainInputState", &TestSdlPlatformSecondaryWindowInputFiltering);
        Assert.Run("ParticleV2_ImGuiSdl3Input_MultiViewportTeardownAndWindowCloseGuard", &TestImGuiSdl3InputMultiViewportTeardownAndGuards);

        if (!headlessOnly)
        {
            Assert.Run("ParticleV2_Gpu_FullscreenPostFx_RejectsInvalidBindingsCleanly", &TestGpuFullscreenPostFxValidation);
        }
    }

    private static string? FindRepoFile(string relativePath)
    {
        string[] roots = new string[] { Environment.CurrentDirectory, AppContext.BaseDirectory };
        for (int r = 0; r < roots.Length; r++)
        {
            string? dir = roots[r];
            for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(dir, relativePath);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }
        }

        return null;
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

    private static void AssertVec3Near(Vec3 expected, Vec3 actual, float eps, string label)
    {
        Assert.Near(expected.X, actual.X, eps, $"{label}.X");
        Assert.Near(expected.Y, actual.Y, eps, $"{label}.Y");
        Assert.Near(expected.Z, actual.Z, eps, $"{label}.Z");
    }

    private static void AssertVec4Near(Vec4 expected, Vec4 actual, float eps, string label)
    {
        Assert.Near(expected.X, actual.X, eps, $"{label}.X");
        Assert.Near(expected.Y, actual.Y, eps, $"{label}.Y");
        Assert.Near(expected.Z, actual.Z, eps, $"{label}.Z");
        Assert.Near(expected.W, actual.W, eps, $"{label}.W");
    }

    private static void AssertColorNear(ColorF expected, ColorF actual, float eps, string label)
    {
        Assert.Near(expected.R, actual.R, eps, $"{label}.R");
        Assert.Near(expected.G, actual.G, eps, $"{label}.G");
        Assert.Near(expected.B, actual.B, eps, $"{label}.B");
        Assert.Near(expected.A, actual.A, eps, $"{label}.A");
    }

    private static void TestColorGradient8()
    {
        NativeMemoryTracker.ResetStatsForTest();

        // Empty fallback returns white (1,1,1,1)
        ColorGradient8 empty = default;
        AssertVec4Near(Vec4.One, empty.Evaluate(0.5f), 1e-5f, "Empty gradient returns white");

        // HDR two-stop gradient (> 1.0 RGB preserved for Bloom)
        Vec4 hdrStart = new Vec4(4.0f, 2.0f, 0.5f, 1.0f);
        Vec4 hdrEnd = new Vec4(0.0f, 0.5f, 1.5f, 0.0f);
        ColorGradient8 grad = ColorGradient8.DefaultTwoStop(hdrStart, hdrEnd);
        Assert.Equal(2, grad.Count, "DefaultTwoStop count == 2");
        AssertVec4Near(hdrStart, grad.Evaluate(0f), 1e-5f, "HDR stop 0");
        AssertVec4Near(hdrStart, grad.Evaluate(-2f), 1e-5f, "Clamps below 0");
        AssertVec4Near(hdrEnd, grad.Evaluate(1f), 1e-5f, "HDR stop 1");
        AssertVec4Near(hdrEnd, grad.Evaluate(5f), 1e-5f, "Clamps above 1");
        AssertVec4Near(new Vec4(2.0f, 1.25f, 1.0f, 0.5f), grad.Evaluate(0.5f), 1e-4f, "HDR midpoint preserves >1.0");
        AssertVec4Near(hdrStart, grad.Evaluate(float.NaN), 1e-5f, "NaN t safely evaluates stop 0");

        // Out-of-order insertion sorts by time, max 8 stops enforced
        Assert.True(grad.TryAddStop(0.5f, new Vec4(6.0f, 3.0f, 1.0f, 0.8f)), "Added mid HDR stop");
        Assert.Equal(3, grad.Count, "Count == 3 after TryAddStop");
        AssertVec4Near(new Vec4(6.0f, 3.0f, 1.0f, 0.8f), grad.Evaluate(0.5f), 1e-4f, "Evaluates inserted HDR stop at 0.5");
        AssertVec4Near(new Vec4(5.0f, 2.5f, 0.75f, 0.9f), grad.Evaluate(0.25f), 1e-4f, "Interpolates 0 -> 0.5");

        for (int k = 3; k < ColorGradient8.MaxStops; k++)
        {
            Assert.True(grad.TryAddStop(0.1f * k, new Vec4(k, k, k, 1f)), $"Added stop {k}");
        }

        Assert.Equal(ColorGradient8.MaxStops, grad.Count, "Reached MaxStops");
        Assert.True(!grad.TryAddStop(0.95f, Vec4.One), "9th stop rejected");
        Assert.True(grad.RemoveStop(2), "Removed stop 2");
        Assert.Equal(7, grad.Count, "Count decremented to 7");

        // Live ParticleSystem.Step with UseColorGradient = 1 vs 0
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        var transforms = TransformTable.Create(ref alloc.Persistent, 16, 16);
        var pool = ParticleTable.Create(ref alloc.Persistent, 32, 8);
        try
        {
            ParticleEmitterData cfg = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 101);
            cfg.EmitRate = 0f;
            cfg.SpeedMin = 0f;
            cfg.SpeedMax = 0f;
            cfg.Gravity = Vec3.Zero;
            cfg.Turbulence = 0f;
            cfg.LifetimeMin = 2.0f;
            cfg.LifetimeMax = 2.0f;
            cfg.StartColor = new ColorF(0.2f, 0.2f, 0.2f, 1.0f);
            cfg.EndColor = new ColorF(0.4f, 0.4f, 0.4f, 0.0f);

            ColorGradient8 liveGrad = ColorGradient8.DefaultTwoStop(new Vec4(3.0f, 1.0f, 0.0f, 1.0f), new Vec4(0.0f, 0.0f, 2.0f, 0.0f));
            liveGrad.TryAddStop(0.5f, new Vec4(5.0f, 4.0f, 2.0f, 1.0f));
            cfg.ColorGradient = liveGrad;
            cfg.UseColorGradient = 1;

            EmitterHandle emGrad = ParticleSystem.CreateEmitter(ref pool, in cfg);
            ParticleSystem.Burst(ref pool, emGrad, 1);
            ParticleSystem.Step(ref pool, in transforms, 1.0f); // norm = 0.5
            Assert.Equal(1, pool.ParticleCount, "1 gradient particle alive");
            AssertColorNear(new ColorF(5.0f, 4.0f, 2.0f, 1.0f), pool.Color[0], 1e-4f, "UseColorGradient=1 applies HDR mid stop");

            // Legacy fallback when UseColorGradient = 0
            ParticleSystem.DestroyEmitter(ref pool, emGrad);
            cfg.UseColorGradient = 0;
            EmitterHandle emLegacy = ParticleSystem.CreateEmitter(ref pool, in cfg);
            ParticleSystem.Burst(ref pool, emLegacy, 1);
            ParticleSystem.Step(ref pool, in transforms, 1.0f); // norm = 0.5
            AssertColorNear(new ColorF(0.3f, 0.3f, 0.3f, 0.5f), pool.Color[0], 1e-4f, "UseColorGradient=0 uses StartColor->EndColor");
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "ColorGradient8 zero native leaks");
    }

    private static void TestFloatCurve8AndCurvesInStep()
    {
        NativeMemoryTracker.ResetStatsForTest();

        // Empty fallback returns 1f
        FloatCurve8 empty = default;
        Assert.Near(1f, empty.Evaluate(0.5f), 1e-5f, "Empty FloatCurve8 returns 1");

        // Linear mode
        FloatCurve8 linear = FloatCurve8.DefaultLinear(2.0f, 6.0f);
        Assert.Near(2.0f, linear.Evaluate(0f), 1e-5f, "Linear start");
        Assert.Near(4.0f, linear.Evaluate(0.5f), 1e-5f, "Linear mid");
        Assert.Near(6.0f, linear.Evaluate(1f), 1e-5f, "Linear end");

        // Step mode
        FloatCurve8 step = FloatCurve8.DefaultLinear(1.0f, 5.0f);
        step.InterpMode = FloatCurveInterpMode.Step;
        Assert.Near(1.0f, step.Evaluate(0.0f), 1e-5f, "Step at 0");
        Assert.Near(1.0f, step.Evaluate(0.99f), 1e-5f, "Step holds previous value before next key");
        Assert.Near(5.0f, step.Evaluate(1.0f), 1e-5f, "Step jumps at next key");

        // Smooth mode (zero tangents == SmoothStep, non-zero tangents == Hermite)
        FloatCurve8 smooth = FloatCurve8.DefaultSmooth(0.0f, 1.0f);
        Assert.Near(0.5f, smooth.Evaluate(0.5f), 1e-5f, "SmoothStep midpoint");
        Assert.Near(DetMath.SmoothStep(0f, 1f, 0.25f), smooth.Evaluate(0.25f), 1e-5f, "Smooth zero-tangent matches SmoothStep");

        FloatCurve8 hermite = FloatCurve8.DefaultSmooth(0.0f, 0.0f);
        hermite.SetKey(0, 0f, 0f, inTangent: 0f, outTangent: 4f);
        hermite.SetKey(1, 1f, 0f, inTangent: -4f, outTangent: 0f);
        Assert.True(hermite.Evaluate(0.5f) > 0.9f, "Hermite tangents create positive arch at midpoint");

        // Max keys & removal
        FloatCurve8 multi = FloatCurve8.DefaultLinear(0f, 1f);
        for (int k = 2; k < FloatCurve8.MaxKeys; k++)
        {
            Assert.True(multi.TryAddKey(0.1f * k, k), $"Added curve key {k}");
        }

        Assert.True(!multi.TryAddKey(0.95f, 9f), "9th key rejected");
        Assert.True(multi.RemoveKey(3), "Removed curve key 3");
        Assert.Equal(7, multi.Count, "Curve count == 7");

        // Live ParticleSystem.Step: SizeCurve & SpeedCurve (no exponential decay!)
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        var transforms = TransformTable.Create(ref alloc.Persistent, 16, 16);
        var pool = ParticleTable.Create(ref alloc.Persistent, 32, 8);
        try
        {
            ParticleEmitterData cfg = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 202);
            cfg.Shape = ParticleShape.Point;
            cfg.BaseDirection = Vec3.UnitX;
            cfg.SpreadAngleRad = 0f;
            cfg.EmitRate = 0f;
            cfg.SpeedMin = 10f;
            cfg.SpeedMax = 10f;
            cfg.Gravity = Vec3.Zero;
            cfg.Drag = 0f;
            cfg.Turbulence = 0f;
            cfg.LifetimeMin = 2.0f;
            cfg.LifetimeMax = 2.0f;
            cfg.StartSizeMin = 2.0f;
            cfg.StartSizeMax = 2.0f;
            cfg.EndSizeMin = 0.0f;
            cfg.EndSizeMax = 0.0f;

            FloatCurve8 sizeBell = FloatCurve8.DefaultLinear(0.5f, 0.0f);
            sizeBell.TryAddKey(0.5f, 3.0f);
            cfg.SizeCurve = sizeBell;
            cfg.UseSizeCurve = 1;

            cfg.SpeedCurve = FloatCurve8.DefaultConstant(0.5f);
            cfg.UseSpeedCurve = 1;

            EmitterHandle emH = ParticleSystem.CreateEmitter(ref pool, in cfg);
            ParticleSystem.Burst(ref pool, emH, 1);

            // Step 60 ticks of 1/60s = 1.0s (norm = 0.5).
            // Expected distance = 10 m/s * 0.5 speedMult * 1.0s = 5.0m (NOT 0.5^60!).
            for (int f = 0; f < 60; f++)
            {
                ParticleSystem.Step(ref pool, in transforms, 1f / 60f);
            }

            Assert.Equal(1, pool.ParticleCount, "Particle survived 1.0s of 2.0s lifetime");
            Assert.Near(5.0f, pool.PosX[0], 0.05f, "SpeedCurve=0.5 over 60 ticks moves 5.0m without compounding decay");
            Assert.Near(6.0f, pool.Size[0], 0.05f, "SizeCurve=3.0 at norm=0.5 multiplies StartSize(2.0) -> 6.0");
            Assert.Near(10.0f, pool.VelX[0], 1e-4f, "Base physics VelX preserved cleanly under SpeedCurve");
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "FloatCurve8 zero native leaks");
    }

    private static void TestScheduledBursts()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        var transforms = TransformTable.Create(ref alloc.Persistent, 16, 16);
        var pool = ParticleTable.Create(ref alloc.Persistent, 512, 16);

        try
        {
            // 1. Finite cycles: time=0.1, count=4, cycles=3, interval=0.2 -> fires at 0.1, 0.3, 0.5 (= 12 total)
            ParticleEmitterData cfgCycles = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 301);
            cfgCycles.EmitRate = 0f;
            cfgCycles.LifetimeMin = 5.0f;
            cfgCycles.LifetimeMax = 5.0f;
            cfgCycles.BurstCount = 1;
            cfgCycles.Bursts[0] = ParticleBurstEvent.Create(time: 0.1f, count: 4, cycles: 3, interval: 0.2f, probability: 1.0f);
            EmitterHandle emCycles = ParticleSystem.CreateEmitter(ref pool, in cfgCycles);

            ParticleSystem.Step(ref pool, in transforms, 0.05f);
            Assert.Equal(0, pool.ParticleCount, "No burst before t=0.1");
            ParticleSystem.Step(ref pool, in transforms, 0.06f); // t=0.11
            Assert.Equal(4, pool.ParticleCount, "Cycle 1 fired at t=0.1");
            ParticleSystem.Step(ref pool, in transforms, 0.20f); // t=0.31
            Assert.Equal(8, pool.ParticleCount, "Cycle 2 fired at t=0.3");
            ParticleSystem.Step(ref pool, in transforms, 0.20f); // t=0.51
            Assert.Equal(12, pool.ParticleCount, "Cycle 3 fired at t=0.5");
            ParticleSystem.Step(ref pool, in transforms, 0.50f); // t=1.01
            Assert.Equal(12, pool.ParticleCount, "Stopped after 3 cycles");
            ParticleSystem.DestroyEmitter(ref pool, emCycles);

            // 2. Infinite cycles (cycles = 0)
            ParticleEmitterData cfgInf = cfgCycles;
            cfgInf.Bursts[0] = ParticleBurstEvent.Create(time: 0.0f, count: 2, cycles: 0, interval: 0.25f, probability: 1.0f);
            EmitterHandle emInf = ParticleSystem.CreateEmitter(ref pool, in cfgInf);
            for (int f = 0; f < 10; f++)
            {
                ParticleSystem.Step(ref pool, in transforms, 0.1f); // reaches t=1.0 -> fires at 0.0, 0.25, 0.5, 0.75, 1.0 = 5 * 2 = 10
            }

            Assert.Equal(10, pool.ParticleCount, "Infinite-cycle burst fired 5 times across [0..1.0]");
            ParticleSystem.DestroyEmitter(ref pool, emInf);

            // 3. Probability 0 never fires; Probability 0.5 deterministic across identical seeds
            ParticleEmitterData cfgProb0 = cfgCycles;
            cfgProb0.Bursts[0] = ParticleBurstEvent.Create(time: 0.0f, count: 5, cycles: 4, interval: 0.1f, probability: 0.0f);
            EmitterHandle emProb0 = ParticleSystem.CreateEmitter(ref pool, in cfgProb0);
            ParticleSystem.Step(ref pool, in transforms, 0.5f);
            Assert.Equal(0, pool.ParticleCount, "Probability 0 never fires");
            ParticleSystem.DestroyEmitter(ref pool, emProb0);

            ParticleEmitterData cfgProbHalf = cfgCycles;
            cfgProbHalf.Seed = 777u;
            cfgProbHalf.Rng = DetRng.Create(777UL);
            cfgProbHalf.Bursts[0] = ParticleBurstEvent.Create(time: 0.0f, count: 1, cycles: 40, interval: 0.05f, probability: 0.5f);
            EmitterHandle emP1 = ParticleSystem.CreateEmitter(ref pool, in cfgProbHalf);
            for (int f = 0; f < 40; f++)
            {
                ParticleSystem.Step(ref pool, in transforms, 0.05f);
            }

            int countRun1 = pool.ParticleCount;
            Assert.True(countRun1 > 5 && countRun1 < 35, $"Probability 0.5 fired intermediate count ({countRun1}/40)");
            ParticleSystem.DestroyEmitter(ref pool, emP1);

            EmitterHandle emP2 = ParticleSystem.CreateEmitter(ref pool, in cfgProbHalf);
            for (int f = 0; f < 40; f++)
            {
                ParticleSystem.Step(ref pool, in transforms, 0.05f);
            }

            Assert.Equal(countRun1, pool.ParticleCount, "Probability 0.5 burst sequence is 100% deterministic for same seed");
            ParticleSystem.DestroyEmitter(ref pool, emP2);

            // 4. Looping finite duration resets burst schedule without double-firing at boundary
            ParticleEmitterData cfgLoop = cfgCycles;
            cfgLoop.Duration = 1.0f;
            cfgLoop.Looping = 1;
            cfgLoop.Bursts[0] = ParticleBurstEvent.Create(time: 0.0f, count: 3, cycles: 0, interval: 0.5f, probability: 1.0f);
            EmitterHandle emLoop = ParticleSystem.CreateEmitter(ref pool, in cfgLoop);
            // Step 10 * 0.1 = 1.0s: loop 0 fires at t=0.0 (3) and t=0.5 (3); loop 1 starts at t=1.0 -> fires at 1.0 (3) = 9 total!
            for (int f = 0; f < 10; f++)
            {
                ParticleSystem.Step(ref pool, in transforms, 0.1f);
            }

            Assert.Equal(9, pool.ParticleCount, "Looping finite emitter fires t=0.0, t=0.5, and t=1.0 without double-fire");
            ParticleSystem.DestroyEmitter(ref pool, emLoop);
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "ScheduledBursts zero native leaks");
    }

    private static void TestLifecycleDelayDurationLoopingPrewarm()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        var transforms = TransformTable.Create(ref alloc.Persistent, 16, 16);
        var pool = ParticleTable.Create(ref alloc.Persistent, 512, 16);

        try
        {
            // 1. StartDelay holds all emission until delay elapsed, then non-looping Duration stops cleanly
            ParticleEmitterData cfg = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 401);
            cfg.StartDelay = 0.5f;
            cfg.Duration = 0.5f;
            cfg.Looping = 0;
            cfg.EmitRate = 20f;
            cfg.LifetimeMin = 10f;
            cfg.LifetimeMax = 10f;
            cfg.BurstCount = 1;
            cfg.Bursts[0] = ParticleBurstEvent.Create(time: 0.0f, count: 4, cycles: 1, interval: 0f, probability: 1f);

            EmitterHandle emH = ParticleSystem.CreateEmitter(ref pool, in cfg);
            ParticleSystem.Step(ref pool, in transforms, 0.4f);
            Assert.Equal(0, pool.ParticleCount, "StartDelay suppresses all emission before 0.5s");
            Assert.True(!ParticleSystem.IsEmitterFinished(in pool, emH), "Not finished during StartDelay");

            ParticleSystem.Step(ref pool, in transforms, 0.35f); // total 0.75s -> activeDt = 0.25s -> 4 burst + 5 rate = 9
            Assert.Equal(9, pool.ParticleCount, "Emits burst + partial activeDt rate after crossing StartDelay");
            Assert.True(!ParticleSystem.IsEmitterFinished(in pool, emH), "Still active at 0.75s < 1.0s");

            ParticleSystem.Step(ref pool, in transforms, 0.5f); // total 1.25s -> active window [0.25..0.5] -> +5 rate = 14 total
            Assert.Equal(14, pool.ParticleCount, "Stops emitting precisely at StartDelay + Duration");
            Assert.True(ParticleSystem.IsEmitterFinished(in pool, emH), "Non-looping emitter reports IsEmitterFinished == true");

            ParticleSystem.Step(ref pool, in transforms, 1.0f); // total 2.25s
            Assert.Equal(14, pool.ParticleCount, "No new particles spawned after non-looping finish while live particles survive");
            ParticleSystem.DestroyEmitter(ref pool, emH);

            // 2. Looping finite duration never finishes and continues emitting
            ParticleEmitterData cfgLoop = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 402);
            cfgLoop.Duration = 0.5f;
            cfgLoop.Looping = 1;
            cfgLoop.EmitRate = 20f;
            cfgLoop.LifetimeMin = 10f;
            cfgLoop.LifetimeMax = 10f;
            EmitterHandle emLoop = ParticleSystem.CreateEmitter(ref pool, in cfgLoop);
            ParticleSystem.Step(ref pool, in transforms, 1.25f);
            Assert.True(!ParticleSystem.IsEmitterFinished(in pool, emLoop), "Looping emitter never finishes");
            Assert.Equal(25, pool.ParticleCount, "Looping emitter emits continuously across loop wraps");
            ParticleSystem.DestroyEmitter(ref pool, emLoop);

            // 3. Prewarm populates live particles immediately at creation without calling Step
            ParticleEmitterData cfgPre = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 403);
            cfgPre.Duration = 1.0f;
            cfgPre.Looping = 1;
            cfgPre.Prewarm = 1;
            cfgPre.EmitRate = 30f;
            cfgPre.LifetimeMin = 0.5f;
            cfgPre.LifetimeMax = 1.0f;
            EmitterHandle emPre = ParticleSystem.CreateEmitter(ref pool, in cfgPre);
            Assert.True(pool.ParticleCount > 10, $"Prewarm populated live particles at creation (got {pool.ParticleCount})");
            Assert.Equal(pool.ParticleCount, ParticleSystem.GetEmitterActiveParticleCount(in pool, emPre), "ActiveParticleCount matches pool after Prewarm");
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Lifecycle zero native leaks");
    }

    private static void TestRateOverDistancePerEmitterCapAndStartRotation()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        var transforms = TransformTable.Create(ref alloc.Persistent, 16, 16);
        var pool = ParticleTable.Create(ref alloc.Persistent, 128, 8);

        try
        {
            // 1. RateOverDistance spawns along travel segment and ignores stationary steps
            ParticleEmitterData cfgDist = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 501);
            cfgDist.Shape = ParticleShape.Point;
            cfgDist.EmitRate = 0f;
            cfgDist.RateOverDistance = 10f;
            cfgDist.SpeedMin = 0f;
            cfgDist.SpeedMax = 0f;
            cfgDist.Gravity = Vec3.Zero;
            cfgDist.Turbulence = 0f;
            cfgDist.LifetimeMin = 5f;
            cfgDist.LifetimeMax = 5f;

            EmitterHandle emDist = ParticleSystem.CreateEmitter(ref pool, in cfgDist);
            ParticleSystem.Step(ref pool, in transforms, 0.1f);
            Assert.Equal(0, pool.ParticleCount, "Stationary RateOverDistance spawns 0");

            ParticleSystem.SetEmitterPosition(ref pool, emDist, new Vec3(0.5f, 0f, 0f));
            ParticleSystem.Step(ref pool, in transforms, 0.1f);
            Assert.Equal(5, pool.ParticleCount, "Moving 0.5 units at RateOverDistance=10 spawns 5 particles");
            Assert.Near(0.1f, pool.PosX[0], 1e-3f, "First trail particle interpolated at 0.1");
            Assert.Near(0.5f, pool.PosX[4], 1e-3f, "Last trail particle interpolated at 0.5");

            // Fractional distance accumulates across steps
            ParticleSystem.SetEmitterPosition(ref pool, emDist, new Vec3(0.55f, 0f, 0f)); // +0.05 -> 0.5 acc
            ParticleSystem.Step(ref pool, in transforms, 0.1f);
            Assert.Equal(5, pool.ParticleCount, "0.5 distance remainder does not spawn yet");
            ParticleSystem.SetEmitterPosition(ref pool, emDist, new Vec3(0.60f, 0f, 0f)); // +0.05 -> 1.0 acc
            ParticleSystem.Step(ref pool, in transforms, 0.1f);
            Assert.Equal(6, pool.ParticleCount, "Accumulated fractional distance spawns 6th particle");
            ParticleSystem.DestroyEmitter(ref pool, emDist);

            // 2. PerEmitterMaxParticles enforces independent cap while other emitter spawns freely
            ParticleEmitterData cfgCapA = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 502);
            cfgCapA.EmitRate = 100f;
            cfgCapA.PerEmitterMaxParticles = 5;
            cfgCapA.LifetimeMin = 5f;
            cfgCapA.LifetimeMax = 5f;

            ParticleEmitterData cfgCapB = ParticleSystem.DefaultEmitter(new Vec3(5f, 0f, 0f), seed: 503);
            cfgCapB.EmitRate = 100f;
            cfgCapB.PerEmitterMaxParticles = 0; // unlimited
            cfgCapB.LifetimeMin = 5f;
            cfgCapB.LifetimeMax = 5f;

            EmitterHandle emA = ParticleSystem.CreateEmitter(ref pool, in cfgCapA);
            EmitterHandle emB = ParticleSystem.CreateEmitter(ref pool, in cfgCapB);
            ParticleSystem.Step(ref pool, in transforms, 0.2f); // A wants 20 -> capped at 5; B spawns 20
            Assert.Equal(5, ParticleSystem.GetEmitterActiveParticleCount(in pool, emA), "Emitter A capped at 5");
            Assert.Equal(20, ParticleSystem.GetEmitterActiveParticleCount(in pool, emB), "Emitter B uncapped at 20");
            Assert.Equal(25, pool.ParticleCount, "Total particles == 25");

            int cleared = ParticleSystem.ClearEmitterParticles(ref pool, emA);
            Assert.Equal(5, cleared, "ClearEmitterParticles removed 5 particles from A");
            Assert.Equal(0, ParticleSystem.GetEmitterActiveParticleCount(in pool, emA), "Emitter A count == 0 after clear");
            Assert.Equal(20, ParticleSystem.GetEmitterActiveParticleCount(in pool, emB), "Emitter B untouched after clearing A");
            ParticleSystem.DestroyEmitter(ref pool, emA);
            ParticleSystem.DestroyEmitter(ref pool, emB);

            // 3. StartRotationMin / StartRotationMax
            ParticleEmitterData cfgRot = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 504);
            cfgRot.EmitRate = 0f;
            cfgRot.AngularVelMin = 0f;
            cfgRot.AngularVelMax = 0f;
            cfgRot.StartRotationMin = 1.0f;
            cfgRot.StartRotationMax = 1.5f;
            cfgRot.LifetimeMin = 5f;
            cfgRot.LifetimeMax = 5f;

            EmitterHandle emRot = ParticleSystem.CreateEmitter(ref pool, in cfgRot);
            ParticleSystem.Burst(ref pool, emRot, 24);
            ParticleSystem.Step(ref pool, in transforms, 0.05f);
            Assert.Equal(24, pool.ParticleCount, "24 rotation particles spawned");
            for (int i = 0; i < 24; i++)
            {
                Assert.True(pool.Rotation[i] >= 1.0f && pool.Rotation[i] <= 1.5f, $"Particle {i} rotation in [1.0, 1.5] (got {pool.Rotation[i]:F4})");
            }
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "RateOverDistance/Cap/Rotation zero native leaks");
    }

    private static void TestDeterministicReseedAndFastForward()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        var transforms = TransformTable.Create(ref alloc.Persistent, 16, 16);
        var pool = ParticleTable.Create(ref alloc.Persistent, 512, 16);

        try
        {
            // Spawn an unrelated emitter B that must remain untouched while scrubbing emitter A
            ParticleEmitterData cfgB = ParticleSystem.DefaultEmitter(new Vec3(10f, 0f, 0f), seed: 999);
            cfgB.EmitRate = 0f;
            cfgB.SpeedMin = 0f;
            cfgB.SpeedMax = 0f;
            cfgB.Gravity = Vec3.Zero;
            cfgB.Turbulence = 0f;
            cfgB.LifetimeMin = 10f;
            cfgB.LifetimeMax = 10f;
            EmitterHandle emB = ParticleSystem.CreateEmitter(ref pool, in cfgB);
            ParticleSystem.Burst(ref pool, emB, 3);
            ParticleSystem.Step(ref pool, in transforms, 0.1f);
            float bAgeBefore = pool.Age[0];

            ParticleEmitterData cfgA = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 4242);
            cfgA.Duration = 2.0f;
            cfgA.Looping = 1;
            cfgA.EmitRate = 25f;
            cfgA.BurstCount = 1;
            cfgA.Bursts[0] = ParticleBurstEvent.Create(time: 0.25f, count: 6, cycles: 2, interval: 0.5f, probability: 0.75f);
            cfgA.UseColorGradient = 1;
            cfgA.ColorGradient = ColorGradient8.DefaultTwoStop(new Vec4(3f, 2f, 1f, 1f), new Vec4(0f, 0f, 0f, 0f));
            cfgA.UseSizeCurve = 1;
            cfgA.SizeCurve = FloatCurve8.DefaultSmooth(0.2f, 1.5f);
            cfgA.UseSpeedCurve = 1;
            cfgA.SpeedCurve = FloatCurve8.DefaultLinear(1.5f, 0.5f);
            EmitterHandle emA = ParticleSystem.CreateEmitter(ref pool, in cfgA);

            Assert.True(ParticleSystem.ReseedAndFastForward(ref pool, emA, 4242u, 1.35f, 1f / 60f, initialBurst: 8), "First fast-forward ok");
            int count1 = ParticleSystem.GetEmitterActiveParticleCount(in pool, emA);
            Assert.True(count1 > 0, "Fast-forward produced live particles");

            // Snapshot A's particle state
            float* snapPosX = stackalloc float[count1];
            float* snapPosY = stackalloc float[count1];
            float* snapVelX = stackalloc float[count1];
            float* snapSize = stackalloc float[count1];
            float* snapAge = stackalloc float[count1];
            int copied = 0;
            for (int p = 0; p < pool.ParticleCount; p++)
            {
                if (pool.EmitterSlot[p] == (ushort)emA.Index)
                {
                    snapPosX[copied] = pool.PosX[p];
                    snapPosY[copied] = pool.PosY[p];
                    snapVelX[copied] = pool.VelX[p];
                    snapSize[copied] = pool.Size[p];
                    snapAge[copied] = pool.Age[p];
                    copied++;
                }
            }

            Assert.Equal(count1, copied, "Copied all emitter A particles");

            // Scrub backward to 0.25s, then forward back to 1.35s -> must be BIT-EXACT identical
            Assert.True(ParticleSystem.ReseedAndFastForward(ref pool, emA, 4242u, 0.25f, 1f / 60f, initialBurst: 8), "Backward scrub ok");
            Assert.True(ParticleSystem.ReseedAndFastForward(ref pool, emA, 4242u, 1.35f, 1f / 60f, initialBurst: 8), "Re-scrub to 1.35s ok");
            Assert.Equal(count1, ParticleSystem.GetEmitterActiveParticleCount(in pool, emA), "Bit-identical particle count after re-scrub");

            int checkedIdx = 0;
            for (int p = 0; p < pool.ParticleCount; p++)
            {
                if (pool.EmitterSlot[p] == (ushort)emA.Index)
                {
                    Assert.Equal(snapPosX[checkedIdx], pool.PosX[p], $"Bit-exact PosX[{checkedIdx}]");
                    Assert.Equal(snapPosY[checkedIdx], pool.PosY[p], $"Bit-exact PosY[{checkedIdx}]");
                    Assert.Equal(snapVelX[checkedIdx], pool.VelX[p], $"Bit-exact VelX[{checkedIdx}]");
                    Assert.Equal(snapSize[checkedIdx], pool.Size[p], $"Bit-exact Size[{checkedIdx}]");
                    Assert.Equal(snapAge[checkedIdx], pool.Age[p], $"Bit-exact Age[{checkedIdx}]");
                    checkedIdx++;
                }
            }

            // Emitter B was completely undisturbed!
            Assert.Equal(3, ParticleSystem.GetEmitterActiveParticleCount(in pool, emB), "Emitter B particle count undisturbed");
            int bFound = 0;
            for (int p = 0; p < pool.ParticleCount; p++)
            {
                if (pool.EmitterSlot[p] == (ushort)emB.Index)
                {
                    Assert.Equal(bAgeBefore, pool.Age[p], "Emitter B age undisturbed by scrubbing A");
                    bFound++;
                }
            }

            Assert.Equal(3, bFound, "Verified all 3 emitter B particles");
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Deterministic scrub zero native leaks");
    }

    private static void TestVelocityStretchAndCustomParamsGpuInstance()
    {
        NativeMemoryTracker.ResetStatsForTest();
        Assert.Equal(112, sizeof(ParticleGpuInstance), "ParticleGpuInstance == 112 bytes (7 x float4, 16B aligned)");

        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 256 * 1024, 256 * 1024, 64 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 64, 128);

        try
        {
            // 1. Explicit VelocityStretchScale + SpeedCurve + CustomParams
            ParticleEmitterData cfgStretch = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 601);
            cfgStretch.Shape = ParticleShape.Point;
            cfgStretch.BaseDirection = new Vec3(1f, 0f, 0f);
            cfgStretch.SpreadAngleRad = 0f;
            cfgStretch.EmitRate = 0f;
            cfgStretch.SpeedMin = 8f;
            cfgStretch.SpeedMax = 8f;
            cfgStretch.Gravity = Vec3.Zero;
            cfgStretch.Drag = 0f;
            cfgStretch.Turbulence = 0f;
            cfgStretch.LifetimeMin = 2.0f;
            cfgStretch.LifetimeMax = 2.0f;
            cfgStretch.VelocityStretchScale = 3.25f;
            cfgStretch.UseSpeedCurve = 1;
            cfgStretch.SpeedCurve = FloatCurve8.DefaultConstant(0.5f);
            cfgStretch.CustomParams = new Vec4(1.5f, -2.0f, 0.75f, 42.0f);

            EmitterHandle emStretch = ParticleSystem.CreateEmitter(ref world.Particles, in cfgStretch);
            ParticleSystem.Burst(ref world.Particles, emStretch, 1);

            // 2. Legacy StretchedBillboard = 1 with VelocityStretchScale = 0 -> defaults to 2.5f
            ParticleEmitterData cfgLegacy = cfgStretch;
            cfgLegacy.VelocityStretchScale = 0f;
            cfgLegacy.StretchedBillboard = 1;
            cfgLegacy.UseSpeedCurve = 0;
            cfgLegacy.CustomParams = new Vec4(0.1f, 0.2f, 0.3f, 0.4f);
            EmitterHandle emLegacy = ParticleSystem.CreateEmitter(ref world.Particles, in cfgLegacy);
            ParticleSystem.Burst(ref world.Particles, emLegacy, 1);

            // 3. Unstretched billboard -> RotExtra.Y == 0
            ParticleEmitterData cfgPlain = cfgLegacy;
            cfgPlain.StretchedBillboard = 0;
            cfgPlain.VelocityStretchScale = 0f;
            EmitterHandle emPlain = ParticleSystem.CreateEmitter(ref world.Particles, in cfgPlain);
            ParticleSystem.Burst(ref world.Particles, emPlain, 1);

            ParticleSystem.Step(ref world.Particles, in world.Transforms, 0.5f); // normAge = 0.25

            CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(0f, 0f, 8f), Vec3.Zero);
            TransformSystem.PropagateHierarchy(ref world.Transforms);
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 640, 360);
            var shaders = new RenderShaderDefaults { Particle = ShaderHandle.Create(1, 1) };

            alloc.BeginFrame();
            BatchRenderer.ExtractRenderPacket(in shaders, in world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out RenderPacket pkt);
            Assert.Equal(3, pkt.Particles.Count, "3 particles extracted");

            ParticleGpuInstance gStretch = pkt.Particles[0];
            Assert.Near(3.25f, gStretch.RotExtra.Y, 1e-4f, "Explicit VelocityStretchScale carried in RotExtra.Y");
            Assert.Near(4.0f, gStretch.Velocity.X, 1e-4f, "Velocity.X reflects SpeedCurve (8 * 0.5 = 4)");
            Assert.Near(0.0f, gStretch.Velocity.Y, 1e-4f, "Velocity.Y == 0");
            Assert.Near(0.0f, gStretch.Velocity.Z, 1e-4f, "Velocity.Z == 0");
            Assert.Near(0.25f, gStretch.Velocity.W, 1e-4f, "Velocity.W carries normalizedAge == 0.25");
            AssertVec4Near(new Vec4(1.5f, -2.0f, 0.75f, 42.0f), gStretch.CustomParams, 1e-4f, "CustomParams forwarded to GPU instance");

            ParticleGpuInstance gLegacy = pkt.Particles[1];
            Assert.Near(ParticleSystem.DefaultVelocityStretchScale, gLegacy.RotExtra.Y, 1e-4f, "Legacy StretchedBillboard=1 maps to DefaultVelocityStretchScale (2.5)");
            Assert.Near(8.0f, gLegacy.Velocity.X, 1e-4f, "Legacy emitter Velocity.X == 8");
            AssertVec4Near(new Vec4(0.1f, 0.2f, 0.3f, 0.4f), gLegacy.CustomParams, 1e-4f, "Legacy emitter CustomParams forwarded");

            ParticleGpuInstance gPlain = pkt.Particles[2];
            Assert.Near(0.0f, gPlain.RotExtra.Y, 1e-5f, "Unstretched emitter RotExtra.Y == 0");
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "VelocityStretch/CustomParams zero native leaks");
    }

    private static void TestLegacyAndV2JsonRoundTripCompoundAndLevelGpuPlumbing()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("vfxv2");
        var alloc = EngineAllocators.Create(6 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var levelArena = LinearArena.Create(1 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 256);

        try
        {
            // 1. Legacy v1 JSON with stretchedBillboard:true and NO v2 fields
            ReadOnlySpan<byte> legacyStretchJson =
                "{\"schemaVersion\":1,\"name\":\"legacy_sparks\",\"stretchedBillboard\":true,\"emitRate\":24,\"startColor\":[1,0.5,0,1],\"endColor\":[0.5,0,0,0]}"u8;
            Assert.True(VfxDataSystem.TryLoadFromBytes(legacyStretchJson, out VfxPresetData legacyLoaded, out string legErr), $"Legacy v1 loaded ({legErr})");
            Assert.Equal((byte)1, legacyLoaded.StretchedBillboard, "Legacy stretchedBillboard == 1");
            Assert.Near(ParticleSystem.DefaultVelocityStretchScale, legacyLoaded.VelocityStretchScale, 1e-4f, "Legacy stretchedBillboard:true defaults VelocityStretchScale to 2.5");
            Assert.Equal((byte)1, legacyLoaded.Looping, "Legacy omits looping -> defaults to 1");
            Assert.Near(0f, legacyLoaded.Duration, 1e-5f, "Legacy omits duration -> defaults to 0 (infinite)");
            Assert.Near(0f, legacyLoaded.StartRotationMin, 1e-5f, "Legacy StartRotationMin defaults to 0");
            Assert.Near(DetMath.TwoPi, legacyLoaded.StartRotationMax, 1e-4f, "Legacy StartRotationMax defaults to TwoPi");
            Assert.Equal((byte)0, legacyLoaded.UseColorGradient, "Legacy UseColorGradient defaults to 0");
            AssertVec4Near(new Vec4(1f, 0.5f, 0f, 1f), legacyLoaded.ColorGradient.Evaluate(0f), 1e-4f, "Default ColorGradient seeded from legacy StartColor");
            AssertVec4Near(new Vec4(0.5f, 0f, 0f, 0f), legacyLoaded.ColorGradient.Evaluate(1f), 1e-4f, "Default ColorGradient seeded from legacy EndColor");

            // 1b. Verify real ShowcaseGame hit_spark.vfx.json loads with exact backward compatibility
            string? hitSparkPath = FindRepoFile(Path.Combine("src", "ShowcaseGame", "assets", "vfx", "hit_spark.vfx.json"));
            if (!string.IsNullOrEmpty(hitSparkPath))
            {
                Assert.True(VfxDataSystem.TryLoadFromFile(hitSparkPath, out VfxPresetData hitSpark, out string hsErr), $"ShowcaseGame hit_spark.vfx.json loaded ({hsErr})");
                Assert.Equal("Hit Spark", hitSpark.Name.ToString(), "hit_spark Name");
                Assert.Equal((byte)0, hitSpark.StretchedBillboard, "hit_spark StretchedBillboard == 0");
                Assert.Near(0f, hitSpark.VelocityStretchScale, 1e-5f, "hit_spark VelocityStretchScale == 0");
                Assert.Equal(16, hitSpark.InitialBurst, "hit_spark InitialBurst == 16");
                Assert.Equal((byte)1, hitSpark.Looping, "hit_spark Looping defaults to 1");
                Assert.Equal((byte)0, hitSpark.UseColorGradient, "hit_spark UseColorGradient defaults to 0");
            }

            // 2. Full v2 single-emitter JSON round-trip
            VfxPresetData v2 = VfxPresetData.Default;
            v2.Name = FixedString64.From("plasma_v2");
            v2.CustomShaderName = FixedString256.From("shaders/custom_plasma");
            v2.Duration = 2.5f;
            v2.Looping = 0;
            v2.StartDelay = 0.2f;
            v2.Prewarm = 1;
            v2.RateOverDistance = 12.5f;
            v2.PerEmitterMaxParticles = 48;
            v2.StartRotationMin = -0.5f;
            v2.StartRotationMax = 0.75f;
            v2.VelocityStretchScale = 4.25f;
            v2.StretchedBillboard = 1;
            v2.CustomParams = new Vec4(2.5f, 0.5f, -1.25f, 9.0f);
            v2.UseColorGradient = 1;
            v2.ColorGradient = ColorGradient8.DefaultTwoStop(new Vec4(5.0f, 3.0f, 1.0f, 1.0f), new Vec4(0.1f, 0.0f, 0.5f, 0.0f));
            v2.ColorGradient.TryAddStop(0.4f, new Vec4(2.0f, 4.0f, 6.0f, 0.9f));
            v2.UseSizeCurve = 1;
            v2.SizeCurve = FloatCurve8.DefaultSmooth(0.25f, 1.5f);
            v2.SizeCurve.SetKey(0, 0f, 0.25f, 0f, 2.5f);
            v2.SizeCurve.SetKey(1, 1f, 1.5f, -1.0f, 0f);
            v2.UseSpeedCurve = 1;
            v2.SpeedCurve = FloatCurve8.DefaultLinear(2.0f, 0.2f);
            v2.SpeedCurve.InterpMode = FloatCurveInterpMode.Step;
            v2.BurstCount = 2;
            v2.Bursts[0] = ParticleBurstEvent.Create(0.1f, 10, cycles: 3, interval: 0.25f, probability: 0.8f);
            v2.Bursts[1] = ParticleBurstEvent.Create(0.5f, 20, cycles: 0, interval: 0.5f, probability: 1.0f);

            byte[] v2Bytes = VfxDataSystem.SerializeToUtf8(in v2, indented: true);
            Assert.True(VfxDataSystem.TryLoadFromBytes(v2Bytes, out VfxPresetData v2Reload, out string v2Err), $"v2 JSON reloaded ({v2Err})");
            Assert.Near(v2.Duration, v2Reload.Duration, 1e-4f, "v2 Duration");
            Assert.Equal(v2.Looping, v2Reload.Looping, "v2 Looping");
            Assert.Near(v2.StartDelay, v2Reload.StartDelay, 1e-4f, "v2 StartDelay");
            Assert.Equal(v2.Prewarm, v2Reload.Prewarm, "v2 Prewarm");
            Assert.Near(v2.RateOverDistance, v2Reload.RateOverDistance, 1e-4f, "v2 RateOverDistance");
            Assert.Equal(v2.PerEmitterMaxParticles, v2Reload.PerEmitterMaxParticles, "v2 PerEmitterMaxParticles");
            Assert.Near(v2.StartRotationMin, v2Reload.StartRotationMin, 1e-4f, "v2 StartRotationMin");
            Assert.Near(v2.StartRotationMax, v2Reload.StartRotationMax, 1e-4f, "v2 StartRotationMax");
            Assert.Near(v2.VelocityStretchScale, v2Reload.VelocityStretchScale, 1e-4f, "v2 VelocityStretchScale");
            Assert.Equal((byte)1, v2Reload.StretchedBillboard, "v2 StretchedBillboard synced");
            AssertVec4Near(v2.CustomParams, v2Reload.CustomParams, 1e-4f, "v2 CustomParams");
            Assert.Equal((byte)1, v2Reload.UseColorGradient, "v2 UseColorGradient");
            Assert.Equal(3, v2Reload.ColorGradient.Count, "v2 ColorGradient stop count");
            AssertVec4Near(new Vec4(2.0f, 4.0f, 6.0f, 0.9f), v2Reload.ColorGradient.Evaluate(0.4f), 1e-4f, "v2 HDR stop preserved");
            Assert.Equal((byte)1, v2Reload.UseSizeCurve, "v2 UseSizeCurve");
            Assert.Equal((byte)FloatCurveInterpMode.Smooth, (byte)v2Reload.SizeCurve.InterpMode, "v2 SizeCurve InterpMode");
            Assert.Near(2.5f, v2Reload.SizeCurve.GetKey(0).OutTangent, 1e-4f, "v2 SizeCurve OutTangent");
            Assert.Equal((byte)1, v2Reload.UseSpeedCurve, "v2 UseSpeedCurve");
            Assert.Equal((byte)FloatCurveInterpMode.Step, (byte)v2Reload.SpeedCurve.InterpMode, "v2 SpeedCurve InterpMode");
            Assert.Equal(2, v2Reload.BurstCount, "v2 BurstCount");
            Assert.Equal(10, v2Reload.Bursts[0].Count, "v2 Burst[0].Count");
            Assert.Equal(3, v2Reload.Bursts[0].Cycles, "v2 Burst[0].Cycles");
            Assert.Near(0.8f, v2Reload.Bursts[0].Probability, 1e-4f, "v2 Burst[0].Probability");
            Assert.Equal(0, v2Reload.Bursts[1].Cycles, "v2 Burst[1].Cycles (infinite)");

            // 3. Compound multi-emitter JSON round-trip (3 layers with LocalOffset & Enabled)
            VfxPresetData layer0Preset = v2;
            layer0Preset.Name = FixedString64.From("core_flash");
            layer0Preset.Prewarm = 0;

            VfxPresetData layer1Preset = VfxPresetData.Default;
            layer1Preset.Name = FixedString64.From("rising_smoke");
            layer1Preset.CustomShaderName = FixedString256.From("shaders/custom_plasma");
            layer1Preset.EmitRate = 15f;

            VfxPresetData layer2Preset = VfxPresetData.Default;
            layer2Preset.Name = FixedString64.From("disabled_sparks");
            layer2Preset.EmitRate = 50f;

            VfxCompoundData compound = default;
            compound.Name = FixedString64.From("plasma_explosion");
            compound.IsCompound = 1;
            Assert.True(compound.TryAddLayer(VfxLayerData.FromPreset(in layer0Preset, new Vec3(0f, 0.5f, 0f), enabled: true)), "Added layer 0");
            Assert.True(compound.TryAddLayer(VfxLayerData.FromPreset(in layer1Preset, new Vec3(1f, 2f, -0.5f), enabled: true)), "Added layer 1");
            Assert.True(compound.TryAddLayer(VfxLayerData.FromPreset(in layer2Preset, new Vec3(-1f, 0f, 0f), enabled: false)), "Added layer 2");

            string compoundPath = Path.Combine(tempDir, "vfx", "explosion.vfx.json");
            VfxDataSystem.SaveCompoundToFile(compoundPath, in compound, indented: true);

            Assert.True(VfxDataSystem.TryLoadCompoundFromFile(compoundPath, out VfxCompoundData loadedComp, out string compErr), $"Compound loaded ({compErr})");
            Assert.Equal((byte)1, loadedComp.IsCompound, "Compound IsCompound == 1");
            Assert.Equal("plasma_explosion", loadedComp.Name.ToString(), "Compound Name");
            Assert.Equal(3, loadedComp.LayerCount, "Compound LayerCount == 3");
            AssertVec3Near(new Vec3(1f, 2f, -0.5f), loadedComp.GetLayer(1).LocalOffset, 1e-4f, "Layer 1 LocalOffset");
            Assert.Equal((byte)0, loadedComp.GetLayer(2).Enabled, "Layer 2 Enabled == 0");
            Assert.Equal("core_flash", loadedComp.GetLayer(0).Preset.Name.ToString(), "Layer 0 Preset Name");

            // Legacy TryLoadFromFile on compound JSON returns layer 0 gracefully
            Assert.True(VfxDataSystem.TryLoadFromFile(compoundPath, out VfxPresetData firstOnly, out string firstErr), $"Single TryLoadFromFile reads layer 0 ({firstErr})");
            Assert.Equal("core_flash", firstOnly.Name.ToString(), "Single TryLoadFromFile returned layer 0");

            // Flat shorthand "emitters" JSON parses cleanly
            ReadOnlySpan<byte> flatCompoundJson =
                "{\"schemaVersion\":2,\"name\":\"flat_fx\",\"emitters\":[{\"name\":\"a\",\"localOffset\":[1,2,3],\"emitRate\":12},{\"name\":\"b\",\"enabled\":false,\"emitRate\":8}]}"u8;
            Assert.True(VfxDataSystem.TryLoadCompoundFromBytes(flatCompoundJson, out VfxCompoundData flatComp, out string flatErr), $"Flat emitters[] parsed ({flatErr})");
            Assert.Equal(2, flatComp.LayerCount, "Flat emitters[] LayerCount == 2");
            AssertVec3Near(new Vec3(1f, 2f, 3f), flatComp.GetLayer(0).LocalOffset, 1e-4f, "Flat layer 0 LocalOffset");
            Assert.Equal((byte)0, flatComp.GetLayer(1).Enabled, "Flat layer 1 Enabled == 0");

            // Invalid v2 / compound JSON rejected cleanly
            Assert.True(!VfxDataSystem.TryLoadCompoundFromBytes("{\"schemaVersion\":2,\"layers\":[]}"u8, out _, out _), "Empty compound layers rejected");
            Assert.True(!VfxDataSystem.TryLoadCompoundFromBytes("{\"schemaVersion\":2,\"layers\":[{}],\"emitters\":[{}]}"u8, out _, out _), "Duplicate layers+emitters rejected");
            Assert.True(!VfxDataSystem.TryLoadFromBytes("{\"duration\":-1}"u8, out _, out _), "Negative duration rejected");
            Assert.True(!VfxDataSystem.TryLoadFromBytes("{\"velocityStretchScale\":-0.5}"u8, out _, out _), "Negative velocityStretchScale rejected");
            Assert.True(!VfxDataSystem.TryLoadFromBytes("{\"bursts\":[{\"probability\":1.5}]}"u8, out _, out _), "Burst probability > 1 rejected");
            Assert.True(!VfxDataSystem.TryLoadFromBytes("{\"sizeCurve\":{\"interpMode\":\"Invalid\"}}"u8, out _, out _), "Invalid curve interpMode rejected");

            // 4. LevelDataSystem.InstantiateVisuals GPU plumbing + compound spawning
            GpuShaderSlot* mockShaderSlots = alloc.Scratch.Alloc<GpuShaderSlot>(4, 16);
            ShaderHandle expectedShaderH = ShaderHandle.Create(2, 1);
            mockShaderSlots[2] = new GpuShaderSlot
            {
                Handle = expectedShaderH,
                Name = StringId.Hash("shaders/custom_plasma"),
                Alive = 1,
            };
            GpuContext mockGpu = default;
            mockGpu.Initialized = 1;
            mockGpu.Shaders = mockShaderSlots;
            mockGpu.MaxShaders = 4;

            LevelObjectData* objs = levelArena.Alloc<LevelObjectData>(1, 64);
            objs[0] = LevelObjectData.Default;
            objs[0].Name = FixedString64.From("explosion_node");
            objs[0].Kind = LevelObjectKind.ParticleEmitter;
            objs[0].Position = new Vec3(10f, 5f, -3f);
            objs[0].AssetName = FixedString256.From("vfx/explosion.vfx.json");
            objs[0].LayerMask = 1u << 2;

            LevelAssetData level = new LevelAssetData
            {
                SchemaVersion = LevelDataSystem.CurrentSchemaVersion,
                Name = FixedString64.From("vfx_gpu_plumb_level"),
                Objects = objs,
                ObjectCount = 1,
            };

            SceneId sceneWithGpu = SceneId.Create(1, 1);
            SceneLighting lighting = SceneLighting.Default;
            LevelInstanceSummary summaryGpu = LevelDataSystem.InstantiateVisuals(
                ref world,
                in level,
                sceneWithGpu,
                ref lighting,
                ref alloc.Scratch,
                baseDir: tempDir,
                gpu: &mockGpu);

            Assert.Equal(3, summaryGpu.SpawnedEmitters, "LevelDataSystem spawned all 3 layers of compound .vfx.json");
            Assert.Equal(3, world.Particles.ActiveEmitters, "World has 3 active emitters");

            int resolvedShaderCount = 0;
            int disabledLayerCount = 0;
            bool foundOffsetLayer = false;
            for (int i = 0; i < world.Particles.EmitterCapacity; i++)
            {
                if (world.Particles.EmitterAlive[i] == 0)
                {
                    continue;
                }

                ref readonly ParticleEmitterData em = ref world.Particles.Emitters[i];
                Assert.Equal(1u << 2, em.LayerMask, "Level LayerMask applied to compound layer");
                if (em.CustomShader == expectedShaderH)
                {
                    resolvedShaderCount++;
                }

                if (em.Enabled == 0)
                {
                    disabledLayerCount++;
                }

                if (MathF.Abs(em.Position.X - 11f) < 1e-3f && MathF.Abs(em.Position.Y - 7f) < 1e-3f)
                {
                    foundOffsetLayer = true;
                }
            }

            Assert.Equal(2, resolvedShaderCount, "GpuContext* resolved custom particle shader on 2 compound layers");
            Assert.Equal(1, disabledLayerCount, "Disabled compound layer stayed disabled");
            Assert.True(foundOffsetLayer, "Compound layer LocalOffset (1,2,-0.5) applied to world position (10,5,-3)");

            // Verify gpu == null preserves backward-compatible headless behavior (CustomShader stays invalid)
            EngineWorldSystem.DestroySceneObjects(ref world, sceneWithGpu, ref alloc.Scratch);
            SceneId sceneNoGpu = SceneId.Create(2, 1);
            LevelInstanceSummary summaryNoGpu = LevelDataSystem.InstantiateVisuals(
                ref world,
                in level,
                sceneNoGpu,
                ref lighting,
                ref alloc.Scratch,
                baseDir: tempDir);
            Assert.Equal(3, summaryNoGpu.SpawnedEmitters, "Headless InstantiateVisuals still spawns all 3 compound layers");
            for (int i = 0; i < world.Particles.EmitterCapacity; i++)
            {
                if (world.Particles.EmitterAlive[i] != 0)
                {
                    Assert.True(!world.Particles.Emitters[i].CustomShader.IsValid, "Headless gpu=null leaves CustomShader invalid");
                }
            }

            EngineWorldSystem.DestroySceneObjects(ref world, sceneNoGpu, ref alloc.Scratch);

            // 5. SyncCompound add/update/remove + ReseedAndFastForwardCompound
            VfxCompoundInstance inst = VfxDataSystem.SpawnCompound(ref world, in loadedComp, new Vec3(0f, 1f, 0f), gpu: &mockGpu);
            Assert.Equal(3, inst.Count, "SpawnCompound spawned 3 layers");
            VfxDataSystem.ReseedAndFastForwardCompound(ref world.Particles, in inst, in loadedComp, 0.5f);
            Assert.True(world.Particles.ParticleCount > 0, "ReseedAndFastForwardCompound generated particles");

            loadedComp.RemoveLayer(2);
            int synced = VfxDataSystem.SyncCompound(ref world, ref inst, in loadedComp, new Vec3(0f, 1f, 0f), gpu: &mockGpu);
            Assert.Equal(2, synced, "SyncCompound shrunk active layers to 2");
            Assert.Equal(2, world.Particles.ActiveEmitters, "Removed layer emitter destroyed");

            VfxDataSystem.DestroyCompound(ref world, ref inst);
            Assert.Equal(0, inst.Count, "DestroyCompound cleared instance");
            Assert.Equal(0, world.Particles.ActiveEmitters, "DestroyCompound destroyed all emitters");

            // 6. FollowEntity + LocalOffset follows parent WorldMatrix rotation/translation in Step
            EntityId followEnt = EntitySystem.Spawn(ref world.Entities);
            Quat rot90Y = Quat.FromAxisAngle(Vec3.UnitY, DetMath.HalfPi);
            TransformSystem.Add(ref world.Transforms, followEnt, new Vec3(10f, 0f, 0f), rot90Y, Vec3.One);
            TransformSystem.PropagateHierarchy(ref world.Transforms);
            VfxCompoundData offsetComp = default;
            offsetComp.Name = FixedString64.From("rot_offset");
            offsetComp.IsCompound = 1;
            offsetComp.TryAddLayer(VfxLayerData.FromPreset(in layer1Preset, new Vec3(2f, 0f, 0f), enabled: true));
            VfxCompoundInstance followInst = VfxDataSystem.SpawnCompound(ref world, in offsetComp, new Vec3(10f, 0f, 0f), followEntity: followEnt);
            ParticleEmitterData* followEm = ParticleSystem.TryGetEmitter(in world.Particles, followInst.GetEmitter(0));
            Assert.True(followEm != null, "FollowOffset emitter spawned");
            Vec3 expectedRotatedPos = new Vec3(10f, 0f, 0f) + rot90Y.Rotate(new Vec3(2f, 0f, 0f));
            AssertVec3Near(expectedRotatedPos, followEm->Position, 1e-3f, "SpawnCompound transformed LocalOffset by parent WorldMatrix");

            TransformSystem.SetLocalPosition(ref world.Transforms, followEnt, new Vec3(20f, 3f, -4f));
            TransformSystem.PropagateHierarchy(ref world.Transforms);
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            Vec3 expectedMovedPos = new Vec3(20f, 3f, -4f) + rot90Y.Rotate(new Vec3(2f, 0f, 0f));
            AssertVec3Near(expectedMovedPos, followEm->Position, 1e-3f, "ParticleSystem.Step preserved rotated FollowOffset");
            VfxDataSystem.DestroyCompound(ref world, ref followInst);
        }
        finally
        {
            levelArena.Dispose();
            alloc.Dispose();
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "V2 JSON/Compound/Level zero native leaks");
    }

    private static void TestZeroGcHotLoopAndZeroNativeLeaks()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 64 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 64, 512);

        try
        {
            VfxPresetData p0 = VfxPresetData.Default;
            p0.EmitRate = 30f;
            p0.RateOverDistance = 5f;
            p0.PerEmitterMaxParticles = 128;
            p0.VelocityStretchScale = 2.5f;
            p0.CustomParams = new Vec4(1f, 2f, 3f, 4f);
            p0.UseColorGradient = 1;
            p0.ColorGradient = ColorGradient8.DefaultTwoStop(new Vec4(3f, 2f, 1f, 1f), new Vec4(0f, 0f, 0f, 0f));
            p0.UseSizeCurve = 1;
            p0.SizeCurve = FloatCurve8.DefaultSmooth(0.5f, 1.5f);
            p0.UseSpeedCurve = 1;
            p0.SpeedCurve = FloatCurve8.DefaultLinear(1.2f, 0.4f);
            p0.Duration = 1.0f;
            p0.Looping = 1;
            p0.BurstCount = 1;
            p0.Bursts[0] = ParticleBurstEvent.Create(0.2f, 6, cycles: 2, interval: 0.3f, probability: 0.9f);

            VfxCompoundData compound = default;
            compound.Name = FixedString64.From("gc_compound");
            compound.IsCompound = 1;
            compound.TryAddLayer(VfxLayerData.FromPreset(in p0, Vec3.Zero, enabled: true));
            compound.TryAddLayer(VfxLayerData.FromPreset(in p0, new Vec3(0f, 1f, 0f), enabled: true));

            VfxCompoundInstance inst = VfxDataSystem.SpawnCompound(ref world, in compound, Vec3.Zero);
            CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(0f, 2f, 8f), Vec3.Zero);
            TransformSystem.PropagateHierarchy(ref world.Transforms);
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 640, 360);
            var shaders = new RenderShaderDefaults { Particle = ShaderHandle.Create(1, 1) };

            // Warmup JIT
            alloc.BeginFrame();
            VfxDataSystem.SyncCompound(ref world, ref inst, in compound, new Vec3(0.1f, 0f, 0f));
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            BatchRenderer.ExtractRenderPacket(in shaders, in world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out _);
            ParticleSystem.ReseedAndFastForward(ref world.Particles, inst.GetEmitter(0), 1337u, 0.25f, 1f / 60f);

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 60; f++)
            {
                alloc.BeginFrame();
                VfxDataSystem.SyncCompound(ref world, ref inst, in compound, new Vec3(0.05f * f, 0f, 0f));
                ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
                BatchRenderer.ExtractRenderPacket(in shaders, in world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out _);
            }

            ParticleSystem.ReseedAndFastForward(ref world.Particles, inst.GetEmitter(0), 1337u, 0.5f, 1f / 60f);
            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "60 ticks of Particle v2 Step + ExtractRenderPacket + SyncCompound + ReseedAndFastForward allocate 0 GC bytes");

            VfxDataSystem.DestroyCompound(ref world, ref inst);
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after Particle v2 hot-loop GC test");
    }

    private static void TestLoopingBurstOverflowAndStaleLoopCount()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 1 * 1024 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 64, 4096);

        try
        {
            // (a) Tiny Duration + huge ElapsedTime (activeEnd / dur > int.MaxValue) completes cleanly without hang or NaN
            ParticleEmitterData overflowCfg = ParticleSystem.DefaultEmitter(Vec3.Zero);
            overflowCfg.EmitRate = 0f;
            overflowCfg.Duration = 1e-6f;
            overflowCfg.Looping = 1;
            overflowCfg.LifetimeMin = 1f;
            overflowCfg.LifetimeMax = 1f;
            overflowCfg.PerEmitterMaxParticles = 16;
            overflowCfg.BurstCount = 1;
            overflowCfg.Bursts[0] = new ParticleBurstEvent
            {
                Time = 0f,
                Count = 2,
                Cycles = 1,
                Interval = 0f,
                Probability = 1f,
            };

            EmitterHandle hOverflow = ParticleSystem.CreateEmitter(ref world.Particles, in overflowCfg);
            ParticleEmitterData* emOverflow = ParticleSystem.TryGetEmitter(in world.Particles, hOverflow);
            Assert.True(emOverflow != null, "Overflow test emitter created");
            emOverflow->ElapsedTime = 1e6f; // 1e6 / 1e-6 = 1e12 > int.MaxValue
            emOverflow->LoopCount = -5;     // Negative loop count must not underflow/overflow deltaLoops

            ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            Assert.Equal(int.MaxValue - 1, emOverflow->LoopCount, "LoopCount clamped safely to int.MaxValue - 1 without overflow");
            Assert.True(emOverflow->ActiveParticleCount > 0 && emOverflow->ActiveParticleCount <= 16, "Capped particle spawn succeeded cleanly");
            for (int i = 0; i < world.Particles.ParticleCount; i++)
            {
                Assert.True(float.IsFinite(world.Particles.PosX[i]) && float.IsFinite(world.Particles.Lifetime[i]), "Spawned particle state is finite");
            }

            ParticleSystem.DestroyEmitter(ref world.Particles, hOverflow);

            // (b) Looping emitter with BurstCount == 0 updates LoopCount and does not replay past loops when a burst is added later
            ParticleEmitterData liveCfg = ParticleSystem.DefaultEmitter(Vec3.Zero);
            liveCfg.EmitRate = 0f;
            liveCfg.Duration = 1.0f;
            liveCfg.Looping = 1;
            liveCfg.LifetimeMin = 5f;
            liveCfg.LifetimeMax = 5f;
            liveCfg.BurstCount = 0;

            EmitterHandle hLive = ParticleSystem.CreateEmitter(ref world.Particles, in liveCfg);
            ParticleEmitterData* emLive = ParticleSystem.TryGetEmitter(in world.Particles, hLive);
            Assert.True(emLive != null, "Live burst-addition emitter created");

            for (int s = 0; s < 30; s++)
            {
                ParticleSystem.Step(ref world.Particles, in world.Transforms, 1.0f);
            }

            Assert.Equal(30, emLive->LoopCount, "LoopCount advances to 30 even while BurstCount == 0");
            Assert.Equal(0, emLive->ActiveParticleCount, "Zero particles spawned while BurstCount == 0");

            // Add a scheduled burst live after 30 loops have already elapsed
            emLive->Bursts[0] = new ParticleBurstEvent
            {
                Time = 0.0f,
                Count = 3,
                Cycles = 1,
                Interval = 0f,
                Probability = 1f,
            };
            emLive->BurstCount = 1;

            ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            Assert.Equal(3, emLive->ActiveParticleCount, "Adding burst live at loop 30 fires only current loop (3 particles, not 31-loop burst storm)");
            ParticleSystem.DestroyEmitter(ref world.Particles, hLive);

            // (c) Shrinking and re-expanding BurstCount across a loop wrap resets all MaxBursts slots
            ParticleEmitterData shrinkCfg = ParticleSystem.DefaultEmitter(Vec3.Zero);
            shrinkCfg.EmitRate = 0f;
            shrinkCfg.Duration = 1.0f;
            shrinkCfg.Looping = 1;
            shrinkCfg.LifetimeMin = 5f;
            shrinkCfg.LifetimeMax = 5f;
            shrinkCfg.BurstCount = 2;
            shrinkCfg.Bursts[0] = new ParticleBurstEvent { Time = 0.1f, Count = 2, Cycles = 1, Interval = 0f, Probability = 1f };
            shrinkCfg.Bursts[1] = new ParticleBurstEvent { Time = 0.2f, Count = 4, Cycles = 1, Interval = 0f, Probability = 1f };

            EmitterHandle hShrink = ParticleSystem.CreateEmitter(ref world.Particles, in shrinkCfg);
            ParticleEmitterData* emShrink = ParticleSystem.TryGetEmitter(in world.Particles, hShrink);
            Assert.True(emShrink != null, "Shrink/expand burst emitter created");

            // Loop 0: fire both bursts at t = 0.5s
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 0.5f);
            Assert.Equal(6, emShrink->ActiveParticleCount, "Loop 0 fires both burst slots (2 + 4 = 6)");
            Assert.Equal(1, emShrink->BurstFiredCycles[0], "Slot 0 fired in loop 0");
            Assert.Equal(1, emShrink->BurstFiredCycles[1], "Slot 1 fired in loop 0");

            // Clear particles, shrink BurstCount to 1, and cross into loop 1 (t = 1.05s, before 0.1s/0.2s)
            ParticleSystem.ClearEmitterParticles(ref world.Particles, hShrink);
            emShrink->BurstCount = 1;
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 0.55f);
            Assert.Equal(1, emShrink->LoopCount, "Crossed into loop 1");
            Assert.Equal(0, emShrink->BurstFiredCycles[0], "Slot 0 reset on loop wrap");
            Assert.Equal(0, emShrink->BurstFiredCycles[1], "Hidden slot 1 also reset on loop wrap");

            // Re-expand BurstCount to 2 and advance past 0.2s in loop 1 (t = 1.35s)
            emShrink->BurstCount = 2;
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 0.30f);
            Assert.Equal(6, emShrink->ActiveParticleCount, "Re-expanded slot 1 fires cleanly in loop 1 (2 + 4 = 6)");
            ParticleSystem.DestroyEmitter(ref world.Particles, hShrink);
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after looping burst overflow/stale loop tests");
    }

    private static void TestDisabledFiniteEmitterDoesNotExpire()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 256 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 64, 1024);

        try
        {
            ParticleEmitterData cfg = ParticleSystem.DefaultEmitter(Vec3.Zero);
            cfg.Duration = 0.5f;
            cfg.Looping = 0;
            cfg.EmitRate = 20f;
            cfg.Enabled = 0;
            cfg.StartDelay = 0f;
            cfg.LifetimeMin = 2.0f;
            cfg.LifetimeMax = 2.0f;

            EmitterHandle h = ParticleSystem.CreateEmitter(ref world.Particles, in cfg);
            ParticleEmitterData* em = ParticleSystem.TryGetEmitter(in world.Particles, h);
            Assert.True(em != null, "Disabled finite emitter created");

            // Step 2 full seconds while disabled — ElapsedTime must stay 0 and emitter must not expire
            for (int f = 0; f < 120; f++)
            {
                ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            }

            Assert.Near(0f, em->ElapsedTime, 1e-6f, "ElapsedTime does not advance while Enabled == 0");
            Assert.True(!ParticleSystem.IsEmitterFinished(in world.Particles, h), "Disabled finite emitter does not finish before being enabled");
            Assert.Equal(0, ParticleSystem.GetEmitterActiveParticleCount(in world.Particles, h), "No rate particles emitted while disabled");

            // Manual PendingBurst still works while Enabled == 0 (when StartDelay <= 0) without advancing ElapsedTime
            ParticleSystem.Burst(ref world.Particles, h, 4);
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            Assert.Equal(4, ParticleSystem.GetEmitterActiveParticleCount(in world.Particles, h), "Manual PendingBurst still services while Enabled == 0");
            Assert.Near(0f, em->ElapsedTime, 1e-6f, "Manual burst while disabled does not advance ElapsedTime");
            Assert.True(!ParticleSystem.IsEmitterFinished(in world.Particles, h), "Still not finished after manual burst while disabled");

            // Now enable and verify it emits across its full 0.5s Duration before finishing
            ParticleSystem.ClearEmitterParticles(ref world.Particles, h);
            Assert.True(ParticleSystem.SetEmitterEnabled(ref world.Particles, h, true), "Emitter enabled");

            for (int f = 0; f < 15; f++)
            {
                ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            }

            Assert.True(!ParticleSystem.IsEmitterFinished(in world.Particles, h), "Mid-duration (0.25s / 0.5s) emitter is still active");
            Assert.True(ParticleSystem.GetEmitterActiveParticleCount(in world.Particles, h) >= 4, "Enabled emitter emits particles during its duration");

            for (int f = 0; f < 20; f++)
            {
                ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            }

            Assert.True(ParticleSystem.IsEmitterFinished(in world.Particles, h), "Emitter finishes after completing its full 0.5s Duration");
            ParticleSystem.DestroyEmitter(ref world.Particles, h);
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after disabled finite emitter test");
    }

    private static void TestUnsortedCurvesSingleKeyBurstsNegativeAndNaNSafety()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 256 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 64, 1024);

        try
        {
            // 1. Unsorted SetStop / SetKey passed directly to CreateEmitter, PopulateEmitterFields, and JSON serialization
            ColorGradient8 unsortedGrad = default;
            unsortedGrad.SetStop(0, 1.0f, new Vec4(0f, 0f, 1f, 0f));
            unsortedGrad.SetStop(1, 0.0f, new Vec4(1f, 0f, 0f, 1f));
            unsortedGrad.SetStop(2, 0.5f, new Vec4(0f, 2f, 0f, 0.5f));

            FloatCurve8 unsortedSize = default;
            unsortedSize.InterpMode = FloatCurveInterpMode.Linear;
            unsortedSize.SetKey(0, 1.0f, 0.2f);
            unsortedSize.SetKey(1, 0.0f, 1.0f);
            unsortedSize.SetKey(2, 0.5f, 3.0f);

            FloatCurve8 unsortedSpeed = default;
            unsortedSpeed.InterpMode = FloatCurveInterpMode.Linear;
            unsortedSpeed.SetKey(0, 1.0f, 0.0f);
            unsortedSpeed.SetKey(1, 0.0f, 2.0f);

            ParticleEmitterData cfg = ParticleSystem.DefaultEmitter(Vec3.Zero);
            cfg.UseColorGradient = 1;
            cfg.ColorGradient = unsortedGrad;
            cfg.UseSizeCurve = 1;
            cfg.SizeCurve = unsortedSize;
            cfg.UseSpeedCurve = 1;
            cfg.SpeedCurve = unsortedSpeed;
            cfg.EmitRate = 0f;
            cfg.LifetimeMin = 1f;
            cfg.LifetimeMax = 1f;

            EmitterHandle hUnsorted = ParticleSystem.CreateEmitter(ref world.Particles, in cfg);
            ParticleEmitterData* emUnsorted = ParticleSystem.TryGetEmitter(in world.Particles, hUnsorted);
            Assert.True(emUnsorted != null, "Emitter with unsorted SetStop/SetKey created");
            Assert.Near(0f, emUnsorted->ColorGradient.GetStop(0).Time, 1e-5f, "CreateEmitter sorted ColorGradient stop 0");
            Assert.Near(0.5f, emUnsorted->ColorGradient.GetStop(1).Time, 1e-5f, "CreateEmitter sorted ColorGradient stop 1");
            Assert.Near(1f, emUnsorted->ColorGradient.GetStop(2).Time, 1e-5f, "CreateEmitter sorted ColorGradient stop 2");
            AssertVec4Near(new Vec4(0f, 2f, 0f, 0.5f), emUnsorted->ColorGradient.Evaluate(0.5f), 1e-4f, "Sorted ColorGradient evaluates mid stop");
            Assert.Near(3.0f, emUnsorted->SizeCurve.Evaluate(0.5f), 1e-4f, "CreateEmitter sorted SizeCurve evaluates mid key");
            Assert.Near(1.0f, emUnsorted->SpeedCurve.Evaluate(0.5f), 1e-4f, "CreateEmitter sorted SpeedCurve evaluates mid key");
            ParticleSystem.DestroyEmitter(ref world.Particles, hUnsorted);

            // VfxPresetData with unsorted curves -> SpawnEmitter & SerializeToUtf8 both sort cleanly
            VfxPresetData preset = VfxPresetData.Default;
            preset.UseColorGradient = 1;
            preset.ColorGradient = unsortedGrad;
            preset.UseSizeCurve = 1;
            preset.SizeCurve = unsortedSize;
            preset.UseSpeedCurve = 1;
            preset.SpeedCurve = unsortedSpeed;

            EmitterHandle hPreset = VfxDataSystem.SpawnEmitter(ref world, in preset, Vec3.Zero);
            ParticleEmitterData* emPreset = ParticleSystem.TryGetEmitter(in world.Particles, hPreset);
            Assert.True(emPreset != null, "SpawnEmitter with unsorted curves succeeded");
            Assert.Near(3.0f, emPreset->SizeCurve.Evaluate(0.5f), 1e-4f, "PopulateEmitterFields sorted SizeCurve");
            AssertVec4Near(new Vec4(0f, 2f, 0f, 0.5f), emPreset->ColorGradient.Evaluate(0.5f), 1e-4f, "PopulateEmitterFields sorted ColorGradient");
            ParticleSystem.DestroyEmitter(ref world.Particles, hPreset);

            byte[] serializedUnsorted = VfxDataSystem.SerializeToUtf8(in preset, indented: false);
            string jsonText = Encoding.UTF8.GetString(serializedUnsorted);
            int gradIdx = jsonText.IndexOf("\"colorGradient\"", StringComparison.Ordinal);
            Assert.True(gradIdx >= 0, "Serialized JSON contains colorGradient");
            int t0Pos = jsonText.IndexOf("\"time\":0,", gradIdx, StringComparison.Ordinal);
            int t05Pos = jsonText.IndexOf("\"time\":0.5,", gradIdx, StringComparison.Ordinal);
            int t1Pos = jsonText.IndexOf("\"time\":1,", gradIdx, StringComparison.Ordinal);
            Assert.True(t0Pos > gradIdx && t05Pos > t0Pos && t1Pos > t05Pos, "WriteColorGradient writes stops sorted by time");

            int sizeIdx = jsonText.IndexOf("\"sizeCurve\"", StringComparison.Ordinal);
            Assert.True(sizeIdx >= 0, "Serialized JSON contains sizeCurve");
            int st0Pos = jsonText.IndexOf("\"time\":0,", sizeIdx, StringComparison.Ordinal);
            int st05Pos = jsonText.IndexOf("\"time\":0.5,", sizeIdx, StringComparison.Ordinal);
            int st1Pos = jsonText.IndexOf("\"time\":1,", sizeIdx, StringComparison.Ordinal);
            Assert.True(st0Pos > sizeIdx && st05Pos > st0Pos && st1Pos > st05Pos, "WriteFloatCurve writes keys sorted by time");

            // 2. Count == 1 gradient and curve evaluate cleanly across [0, 1]
            ColorGradient8 singleGrad = default;
            singleGrad.SetStop(0, 0.4f, new Vec4(1.5f, 0.5f, 0.25f, 0.8f));
            Assert.Equal(1, singleGrad.Count, "Single-stop gradient count == 1");
            AssertVec4Near(new Vec4(1.5f, 0.5f, 0.25f, 0.8f), singleGrad.Evaluate(0f), 1e-5f, "Single-stop gradient at t=0");
            AssertVec4Near(new Vec4(1.5f, 0.5f, 0.25f, 0.8f), singleGrad.Evaluate(0.5f), 1e-5f, "Single-stop gradient at t=0.5");
            AssertVec4Near(new Vec4(1.5f, 0.5f, 0.25f, 0.8f), singleGrad.Evaluate(1f), 1e-5f, "Single-stop gradient at t=1");

            FloatCurve8 singleCurve = default;
            singleCurve.InterpMode = FloatCurveInterpMode.Smooth;
            singleCurve.SetKey(0, 0.7f, 2.5f);
            Assert.Equal(1, singleCurve.Count, "Single-key curve count == 1");
            Assert.Near(2.5f, singleCurve.Evaluate(0f), 1e-5f, "Single-key curve at t=0");
            Assert.Near(2.5f, singleCurve.Evaluate(0.5f), 1e-5f, "Single-key curve at t=0.5");
            Assert.Near(2.5f, singleCurve.Evaluate(1f), 1e-5f, "Single-key curve at t=1");

            // 3. Burst with Cycles == 0 && Interval == 0 fires once (not infinite/1024) + negative Duration/RateOverDistance safety
            ParticleEmitterData edgeCfg = ParticleSystem.DefaultEmitter(Vec3.Zero);
            edgeCfg.EmitRate = 0f;
            edgeCfg.Duration = -5.0f;
            edgeCfg.RateOverDistance = -10.0f;
            edgeCfg.Looping = 0;
            edgeCfg.LifetimeMin = 5f;
            edgeCfg.LifetimeMax = 5f;
            edgeCfg.BurstCount = 1;
            edgeCfg.Bursts[0] = new ParticleBurstEvent
            {
                Time = 0.0f,
                Count = 3,
                Cycles = 0,
                Interval = 0.0f,
                Probability = 1.0f,
            };

            EmitterHandle hEdge = ParticleSystem.CreateEmitter(ref world.Particles, in edgeCfg);
            ParticleSystem.SetEmitterPosition(ref world.Particles, hEdge, new Vec3(50f, 0f, 0f));
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 0.1f);
            Assert.Equal(3, ParticleSystem.GetEmitterActiveParticleCount(in world.Particles, hEdge), "Cycles==0 && Interval==0 fires once (3 particles) and negative RateOverDistance emits 0");
            Assert.True(!ParticleSystem.IsEmitterFinished(in world.Particles, hEdge), "Negative Duration treated as infinite (not finished)");
            ParticleSystem.DestroyEmitter(ref world.Particles, hEdge);

            // 4. NaN Lifetime / StartRotation safety (no immortal NaN-lifetime or NaN-rotation particles)
            ParticleEmitterData nanCfg = ParticleSystem.DefaultEmitter(Vec3.Zero);
            nanCfg.EmitRate = 0f;
            nanCfg.AngularVelMin = 0f;
            nanCfg.AngularVelMax = 0f;
            nanCfg.LifetimeMin = float.NaN;
            nanCfg.LifetimeMax = float.NaN;
            nanCfg.StartRotationMin = float.NaN;
            nanCfg.StartRotationMax = float.NaN;
            nanCfg.PendingBurst = 4;

            EmitterHandle hNan = ParticleSystem.CreateEmitter(ref world.Particles, in nanCfg);
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 0.005f);
            Assert.Equal(4, ParticleSystem.GetEmitterActiveParticleCount(in world.Particles, hNan), "4 particles spawned with NaN lifetime/rotation bounds");
            for (int i = 0; i < world.Particles.ParticleCount; i++)
            {
                Assert.True(float.IsFinite(world.Particles.Lifetime[i]) && world.Particles.Lifetime[i] >= 0.02f, "NaN lifetime clamped to finite 0.02s minimum");
                Assert.True(float.IsFinite(world.Particles.Rotation[i]), "NaN StartRotation clamped to finite 0");
                Assert.Near(0f, world.Particles.Rotation[i], 1e-6f, "NaN StartRotation defaults to 0");
            }

            // Advance past 0.02s to prove particles expire cleanly (not immortal)
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 0.05f);
            Assert.Equal(0, ParticleSystem.GetEmitterActiveParticleCount(in world.Particles, hNan), "Clamped NaN-lifetime particles expire cleanly");
            ParticleSystem.DestroyEmitter(ref world.Particles, hNan);
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after unsorted/edge/NaN safety test");
    }

    private static void TestSingleLayerDisabledCompoundRoundTrip()
    {
        NativeMemoryTracker.ResetStatsForTest();

        VfxPresetData basePreset = VfxPresetData.Default;
        basePreset.Name = FixedString64.From("disabled_single_layer");
        basePreset.Enabled = 1;

        VfxCompoundData compound = VfxCompoundData.FromSinglePreset(in basePreset);
        Assert.Equal(0, (int)compound.IsCompound, "FromSinglePreset starts non-compound");
        Assert.Equal(1, compound.LayerCount, "FromSinglePreset has 1 layer");

        // Disable the layer wrapper while leaving Preset.Enabled == 1
        VfxLayerData layer0 = compound.GetLayer(0);
        layer0.Enabled = 0;
        layer0.Preset.Enabled = 1;
        compound.SetLayer(0, in layer0);

        byte[] utf8 = VfxDataSystem.SerializeCompoundToUtf8(in compound, indented: false);
        Assert.True(VfxDataSystem.TryLoadCompoundFromBytes(utf8, out VfxCompoundData reloaded, out string err), $"Single-layer disabled compound reloads cleanly: {err}");
        Assert.Equal(1, reloaded.LayerCount, "Reloaded single-layer compound has 1 layer");
        Assert.Equal(0, (int)reloaded.Layers[0].Enabled, "Layers[0].Enabled == 0 preserved across round-trip");
        Assert.Equal(0, (int)reloaded.Layers[0].Preset.Enabled, "Layers[0].Preset.Enabled == 0 synced across round-trip");
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after single-layer disabled compound round-trip");
    }

    private static void TestCrossLayoutShaderResolutionPreference()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 256 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 64, 128);

        try
        {
            GpuShaderSlot* slots = alloc.Persistent.Alloc<GpuShaderSlot>(4, 64);
            uint* gens = alloc.Persistent.Alloc<uint>(4, 64);
            for (int i = 0; i < 4; i++)
            {
                slots[i] = default;
                gens[i] = 1u;
            }

            StringId sharedName = StringId.Hash("shared_fx_shader");
            ShaderHandle postFxHandle = ShaderHandle.Create(0u, 1u);
            ShaderHandle quadHandle = ShaderHandle.Create(1u, 1u);
            ShaderHandle fallbackOnlyHandle = ShaderHandle.Create(2u, 1u);

            // Place FullscreenPostFx FIRST at slot 0 and InstancedQuad SECOND at slot 1
            slots[0] = new GpuShaderSlot
            {
                Handle = postFxHandle,
                Name = sharedName,
                Layout = ShaderVertexLayout.FullscreenPostFx,
                Alive = 1,
            };
            slots[1] = new GpuShaderSlot
            {
                Handle = quadHandle,
                Name = sharedName,
                Layout = ShaderVertexLayout.InstancedQuad,
                Alive = 1,
            };
            slots[2] = new GpuShaderSlot
            {
                Handle = fallbackOnlyHandle,
                Name = StringId.Hash("legacy_default_layout_shader"),
                Layout = ShaderVertexLayout.Mesh3D,
                Alive = 1,
            };

            GpuContext mockGpu = default;
            mockGpu.Initialized = 1;
            mockGpu.MaxShaders = 4;
            mockGpu.Shaders = slots;
            mockGpu.ShaderGens = gens;

            VfxPresetData vfxPreset = VfxPresetData.Default;
            vfxPreset.CustomShaderName = FixedString256.From("shared_fx_shader");
            EmitterHandle emH = VfxDataSystem.SpawnEmitter(ref world, in vfxPreset, Vec3.Zero, gpu: &mockGpu);
            ParticleEmitterData* em = ParticleSystem.TryGetEmitter(in world.Particles, emH);
            Assert.True(em != null, "VfxDataSystem.SpawnEmitter succeeded with mock GpuContext");
            Assert.Equal(quadHandle.Raw, em->CustomShader.Raw, "VfxDataSystem.SpawnEmitter resolves InstancedQuad slot despite FullscreenPostFx appearing first");
            ParticleSystem.DestroyEmitter(ref world.Particles, emH);

            LookPresetData lookPreset = LookPresetData.Default;
            lookPreset.CustomPostFxShaderName = FixedString256.From("shared_fx_shader");
            LookDataSystem.ApplyTo(in lookPreset, &mockGpu, out _, out PostFxSettings pfx);
            Assert.Equal(postFxHandle.Raw, pfx.CustomShader.Raw, "LookDataSystem.ApplyTo resolves FullscreenPostFx slot");

            // Swap slot order (InstancedQuad first, FullscreenPostFx second) and verify LookDataSystem still prefers FullscreenPostFx
            slots[0].Handle = quadHandle;
            slots[0].Layout = ShaderVertexLayout.InstancedQuad;
            slots[1].Handle = postFxHandle;
            slots[1].Layout = ShaderVertexLayout.FullscreenPostFx;

            LookDataSystem.ApplyTo(in lookPreset, &mockGpu, out _, out PostFxSettings pfxSwapped);
            Assert.Equal(postFxHandle.Raw, pfxSwapped.CustomShader.Raw, "LookDataSystem.ApplyTo resolves FullscreenPostFx slot even when InstancedQuad appears first");

            // Legacy compatibility fallback when no layout-matched slot exists
            FixedString256 legacyName = FixedString256.From("legacy_default_layout_shader");
            ShaderHandle fallbackResolved = AuthoringJsonHelper.ResolveShaderByName(&mockGpu, in legacyName, ShaderVertexLayout.InstancedQuad);
            Assert.Equal(fallbackOnlyHandle.Raw, fallbackResolved.Raw, "ResolveShaderByName falls back to matching Name when no preferred layout exists");
        }
        finally
        {
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after cross-layout shader resolution test");
    }

    private static void RawEventCounterCallback(in SDL.Event ev, void* userData)
    {
        _ = ev;
        if (userData != null)
        {
            (*(int*)userData)++;
        }
    }

    private static void TestSdlPlatformSecondaryWindowInputFiltering()
    {
        NativeMemoryTracker.ResetStatsForTest();

        PlatformWindow win = new PlatformWindow
        {
            LogicalWidth = 1280,
            LogicalHeight = 720,
            PixelWidth = 1280,
            PixelHeight = 720,
            Width = 1280,
            Height = 720,
        };
        InputState input = default;
        input.BeginFrame();

        const uint MainWinId = 10u;
        const uint SecondaryWinId = 99u;
        int rawCount = 0;

        byte* secondaryUtf8 = stackalloc byte[2];
        secondaryUtf8[0] = (byte)'a';
        secondaryUtf8[1] = 0;

        byte* mainUtf8 = stackalloc byte[2];
        mainUtf8[0] = (byte)'z';
        mainUtf8[1] = 0;

        // 1. Secondary-window events must be forwarded to onRawEvent without mutating main InputState
        SDL.Event secKeyDown = default;
        secKeyDown.Type = (uint)SDL.EventType.KeyDown;
        secKeyDown.Key.WindowID = SecondaryWinId;
        secKeyDown.Key.Scancode = (SDL.Scancode)KeyCode.W;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in secKeyDown, MainWinId, &RawEventCounterCallback, &rawCount);

        SDL.Event secText = default;
        secText.Type = (uint)SDL.EventType.TextInput;
        secText.Text.WindowID = SecondaryWinId;
        secText.Text.Text = (nint)secondaryUtf8;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in secText, MainWinId, &RawEventCounterCallback, &rawCount);

        SDL.Event secMotion = default;
        secMotion.Type = (uint)SDL.EventType.MouseMotion;
        secMotion.Motion.WindowID = SecondaryWinId;
        secMotion.Motion.X = 250f;
        secMotion.Motion.Y = 180f;
        secMotion.Motion.XRel = 12f;
        secMotion.Motion.YRel = -4f;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in secMotion, MainWinId, &RawEventCounterCallback, &rawCount);

        SDL.Event secBtnDown = default;
        secBtnDown.Type = (uint)SDL.EventType.MouseButtonDown;
        secBtnDown.Button.WindowID = SecondaryWinId;
        secBtnDown.Button.Button = 1;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in secBtnDown, MainWinId, &RawEventCounterCallback, &rawCount);

        SDL.Event secWheel = default;
        secWheel.Type = (uint)SDL.EventType.MouseWheel;
        secWheel.Wheel.WindowID = SecondaryWinId;
        secWheel.Wheel.Y = 3.0f;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in secWheel, MainWinId, &RawEventCounterCallback, &rawCount);

        Assert.Equal(5, rawCount, "All 5 secondary-window events forwarded to onRawEvent");
        Assert.True(!input.IsKeyDown(KeyCode.W), "Secondary KeyDown did not mutate main InputState");
        Assert.True(!input.HasTextInput, "Secondary TextInput did not mutate main InputState");
        Assert.Near(0f, input.MouseX, 1e-5f, "Secondary MouseMotion did not mutate MouseX");
        Assert.Near(0f, input.MouseY, 1e-5f, "Secondary MouseMotion did not mutate MouseY");
        Assert.Near(0f, input.MouseDeltaX, 1e-5f, "Secondary MouseMotion did not mutate MouseDeltaX");
        Assert.Near(0f, input.MouseDeltaY, 1e-5f, "Secondary MouseMotion did not mutate MouseDeltaY");
        Assert.Equal(0u, input.MouseButtonsDown, "Secondary MouseButtonDown did not mutate MouseButtonsDown");
        Assert.Near(0f, input.MouseWheelY, 1e-5f, "Secondary MouseWheel did not mutate MouseWheelY");

        // 2. Main-window events mutate main InputState normally and are forwarded to onRawEvent
        SDL.Event mainKeyDown = default;
        mainKeyDown.Type = (uint)SDL.EventType.KeyDown;
        mainKeyDown.Key.WindowID = MainWinId;
        mainKeyDown.Key.Scancode = (SDL.Scancode)KeyCode.W;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in mainKeyDown, MainWinId, &RawEventCounterCallback, &rawCount);

        SDL.Event mainText = default;
        mainText.Type = (uint)SDL.EventType.TextInput;
        mainText.Text.WindowID = MainWinId;
        mainText.Text.Text = (nint)mainUtf8;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in mainText, MainWinId, &RawEventCounterCallback, &rawCount);

        SDL.Event mainMotion = default;
        mainMotion.Type = (uint)SDL.EventType.MouseMotion;
        mainMotion.Motion.WindowID = MainWinId;
        mainMotion.Motion.X = 100f;
        mainMotion.Motion.Y = 200f;
        mainMotion.Motion.XRel = 5f;
        mainMotion.Motion.YRel = -3f;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in mainMotion, MainWinId, &RawEventCounterCallback, &rawCount);

        SDL.Event mainBtnDown = default;
        mainBtnDown.Type = (uint)SDL.EventType.MouseButtonDown;
        mainBtnDown.Button.WindowID = MainWinId;
        mainBtnDown.Button.Button = 1;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in mainBtnDown, MainWinId, &RawEventCounterCallback, &rawCount);

        SDL.Event mainWheel = default;
        mainWheel.Type = (uint)SDL.EventType.MouseWheel;
        mainWheel.Wheel.WindowID = MainWinId;
        mainWheel.Wheel.Y = 2.0f;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in mainWheel, MainWinId, &RawEventCounterCallback, &rawCount);

        Assert.Equal(10, rawCount, "All 5 main-window events also forwarded to onRawEvent");
        Assert.True(input.IsKeyDown(KeyCode.W), "Main KeyDown updated InputState");
        Assert.True(input.HasTextInput, "Main TextInput updated InputState");
        Assert.Near(100f, input.MouseX, 1e-5f, "Main MouseMotion updated MouseX");
        Assert.Near(200f, input.MouseY, 1e-5f, "Main MouseMotion updated MouseY");
        Assert.Near(5f, input.MouseDeltaX, 1e-5f, "Main MouseMotion updated MouseDeltaX");
        Assert.Near(-3f, input.MouseDeltaY, 1e-5f, "Main MouseMotion updated MouseDeltaY");
        Assert.Equal(1u, input.MouseButtonsDown, "Main MouseButtonDown updated MouseButtonsDown");
        Assert.Near(2.0f, input.MouseWheelY, 1e-5f, "Main MouseWheel updated MouseWheelY");

        // Secondary KeyUp / MouseButtonUp must not clear keys/buttons held on the main window
        SDL.Event secKeyUp = default;
        secKeyUp.Type = (uint)SDL.EventType.KeyUp;
        secKeyUp.Key.WindowID = SecondaryWinId;
        secKeyUp.Key.Scancode = (SDL.Scancode)KeyCode.W;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in secKeyUp, MainWinId, &RawEventCounterCallback, &rawCount);

        SDL.Event secBtnUp = default;
        secBtnUp.Type = (uint)SDL.EventType.MouseButtonUp;
        secBtnUp.Button.WindowID = SecondaryWinId;
        secBtnUp.Button.Button = 1;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in secBtnUp, MainWinId, &RawEventCounterCallback, &rawCount);

        Assert.True(input.IsKeyDown(KeyCode.W), "Secondary KeyUp did not release main-window key");
        Assert.Equal(1u, input.MouseButtonsDown, "Secondary MouseButtonUp did not release main-window button");

        // 3. WindowID == 0 synthetic events remain accepted
        SDL.Event syntheticKey = default;
        syntheticKey.Type = (uint)SDL.EventType.KeyDown;
        syntheticKey.Key.WindowID = 0u;
        syntheticKey.Key.Scancode = (SDL.Scancode)KeyCode.Space;
        PlatformSystem.ProcessPolledEvent(ref win, ref input, in syntheticKey, MainWinId, null, null);
        Assert.True(input.IsKeyDown(KeyCode.Space), "WindowID==0 KeyDown remains accepted");

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after SDL platform secondary-window filtering test");
    }

    private static void TestImGuiSdl3InputMultiViewportTeardownAndGuards()
    {
        NativeMemoryTracker.ResetStatsForTest();
        ImGuiContextPtr prevCtx = ImGui.GetCurrentContext();
        ImGuiContextPtr ctx = ImGui.CreateContext();

        try
        {
            ImGui.SetCurrentContext(ctx);
            ImGuiSdl3Input.Initialize(nint.Zero, enableMultiViewport: false);

            // Activate multi-viewport platform backend state in headless mode with nint.Zero window handle
            // (safe against SDL native derefs while exercising real ViewportPlatformData native allocation)
            Type inputType = typeof(ImGuiSdl3Input);
            FieldInfo? mainWinIdField = inputType.GetField("s_mainWindowId", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo? pendingLeaveField = inputType.GetField("s_mousePendingLeaveFrame", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo? enableMvMethod = inputType.GetMethod("EnableMultiViewportPlatformBackend", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.True(mainWinIdField != null && pendingLeaveField != null && enableMvMethod != null, "Located ImGuiSdl3Input multi-viewport internals for headless verification");

            mainWinIdField!.SetValue(null, 42u);
            enableMvMethod!.Invoke(null, new object[] { ImGui.GetIO(), ImGui.GetPlatformIO(), nint.Zero });

            ImGuiViewportPtr mainVp = ImGui.GetMainViewport();
            Assert.True(ImGuiSdl3Input.IsMultiViewportEnabled, "Multi-viewport enabled for headless test");
            Assert.True(mainVp.PlatformUserData != null, "Main viewport PlatformUserData allocated");
            Assert.True(NativeMemoryTracker.LiveBytes > 0L, "NativeMemoryTracker tracks allocated main ViewportPlatformData");

            // Populate synthetic non-null PlatformHandle/PlatformHandleRaw to verify Shutdown clears all three
            mainVp.PlatformHandle = (void*)0x1;
            mainVp.PlatformHandleRaw = (void*)0x2;

            // I1: Unmapped non-main WindowCloseRequested must NOT trigger MainWindowCloseRequested
            ImGuiSdl3Input.ResetFrameCloseFlags();
            SDL.Event unknownCloseEv = default;
            unknownCloseEv.Type = (uint)SDL.EventType.WindowCloseRequested;
            unknownCloseEv.Window.WindowID = 999u;
            ImGuiSdl3Input.OnRawSdlEvent(in unknownCloseEv, null);
            Assert.True(!ImGuiSdl3Input.MainWindowCloseRequested, "Unknown non-main WindowCloseRequested does not quit main editor");
            Assert.True(!ImGuiSdl3Input.SecondaryWindowCloseRequested, "Unknown non-main WindowCloseRequested does not set SecondaryWindowCloseRequested");

            // Main window WindowCloseRequested still sets MainWindowCloseRequested
            SDL.Event mainCloseEv = default;
            mainCloseEv.Type = (uint)SDL.EventType.WindowCloseRequested;
            mainCloseEv.Window.WindowID = 42u;
            ImGuiSdl3Input.OnRawSdlEvent(in mainCloseEv, null);
            Assert.True(ImGuiSdl3Input.MainWindowCloseRequested, "Main window WindowCloseRequested sets MainWindowCloseRequested");

            // N1: Delayed WindowMouseLeave from Window A after entering Window B must not arm s_mousePendingLeaveFrame
            SDL.Event enterA = default;
            enterA.Type = (uint)SDL.EventType.WindowMouseEnter;
            enterA.Window.WindowID = 42u;
            ImGuiSdl3Input.OnRawSdlEvent(in enterA, null);

            SDL.Event enterB = default;
            enterB.Type = (uint)SDL.EventType.WindowMouseEnter;
            enterB.Window.WindowID = 77u;
            ImGuiSdl3Input.OnRawSdlEvent(in enterB, null);

            SDL.Event staleLeaveA = default;
            staleLeaveA.Type = (uint)SDL.EventType.WindowMouseLeave;
            staleLeaveA.Window.WindowID = 42u;
            ImGuiSdl3Input.OnRawSdlEvent(in staleLeaveA, null);
            Assert.Equal(0, (int)pendingLeaveField!.GetValue(null)!, "Stale WindowMouseLeave from Window A ignored after entering Window B");

            SDL.Event leaveB = default;
            leaveB.Type = (uint)SDL.EventType.WindowMouseLeave;
            leaveB.Window.WindowID = 77u;
            ImGuiSdl3Input.OnRawSdlEvent(in leaveB, null);
            Assert.Equal(2, (int)pendingLeaveField.GetValue(null)!, "Matching WindowMouseLeave from Window B arms pending leave countdown");

            // B3: Shutdown BEFORE DestroyContext must clear mainViewport pointers and leave 0 native leaks
            ImGuiSdl3Input.Shutdown();
            Assert.True(!ImGuiSdl3Input.IsMultiViewportEnabled, "Shutdown disables multi-viewport");
            Assert.True(mainVp.PlatformUserData == null, "Shutdown clears mainViewport.PlatformUserData before DestroyContext");
            Assert.True(mainVp.PlatformHandle == null, "Shutdown clears mainViewport.PlatformHandle before DestroyContext");
            Assert.True(mainVp.PlatformHandleRaw == null, "Shutdown clears mainViewport.PlatformHandleRaw before DestroyContext");
            Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Shutdown leaves NativeMemoryTracker.LiveBytes == 0");

            // B3 re-init check: re-initializing over active multi-viewport also clears pointers and frees without leaking
            ImGuiSdl3Input.Initialize(nint.Zero, enableMultiViewport: false);
            mainWinIdField.SetValue(null, 42u);
            enableMvMethod.Invoke(null, new object[] { ImGui.GetIO(), ImGui.GetPlatformIO(), nint.Zero });
            Assert.True(ImGui.GetMainViewport().PlatformUserData != null, "Re-enabled multi-viewport allocated PlatformUserData");

            ImGuiSdl3Input.Initialize(nint.Zero, enableMultiViewport: false);
            Assert.True(ImGui.GetMainViewport().PlatformUserData == null, "Re-Initialize clears previous mainViewport.PlatformUserData");
            Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Re-Initialize leaves 0 native leaks");

            ImGuiSdl3Input.Shutdown();
        }
        finally
        {
            ImGuiSdl3Input.Shutdown();
            ImGui.SetCurrentContext(ctx);
            ImGui.DestroyContext(ctx);
            ImGui.SetCurrentContext(prevCtx);
            EditorTheme.ResetFontRefs();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after ImGuiSdl3Input multi-viewport teardown test");
    }

    private static void TestGpuFullscreenPostFxValidation()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 64, 32);

        PlatformWindow window = PlatformSystem.InitWindow("BringEngine FullscreenPostFx Validation Test", 160, 120, hidden: true);
        GpuContext* gpu = alloc.Persistent.Alloc<GpuContext>(1, 64);
        GpuSystem.Init(gpu, window.Window, ref alloc.Persistent, ref world.Assets, debugMode: true);

        static int CountAliveShaderSlots(in GpuContext ctx)
        {
            int alive = 0;
            for (int i = 0; i < ctx.MaxShaders; i++)
            {
                if (ctx.Shaders[i].Alive != 0)
                {
                    alive++;
                }
            }

            return alive;
        }

        try
        {
            int slotsBefore = CountAliveShaderSlots(in *gpu);

            // 1. Particle-layout HLSL (declaring VS StructuredBuffer & VS cbuffer) must be rejected for FullscreenPostFx
            const string ParticleLayoutHlsl = """
                #pragma pack_matrix(column_major)

                struct ParticleInst
                {
                    float4 PosSize;
                };

                StructuredBuffer<ParticleInst> Instances : register(t0, space0);

                cbuffer CameraUbo : register(b0, space1)
                {
                    float4x4 ViewProj;
                };

                struct PSInput
                {
                    float4 ClipPos : SV_Position;
                    float2 Uv      : TEXCOORD0;
                };

                PSInput VSMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
                {
                    ParticleInst inst = Instances[instanceId];
                    PSInput o;
                    o.ClipPos = mul(ViewProj, float4(inst.PosSize.xyz, 1.0));
                    o.Uv = float2((vertexId << 1) & 2u, vertexId & 2u);
                    return o;
                }

                float4 PSMain(PSInput input) : SV_Target0
                {
                    return float4(input.Uv, 0.0, 1.0);
                }
                """;

            bool threwParticleLayout = false;
            try
            {
                _ = ShaderSystem.CompileFromSource(
                    ref *gpu,
                    ParticleLayoutHlsl,
                    "bad_particle_as_postfx",
                    ShaderVertexLayout.FullscreenPostFx,
                    SDL.GPUCullMode.None);
            }
            catch (InvalidOperationException ex)
            {
                threwParticleLayout = ex.Message.Contains("FullscreenPostFx", StringComparison.Ordinal);
            }

            Assert.True(threwParticleLayout, "Particle-layout HLSL with VS storage/uniform buffers rejected for FullscreenPostFx");
            Assert.Equal(slotsBefore, CountAliveShaderSlots(in *gpu), "Zero GPU shader slots leaked after rejected particle-layout Post-FX compile");

            // 2. 3-sampler Post-FX fragment shader must be rejected (max 2 fragment samplers)
            const string ThreeSamplerPostFxHlsl = """
                struct PSInput
                {
                    float4 ClipPos : SV_Position;
                    float2 Uv      : TEXCOORD0;
                };

                PSInput VSMain(uint vertexId : SV_VertexID)
                {
                    float2 uv = float2((vertexId << 1) & 2u, vertexId & 2u);
                    PSInput o;
                    o.Uv = uv;
                    o.ClipPos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
                    return o;
                }

                SamplerState Samp0 : register(s0, space2);
                Texture2D Tex0     : register(t0, space2);
                SamplerState Samp1 : register(s1, space2);
                Texture2D Tex1     : register(t1, space2);
                SamplerState Samp2 : register(s2, space2);
                Texture2D Tex2     : register(t2, space2);

                float4 PSMain(PSInput input) : SV_Target0
                {
                    return Tex0.Sample(Samp0, input.Uv) + Tex1.Sample(Samp1, input.Uv) + Tex2.Sample(Samp2, input.Uv);
                }
                """;

            bool threwThreeSamplers = false;
            try
            {
                _ = ShaderSystem.CompileFromSource(
                    ref *gpu,
                    ThreeSamplerPostFxHlsl,
                    "bad_3sampler_postfx",
                    ShaderVertexLayout.FullscreenPostFx,
                    SDL.GPUCullMode.None);
            }
            catch (InvalidOperationException ex)
            {
                threwThreeSamplers = ex.Message.Contains("FullscreenPostFx", StringComparison.Ordinal);
            }

            Assert.True(threwThreeSamplers, "3-sampler Post-FX HLSL rejected for FullscreenPostFx");
            Assert.Equal(slotsBefore, CountAliveShaderSlots(in *gpu), "Zero GPU shader slots leaked after rejected 3-sampler Post-FX compile");

            // 3. Valid 2-sampler + 1-cbuffer FullscreenPostFx shader compiles and releases cleanly
            const string ValidPostFxHlsl = """
                struct PSInput
                {
                    float4 ClipPos : SV_Position;
                    float2 Uv      : TEXCOORD0;
                };

                PSInput VSMain(uint vertexId : SV_VertexID)
                {
                    float2 uv = float2((vertexId << 1) & 2u, vertexId & 2u);
                    PSInput o;
                    o.Uv = uv;
                    o.ClipPos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
                    return o;
                }

                SamplerState Samp0 : register(s0, space2);
                Texture2D Tex0     : register(t0, space2);
                SamplerState Samp1 : register(s1, space2);
                Texture2D Tex1     : register(t1, space2);

                cbuffer PostFxUniforms : register(b0, space3)
                {
                    float4 ExposureGammaBloom;
                };

                float4 PSMain(PSInput input) : SV_Target0
                {
                    return (Tex0.Sample(Samp0, input.Uv) + Tex1.Sample(Samp1, input.Uv)) * ExposureGammaBloom.x;
                }
                """;

            ShaderHandle validHandle = ShaderSystem.CompileFromSource(
                ref *gpu,
                ValidPostFxHlsl,
                "valid_2sampler_postfx",
                ShaderVertexLayout.FullscreenPostFx,
                SDL.GPUCullMode.None);
            Assert.True(validHandle.IsValid, "Valid 2-sampler FullscreenPostFx shader compiles cleanly");
            Assert.Equal(slotsBefore + 1, CountAliveShaderSlots(in *gpu), "Valid Post-FX shader occupies 1 slot");
            Assert.True(ShaderSystem.ReleaseShader(ref *gpu, validHandle), "Valid Post-FX shader releases cleanly");
            Assert.Equal(slotsBefore, CountAliveShaderSlots(in *gpu), "Releasing valid Post-FX shader returns slot count to baseline");
        }
        finally
        {
            GpuSystem.Dispose(ref *gpu, ref world.Assets);
            PlatformSystem.Shutdown(ref window);
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after GPU FullscreenPostFx validation test");
    }
}

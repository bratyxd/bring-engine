using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Networking;
using BringEngine.Rendering;
using BringEngine.Rendering.Profiling;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Deterministic;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.Tween;
using BringEngine.Simulation.World;

namespace BringEngine.Tests;

public static unsafe class DeterministicNetTests
{
    public static void RunAll()
    {
        Console.WriteLine("=== Deterministic Ticks, Math, Snapshots, Prediction & Big-World Sync ===");
        Assert.Run("Fix64_And_BigWorldCoords_MathSerializationAndZeroGcLog", &TestFix64AndBigWorldCoords);
        Assert.Run("SimClock_64HzParityDriftConvergenceHardSnapAndWraparound", &TestSimClock);
        Assert.Run("TickInputLatch_EdgesDeltasUtf8FocusGamepadsAndZeroGc", &TestTickInputLatch);
        Assert.Run("SimSnapshot_SlabRingLz4CorruptionAndSyncTest", &TestSimSnapshotAndSyncTest);
        Assert.Run("SimPrediction_FastPathReconcileWraparoundAndBounds", &TestSimPredictionBuffer);
        Assert.Run("NetWorldSync_SpatialGridChunkStreamInputWireAndDeltaReplication", &TestNetWorldSyncComponents);
        Assert.Run("BigWorld_EndToEnd_ClientServer_LoopbackDriftMidJoinZeroGcZeroLeak", &TestEndToEndBigWorldClientServer);
        Assert.Run("FloatingOrigin_TrackerAndEngineWorldShift_PreservesUiParticlesRigsTweensLightingAndZeroGc", &TestFloatingOriginAndEngineWorldShift);
    }

    // =========================================================================
    // 1. Fix64, LengthSq64/DistanceSq64, WorldChunkCoord, WorldPosition & Log
    // =========================================================================

    private static void TestFix64AndBigWorldCoords()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        string logDir = Path.Combine(Path.GetTempPath(), "bring_detnet_log_" + Guid.NewGuid().ToString("N"));
        LogState* log = alloc.Persistent.Alloc<LogState>(1, 64);
        bool logStarted = false;

        try
        {
            // Pure-integer Fix64 conversions & guards
            Assert.Equal(0L, Fix64.FromDouble(double.NaN).Raw, "Fix64.FromDouble(NaN) == 0");
            Assert.Equal(0L, Fix64.FromFloat(float.NaN).Raw, "Fix64.FromFloat(NaN) == 0");
            Assert.Equal(Fix64.MaxValue.Raw, Fix64.FromDouble(double.PositiveInfinity).Raw, "Fix64.FromDouble(+Inf)");
            Assert.Equal(Fix64.MinValue.Raw, Fix64.FromDouble(double.NegativeInfinity).Raw, "Fix64.FromDouble(-Inf)");
            Assert.Equal(Fix64.MaxValue.Raw, Fix64.FromDouble(1e18).Raw, "Fix64.FromDouble(+overflow)");
            Assert.Equal(Fix64.MinValue.Raw, Fix64.FromDouble(-1e18).Raw, "Fix64.FromDouble(-overflow)");
            Assert.Equal(Fix64.MinValue.Raw, Fix64.FromDouble(-2147483648.0).Raw, "Fix64.FromDouble(-2^31) exact MinValue");
            Assert.Equal(0L, Fix64.FromDouble(1e-300).Raw, "Fix64.FromDouble(subnormal/tiny) == 0");

            Fix64 exactSixth = Fix64.FromDouble(1.0 / 64.0);
            Assert.Equal(67108864L, exactSixth.Raw, "1/64 exact in Fix64");
            Assert.Equal(1.0 / 64.0, exactSixth.ToDouble(), "1/64 ToDouble exact");
            Assert.Near(0.015625f, exactSixth.ToFloat(), 1e-7f, "1/64 ToFloat");

            Assert.Equal(3, Fix64.FromDouble(3.9).ToIntFloor(), "ToIntFloor positive");
            Assert.Equal(-4, Fix64.FromDouble(-3.1).ToIntFloor(), "ToIntFloor negative");
            Assert.Equal(4, Fix64.FromDouble(3.5).ToIntRound(), "ToIntRound 3.5");
            Assert.Equal(int.MaxValue, Fix64.MaxValue.ToIntRound(), "ToIntRound(MaxValue) saturates");
            Assert.Equal(int.MinValue, Fix64.MinValue.ToIntRound(), "ToIntRound(MinValue) exact");

            // Fix64 *, /, Lerp, divide-by-zero, overflow saturation
            Fix64 a = Fix64.FromDouble(12345.25);
            Fix64 b = Fix64.FromDouble(-8.5);
            Assert.True(System.Math.Abs((a * b).ToDouble() - (12345.25 * -8.5)) < 1e-6, "Fix64 multiply");
            Assert.True(System.Math.Abs((a / b).ToDouble() - (12345.25 / -8.5)) < 1e-6, "Fix64 divide");
            Assert.Equal(Fix64.MaxValue.Raw, (Fix64.One / Fix64.Zero).Raw, "Fix64 +/0 saturates MaxValue");
            Assert.Equal(Fix64.MinValue.Raw, (Fix64.NegOne / Fix64.Zero).Raw, "Fix64 -/0 saturates MinValue");
            Assert.Equal(0L, (Fix64.Zero / Fix64.Zero).Raw, "Fix64 0/0 == 0");
            Assert.Equal(Fix64.MaxValue.Raw, (Fix64.FromInt(1_000_000) * Fix64.FromInt(1_000_000)).Raw, "Fix64 mul overflow saturates");
            Assert.Equal(Fix64.MaxValue.Raw, (Fix64.MinValue / -1L).Raw, "Fix64 MinValue / -1 saturates");

            Fix64 lerped = Fix64.Lerp(Fix64.FromInt(-1_000_000_000), Fix64.FromInt(1_000_000_000), Fix64.Half);
            Assert.True(System.Math.Abs(lerped.ToDouble()) < 1e-4, "Fix64.Lerp overflow-safe midpoint");

            // Fix64 Sqrt, Sin, Cos, Atan2 precision
            Assert.Equal(0L, Fix64.Sqrt(Fix64.NegOne).Raw, "Sqrt negative == 0");
            Fix64 bigSq = Fix64.FromInt(1_000_000);
            Assert.True(System.Math.Abs(Fix64.Sqrt(bigSq).ToDouble() - 1000.0) < 1e-8, "Fix64.Sqrt(1e6) == 1000");
            Assert.True(System.Math.Abs(Fix64.Sqrt(Fix64.FromInt(2)).ToDouble() - System.Math.Sqrt(2.0)) < 1e-8, "Fix64.Sqrt(2)");

            double[] testAngles = { 0.0, 0.25, 0.5, 1.0, System.Math.PI * 0.5, System.Math.PI, -System.Math.PI * 0.75, 12.345, -100.5 };
            for (int i = 0; i < testAngles.Length; i++)
            {
                Fix64 ang = Fix64.FromDouble(testAngles[i]);
                double s = Fix64.Sin(ang).ToDouble();
                double c = Fix64.Cos(ang).ToDouble();
                Assert.True(System.Math.Abs(s - System.Math.Sin(testAngles[i])) < 1e-6, $"Fix64.Sin({testAngles[i]}): {s}");
                Assert.True(System.Math.Abs(c - System.Math.Cos(testAngles[i])) < 1e-6, $"Fix64.Cos({testAngles[i]}): {c}");
            }
            // Extreme values do not overflow
            Assert.True(System.Math.Abs(Fix64.Cos(Fix64.MaxValue).ToDouble()) <= 1.0, "Fix64.Cos(MaxValue) bounded");
            Assert.True(System.Math.Abs(Fix64.Sin(Fix64.MinValue).ToDouble()) <= 1.0, "Fix64.Sin(MinValue) bounded");

            // Atan2 across all 4 quadrants + axes + MinValue
            Assert.Equal(0L, Fix64.Atan2(Fix64.Zero, Fix64.Zero).Raw, "Atan2(0,0)");
            Assert.Equal(Fix64.HalfPi.Raw, Fix64.Atan2(Fix64.One, Fix64.Zero).Raw, "Atan2(1,0)");
            Assert.Equal((-Fix64.HalfPi).Raw, Fix64.Atan2(Fix64.NegOne, Fix64.Zero).Raw, "Atan2(-1,0)");
            Assert.Equal(Fix64.Pi.Raw, Fix64.Atan2(Fix64.Zero, Fix64.NegOne).Raw, "Atan2(0,-1)");
            double[,] atanPairs = { { 1, 1 }, { 1, -1 }, { -1, 1 }, { -1, -1 }, { 0.3, 1.7 }, { 5.2, 0.4 }, { -7.5, 2.1 } };
            for (int i = 0; i < atanPairs.GetLength(0); i++)
            {
                double yv = atanPairs[i, 0], xv = atanPairs[i, 1];
                double got = Fix64.Atan2(Fix64.FromDouble(yv), Fix64.FromDouble(xv)).ToDouble();
                double exp = System.Math.Atan2(yv, xv);
                Assert.True(System.Math.Abs(got - exp) < 1e-7, $"Fix64.Atan2({yv},{xv}): got={got}, exp={exp}");
            }
            double minAtan = Fix64.Atan2(Fix64.MinValue, Fix64.MinValue).ToDouble();
            Assert.True(System.Math.Abs(minAtan - (-3.0 * System.Math.PI / 4.0)) < 1e-7, "Fix64.Atan2(MinValue, MinValue)");

            // Overflow-safe FixVec2 / FixVec3 LengthSq64 & DistanceSq64
            FixVec2 v2 = FixVec2.FromFloat(1000f, 2000f); // 1000^2 + 2000^2 = 5,000,000 (overflows Fix32!)
            Assert.True(System.Math.Abs(v2.LengthSq64().ToDouble() - 5_000_000.0) < 1e-3, "FixVec2.LengthSq64(1000,2000) == 5e6");
            FixVec2 v2b = FixVec2.FromFloat(-1000f, -2000f);
            Assert.True(System.Math.Abs(FixVec2.DistanceSq64(v2, v2b).ToDouble() - 20_000_000.0) < 1e-2, "FixVec2.DistanceSq64 == 2e7");

            FixVec3 v3a = FixVec3.FromFloat(10_000f, 0f, -10_000f);
            FixVec3 v3b = FixVec3.FromFloat(-10_000f, 0f, 10_000f); // dx=20000, dz=-20000 -> 800,000,000!
            Assert.True(System.Math.Abs(v3a.LengthSq64().ToDouble() - 200_000_000.0) < 1e-1, "FixVec3.LengthSq64 == 2e8");
            Assert.True(System.Math.Abs(FixVec3.DistanceSq64(v3a, v3b).ToDouble() - 800_000_000.0) < 1e-1, "FixVec3.DistanceSq64 == 8e8");

            // WorldChunkCoord packing & distance
            WorldChunkCoord[] coords =
            {
                new WorldChunkCoord(0, 0),
                new WorldChunkCoord(-1, -1),
                new WorldChunkCoord(int.MinValue, int.MaxValue),
                new WorldChunkCoord(int.MaxValue, int.MinValue),
                new WorldChunkCoord(-123456, 789012),
            };
            for (int i = 0; i < coords.Length; i++)
            {
                ulong key = coords[i].PackKey();
                WorldChunkCoord unpacked = WorldChunkCoord.UnpackKey(key);
                Assert.True(unpacked == coords[i], $"WorldChunkCoord PackKey/UnpackKey roundtrip [{i}]");
            }
            Assert.Equal(5, WorldChunkCoord.ChebyshevDistance(new WorldChunkCoord(-2, 3), new WorldChunkCoord(3, 1)), "ChebyshevDistance");
            Assert.Equal(7, WorldChunkCoord.ManhattanDistance(new WorldChunkCoord(-2, 3), new WorldChunkCoord(3, 1)), "ManhattanDistance");
            Assert.Equal(int.MaxValue, WorldChunkCoord.ChebyshevDistance(new WorldChunkCoord(int.MinValue, 0), new WorldChunkCoord(int.MaxValue, 0)), "Chebyshev overflow saturates");

            // WorldPosition normalization, AddOffset, DeltaTo, DeltaTo64, and km-scale camera-relative rebasing
            Fix32 chunkSize = Fix32.FromInt(64);
            var wp = new WorldPosition(new WorldChunkCoord(0, 0), FixVec3.FromFloat(-0.25f, 12.5f, 130.5f));
            wp.Normalize(chunkSize);
            Assert.True(wp.Chunk == new WorldChunkCoord(-1, 2), $"Normalized chunk: {wp.Chunk}");
            Assert.Near(63.75f, wp.LocalPos.X.ToFloat(), 1e-4f, "Normalized LocalPos.X");
            Assert.Near(12.5f, wp.LocalPos.Y.ToFloat(), 1e-4f, "Normalized LocalPos.Y preserved");
            Assert.Near(2.5f, wp.LocalPos.Z.ToFloat(), 1e-4f, "Normalized LocalPos.Z");

            // Chunk saturation on int.MaxValue / int.MinValue boundaries and tiny chunkSize + huge offsets
            var maxNorm = new WorldPosition(new WorldChunkCoord(int.MaxValue, int.MinValue), FixVec3.FromFloat(128.0f, 0f, -64.0f));
            maxNorm.Normalize(chunkSize);
            Assert.Equal(int.MaxValue, maxNorm.Chunk.X, "Normalize saturates Chunk.X at int.MaxValue");
            Assert.Equal(int.MinValue, maxNorm.Chunk.Z, "Normalize saturates Chunk.Z at int.MinValue");

            var satAdd = new WorldPosition(new WorldChunkCoord(int.MaxValue, int.MinValue), FixVec3.FromFloat(32.0f, 0f, 1.0f))
                .AddOffset(FixVec3.FromFloat(64.0f, 0f, -64.0f), chunkSize);
            Assert.Equal(int.MaxValue, satAdd.Chunk.X, "AddOffset saturates Chunk.X at int.MaxValue");
            Assert.Equal(int.MinValue, satAdd.Chunk.Z, "AddOffset saturates Chunk.Z at int.MinValue");

            var tinyChunkPos = new WorldPosition(WorldChunkCoord.Zero, new FixVec3(Fix32.MaxValue, Fix32.Zero, Fix32.MinValue))
                .AddOffset(new FixVec3(Fix32.MaxValue, Fix32.Zero, Fix32.MinValue), new Fix32(1));
            Assert.Equal(int.MaxValue, tinyChunkPos.Chunk.X, "AddOffset with tiny chunkSize saturates +overflow to int.MaxValue");
            Assert.Equal(int.MinValue, tinyChunkPos.Chunk.Z, "AddOffset with tiny chunkSize saturates -overflow to int.MinValue");

            // Far-from-origin camera rebasing (~6,400 km away!)
            var farCam = new WorldPosition(new WorldChunkCoord(100_000, -100_000), FixVec3.FromFloat(10.0f, 2.0f, 20.0f));
            var farObj = farCam.AddOffset(FixVec3.FromFloat(70.25f, 1.5f, -30.5f), chunkSize);
            Assert.True(farObj.Chunk == new WorldChunkCoord(100_001, -100_001), "AddOffset crossed chunk border");
            FixVec3 delta = farCam.DeltaTo(in farObj, chunkSize);
            Assert.Near(70.25f, delta.X.ToFloat(), 1e-4f, "DeltaTo.X exact at 6400km");
            Assert.Near(1.5f, delta.Y.ToFloat(), 1e-4f, "DeltaTo.Y exact");
            Assert.Near(-30.5f, delta.Z.ToFloat(), 1e-4f, "DeltaTo.Z exact");
            Vec3 rel = farObj.ToRenderRelative(in farCam, chunkSize);
            Assert.Near(70.25f, rel.X, 1e-5f, "ToRenderRelative.X jitter-free at 6400km");
            Assert.Near(1.5f, rel.Y, 1e-5f, "ToRenderRelative.Y");
            Assert.Near(-30.5f, rel.Z, 1e-5f, "ToRenderRelative.Z");

            // NetWriter / NetReader roundtrip & truncation safety for WorldChunkCoord + WorldPosition
            byte* buf = stackalloc byte[64];
            var w = NetWriter.Create(buf, 64);
            w.WriteWorldChunkCoord(new WorldChunkCoord(-99999, 123456));
            w.WriteWorldPosition(in farObj);
            Assert.True(!w.HasOverflow, "NetWriter WorldPosition no overflow");
            var r = NetReader.Create(buf, w.BytesWritten);
            Assert.True(r.ReadWorldChunkCoord() == new WorldChunkCoord(-99999, 123456), "NetReader WorldChunkCoord roundtrip");
            Assert.True(r.ReadWorldPosition() == farObj, "NetReader WorldPosition roundtrip");
            Assert.True(!r.HasOverflow && r.Remaining == 0, "Exact byte consumption");

            var truncR = NetReader.Create(buf, w.BytesWritten - 2);
            _ = truncR.ReadWorldChunkCoord();
            _ = truncR.ReadWorldPosition();
            Assert.True(truncR.HasOverflow, "Truncated WorldPosition flags overflow");

            // Zero-GC LogSystem formatting for WorldChunkCoord & WorldPosition
            LogSystem.Start(log, ref alloc.Persistent, appName: "DetNetTest", directoryOverride: logDir, minLevel: LogLevel.Info, hookExceptions: false);
            logStarted = true;
            WorldChunkCoord logChunk = new WorldChunkCoord(-42, 77);
            LogSystem.Info(log, $"Warmup {logChunk} {farObj}");
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                LogSystem.Info(log, $"Chunk={logChunk} Pos={farObj}");
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "LogSystem WorldChunkCoord/WorldPosition formatting allocates 0 GC bytes");
            LogSystem.Stop(log);
            logStarted = false;

            string logText = File.ReadAllText(Path.Combine(logDir, LogState.DefaultFileName));
            Assert.True(logText.Contains("Chunk(-42, 77)"), "Log contains formatted WorldChunkCoord");
            Assert.True(logText.Contains("Chunk(100001, -100001)+"), "Log contains formatted WorldPosition");
        }
        finally
        {
            if (logStarted)
            {
                LogSystem.Stop(log);
            }

            alloc.Dispose();
            try
            {
                if (Directory.Exists(logDir))
                {
                    Directory.Delete(logDir, true);
                }
            }
            catch { }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after Fix64/BigWorldCoords test");
    }

    // =========================================================================
    // 2. SimClock: 64 Hz, 30 vs 240 FPS parity, ±2% drift, hard-snap, wraparound
    // =========================================================================

    private static void TestSimClock()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        string logDir = Path.Combine(Path.GetTempPath(), "bring_simclock_log_" + Guid.NewGuid().ToString("N"));
        LogState* log = alloc.Persistent.Alloc<LogState>(1, 64);
        bool logStarted = false;

        try
        {
            SimClock c64 = SimClockSystem.Create();
            Assert.Equal(64, c64.Config.TickRate, "Default tick rate is 64 Hz");
            Assert.Equal(0.015625, c64.FixedDtSec, "1/64 exact in double");
            Assert.Equal(1024, c64.FixedDtFix32.Raw, "1/64 exact in Fix32 (Raw=1024)");
            Assert.Equal(67108864L, c64.FixedDtFix64.Raw, "1/64 exact in Fix64");

            // 30 FPS vs 240 FPS simulation parity over 128 fixed ticks
            SimClock clk30 = SimClockSystem.Create(64);
            SimClock clk240 = SimClockSystem.Create(64);
            Fix32 pos30 = Fix32.Zero, vel30 = Fix32.FromFloat(7.5f);
            Fix32 pos240 = Fix32.Zero, vel240 = Fix32.FromFloat(7.5f);
            Fix32 gravity = Fix32.FromFloat(-9.81f);

            while (clk30.CurrentTick < 128u)
            {
                int n = SimClockSystem.ConsumeTicks(ref clk30, 1.0 / 30.0);
                for (int i = 0; i < n && clk30.CurrentTick - (uint)(n - 1 - i) <= 128u; i++)
                {
                    vel30 = vel30 + gravity * clk30.FixedDtFix32;
                    pos30 = pos30 + vel30 * clk30.FixedDtFix32;
                }
            }
            while (clk240.CurrentTick < 128u)
            {
                int n = SimClockSystem.ConsumeTicks(ref clk240, 1.0 / 240.0);
                for (int i = 0; i < n && clk240.CurrentTick - (uint)(n - 1 - i) <= 128u; i++)
                {
                    vel240 = vel240 + gravity * clk240.FixedDtFix32;
                    pos240 = pos240 + vel240 * clk240.FixedDtFix32;
                }
            }
            Assert.Equal(pos30.Raw, pos240.Raw, "30 FPS vs 240 FPS bit-exact Fix32 position parity");
            Assert.Equal(vel30.Raw, vel240.Raw, "30 FPS vs 240 FPS bit-exact Fix32 velocity parity");

            // Hitch clamp & spiral-of-death cap
            SimClock hitch = SimClockSystem.Create(64);
            int hitchTicks = SimClockSystem.ConsumeTicks(ref hitch, 5.0); // 5 second OS stall
            Assert.Equal(hitch.Config.MaxTicksPerFrame, hitchTicks, "OS hitch clamped to MaxTicksPerFrame");
            Assert.True(hitch.DroppedTicksCount > 0u, "Excess spiral-of-death ticks counted");
            Assert.True(hitch.InterpAlpha >= 0f && hitch.InterpAlpha < 1f, "InterpAlpha in [0, 1)");

            // Smooth ClockScale convergence under +2% fast and -2% slow CPU drift
            float targetLead = SimClockSystem.ComputeTargetLeadTicks(rttMs: 60f, jitterMs: 5f, tickRate: 64, minMarginTicks: 1.5f);
            Assert.True(targetLead > 3.5f && targetLead < 5.0f, $"ComputeTargetLeadTicks reasonable: {targetLead}");

            for (int dir = 0; dir < 2; dir++)
            {
                double driftFactor = dir == 0 ? 1.02 : 0.98;
                SimClock clientClk = SimClockSystem.Create(64);
                clientClk.CurrentTick = (uint)(int)(targetLead + 0.5f);
                uint serverTick = 0u;
                for (int step = 0; step < 600; step++)
                {
                    serverTick++;
                    _ = SimClockSystem.ConsumeTicks(ref clientClk, (1.0 / 64.0) * driftFactor);
                    float actualLead = SimClockSystem.TickDiff(clientClk.CurrentTick, serverTick);
                    float err = actualLead - targetLead;
                    SimClockSystem.OnServerClockFeedback(ref clientClk, err, serverTick, targetLead, out bool snapped);
                    Assert.True(!snapped, $"Smooth drift ({driftFactor}) never triggers hard snap");
                    Assert.True(clientClk.ClockScale >= clientClk.Config.MinClockScale && clientClk.ClockScale <= clientClk.Config.MaxClockScale, "ClockScale stays within [Min, Max]");
                }
                float finalErr = DetMath.Abs(SimClockSystem.TickDiff(clientClk.CurrentTick, serverTick) - targetLead);
                Assert.True(finalErr <= 4.0f, $"Clock converged under {driftFactor} drift (finalErr={finalErr:F2})");
                if (dir == 0)
                {
                    Assert.True(clientClk.ClockScale < 1.0, "+2% fast client slowed down (< 1.0)");
                }
                else
                {
                    Assert.True(clientClk.ClockScale > 1.0, "-2% slow client sped up (> 1.0)");
                }
            }

            // Deadband returns ClockScale to 1.0
            SimClock dbClk = SimClockSystem.Create(64);
            SimClockSystem.OnServerClockFeedback(ref dbClk, 0.25f, 100u, 3.0f, out bool dbSnap);
            Assert.True(!dbSnap && dbClk.ClockScale == 1.0, "Error inside deadband keeps ClockScale == 1.0");

            // Hard-snap recovery + LogSystem [WARN]
            LogSystem.Start(log, ref alloc.Persistent, appName: "SimClockTest", directoryOverride: logDir, minLevel: LogLevel.Warn, hookExceptions: false);
            logStarted = true;
            SimClock snapClk = SimClockSystem.Create(64);
            snapClk.CurrentTick = 10u;
            snapClk.Accumulator = 0.01;
            snapClk.ClockScale = 1.02;
            SimClockSystem.OnServerClockFeedback(ref snapClk, -45.0f, serverTick: 52u, targetLeadTicks: 3.0f, out bool hardSnapped, log);
            Assert.True(hardSnapped, "Large stall triggers hard snap");
            Assert.Equal(55u, snapClk.CurrentTick, "Hard snap sets CurrentTick = serverTick + round(targetLead)");
            Assert.Equal(0.0, snapClk.Accumulator, "Hard snap resets Accumulator");
            Assert.Equal(1.0, snapClk.ClockScale, "Hard snap resets ClockScale");
            Assert.Equal(1u, snapClk.HardSnapCount, "HardSnapCount incremented");
            LogSystem.Stop(log);
            logStarted = false;

            string warnLog = File.ReadAllText(Path.Combine(logDir, LogState.DefaultFileName));
            Assert.True(warnLog.Contains("[SimClock] Hard snap"), "Hard snap emits LogSystem.Warn diagnostic");

            // 32-bit wraparound arithmetic & GetSubstepTick
            uint nearMax = uint.MaxValue - 1u;
            uint wrapped = unchecked(nearMax + 5u); // 3u
            Assert.Equal(5, SimClockSystem.TickDiff(wrapped, nearMax), "Wraparound TickDiff positive");
            Assert.Equal(-5, SimClockSystem.TickDiff(nearMax, wrapped), "Wraparound TickDiff negative");
            Assert.True(SimClockSystem.IsTickAfter(wrapped, nearMax), "Wraparound IsTickAfter");
            Assert.True(!SimClockSystem.IsTickAfter(nearMax, wrapped), "Wraparound !IsTickAfter");
            Assert.True(SimClockSystem.IsTickAfterOrEqual(nearMax, nearMax), "IsTickAfterOrEqual self");

            SimClock wrapClk = SimClockSystem.Create(64);
            wrapClk.CurrentTick = uint.MaxValue - 1u;
            int wTicks = SimClockSystem.ConsumeTicks(ref wrapClk, 3.0 / 64.0);
            Assert.Equal(3, wTicks, "Wraparound ConsumeTicks stepped 3 ticks");
            Assert.Equal(1u, wrapClk.CurrentTick, "CurrentTick wrapped to 1");
            Assert.Equal(uint.MaxValue, SimClockSystem.GetSubstepTick(wrapClk.CurrentTick, wTicks, 0), "Substep 0 == uint.MaxValue");
            Assert.Equal(0u, SimClockSystem.GetSubstepTick(wrapClk.CurrentTick, wTicks, 1), "Substep 1 == 0");
            Assert.Equal(1u, SimClockSystem.GetSubstepTick(wrapClk.CurrentTick, wTicks, 2), "Substep 2 == 1");

            // Uninitialized default SimClock guard: OnServerClockFeedback must be a safe no-op (no spurious hard snap)
            SimClock defaultClk = default;
            SimClockSystem.OnServerClockFeedback(ref defaultClk, -50.0f, serverTick: 100u, targetLeadTicks: 3.0f, out bool defSnapped);
            Assert.True(!defSnapped, "Default uninitialized SimClock never hard-snaps");
            Assert.Equal(0u, defaultClk.HardSnapCount, "Default SimClock HardSnapCount stays 0");
            Assert.Equal(0u, defaultClk.CurrentTick, "Default SimClock CurrentTick stays 0");
            Assert.Equal((byte)0, defaultClk.HasServerSync, "Default SimClock HasServerSync stays 0");
        }
        finally
        {
            if (logStarted)
            {
                LogSystem.Stop(log);
            }

            alloc.Dispose();
            try
            {
                if (Directory.Exists(logDir))
                {
                    Directory.Delete(logDir, true);
                }
            }
            catch { }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after SimClock test");
    }

    // =========================================================================
    // 3. TickInputLatch: 0-tick & multi-tick edge/delta/UTF-8/focus/gamepad
    // =========================================================================

    private static void TestTickInputLatch()
    {
        TickInputLatch latch = default;
        InputState raw = default;

        // Frame 1 (0-tick frame): press Space + Mouse0 + Gamepad0.South + lose focus + mouse delta + text
        raw.BeginFrame();
        raw.SetKey(KeyCode.Space, true);
        raw.MouseButtonsDown = 1u;
        raw.SetGamepadButton(0, GamepadButton.South, true);
        raw.MouseDeltaX = 5.5f;
        raw.MouseDeltaY = -2.0f;
        raw.MouseWheelY = 1.0f;
        raw.AppendTextInput("Hi");
        raw.SetWindowFocused(false);
        TickInputLatchSystem.LatchFrame(ref latch, in raw);

        // Frame 2 (still 0-tick frame): release Space + Mouse0 + Gamepad0.South + regain focus + more delta + Unicode text
        raw.BeginFrame();
        raw.SetKey(KeyCode.Space, false);
        raw.MouseButtonsDown = 0u;
        raw.SetGamepadButton(0, GamepadButton.South, false);
        raw.MouseDeltaX = 4.5f;
        raw.MouseDeltaY = 1.0f;
        raw.MouseWheelY = 2.0f;
        raw.AppendTextInput("世界");
        raw.SetWindowFocused(true);
        TickInputLatchSystem.LatchFrame(ref latch, in raw);

        // Frame 3 (2-tick frame): consume Tick 1 & Tick 2
        raw.BeginFrame();
        TickInputLatchSystem.LatchFrame(ref latch, in raw);

        InputState t1 = TickInputLatchSystem.ConsumeTick(ref latch, in raw);
        Assert.True(t1.IsKeyPressed(KeyCode.Space), "Tick 1 preserves Space press from 0-tick frame");
        Assert.True(t1.IsMousePressed(0), "Tick 1 preserves Mouse0 press");
        Assert.True(t1.IsGamepadButtonPressed(GamepadButton.South, 0), "Tick 1 preserves Gamepad0 press");
        Assert.Near(10.0f, t1.MouseDeltaX, 1e-4f, "Tick 1 receives summed MouseDeltaX");
        Assert.Near(-1.0f, t1.MouseDeltaY, 1e-4f, "Tick 1 receives summed MouseDeltaY");
        Assert.Near(3.0f, t1.MouseWheelY, 1e-4f, "Tick 1 receives summed MouseWheelY");
        Assert.True(t1.WasWindowFocusLost, "Tick 1 emits deferred FocusLost first");
        Span<char> txt = stackalloc char[32];
        int charCount = t1.CopyTextInputChars(txt);
        Assert.Equal("Hi世界", new string(txt.Slice(0, charCount)), "Tick 1 receives combined UTF-8 text");

        InputState t2 = TickInputLatchSystem.ConsumeTick(ref latch, in raw);
        Assert.True(t2.IsKeyReleased(KeyCode.Space), "Tick 2 emits deferred Space release");
        Assert.True(t2.IsMouseReleased(0), "Tick 2 emits deferred Mouse0 release");
        Assert.True(t2.IsGamepadButtonReleased(GamepadButton.South, 0), "Tick 2 emits deferred Gamepad0 release");
        Assert.Equal(0f, t2.MouseDeltaX, "Tick 2 does not double-count MouseDeltaX");
        Assert.Equal(0f, t2.MouseWheelY, "Tick 2 does not double-count MouseWheelY");
        Assert.Equal((byte)0, t2.TextInputLength, "Tick 2 does not double-count TextInput");
        Assert.True(t2.WasWindowFocusGained, "Tick 2 emits deferred FocusGained");

        // UTF-8 rune-boundary truncation check (MaxTextInputBytes buffer filled with 3-byte '世' characters)
        TickInputLatchSystem.Reset(ref latch);
        raw = default;
        int utfChunks = (InputState.MaxTextInputBytes / 24) + 2;
        for (int i = 0; i < utfChunks; i++)
        {
            raw.BeginFrame();
            raw.AppendTextInput("世世世世世世世世"); // 24 bytes each -> exceeds InputState.MaxTextInputBytes
            TickInputLatchSystem.LatchFrame(ref latch, in raw);
        }
        InputState tUtf = TickInputLatchSystem.ConsumeTick(ref latch, in raw);
        byte expectedUtfLen = (byte)((InputState.MaxTextInputBytes / 3) * 3);
        Assert.Equal(expectedUtfLen, tUtf.TextInputLength, $"UTF-8 truncation stops cleanly at {expectedUtfLen}-byte rune boundary");

        // Zero-GC hot loop check
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        uint acc = 0;
        for (int i = 0; i < 1000; i++)
        {
            raw.BeginFrame();
            raw.SetKey(KeyCode.W, (i & 1) == 0);
            raw.MouseDeltaX = 1.25f;
            TickInputLatchSystem.LatchFrame(ref latch, in raw);
            InputState ti = TickInputLatchSystem.ConsumeTick(ref latch, in raw);
            if (ti.IsKeyPressed(KeyCode.W))
            {
                acc++;
            }
        }
        long gcAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(acc > 0, "Keys latched in loop");
        Assert.Equal(0L, gcAfter - gcBefore, "TickInputLatch hot loop allocates 0 GC bytes");
    }

    // =========================================================================
    // 4. SimStateSlab, SimSnapshotRing, LZ4 Codec & SimSyncTestSystem
    // =========================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct SyncSimWorld
    {
        public int* Values; // Internal pointer into SimStateSlab (must stay valid across restores!)
        public int Count;
        public Fix32 AccumPos;
        public DetRng Rng;
        public int NonDetTriggerTick;
        public int ExternalStepCounter; // Pointer to external counter outside slab for non-determinism test
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SyncSimContext
    {
        public SyncSimWorld* World;
        public int* ExternalChaos;
    }

    private static int GetSyncInput(void* ctx, uint tick)
    {
        _ = ctx;
        return (int)((tick * 2654435761u) & 7u) - 3;
    }

    private static void StepSyncSim(void* ctx, in int input, uint tick)
    {
        var sc = (SyncSimContext*)ctx;
        SyncSimWorld* w = sc->World;
        Fix32 step = Fix32.FromInt(input) * Fix32.FromRatio(1, 64);
        w->AccumPos = w->AccumPos + step;
        int r = w->Rng.NextInt(0, 100);
        for (int i = 0; i < w->Count; i++)
        {
            w->Values[i] = unchecked(w->Values[i] + input + r + i);
        }

        // Inject deliberate non-determinism when ExternalChaos != null and tick == NonDetTriggerTick
        if (sc->ExternalChaos != null && (int)tick == w->NonDetTriggerTick)
        {
            (*sc->ExternalChaos)++;
            w->Values[0] += *sc->ExternalChaos;
        }
    }

    private static void TestSimSnapshotAndSyncTest()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var auxArena = LinearArena.Create(2 * 1024 * 1024);
        var slab = SimStateSlabSystem.Create(16 * 1024, StringId.Hash("SimSlab").Value);
        var standaloneRing = SimSnapshotRingSystem.CreateStandalone(minCapacity: 16, slotBytes: 16 * 1024);
        string logDir = Path.Combine(Path.GetTempPath(), "bring_synctest_log_" + Guid.NewGuid().ToString("N"));
        LogState* log = auxArena.Alloc<LogState>(1, 64);
        bool logStarted = false;

        try
        {
            // Verify OOM rollback on SimSnapshotRingSystem.Create
            var tight = LinearArena.Create(1024);
            try
            {
                _ = tight.AllocBytes(64, 64);
                nuint mark = tight.Offset;
                bool threw = false;
                try
                {
                    _ = SimSnapshotRingSystem.Create(ref tight, minCapacity: 16, slotBytes: 256);
                }
                catch (OutOfMemoryException) { threw = true; }
                Assert.True(threw && tight.Offset == mark, "SimSnapshotRingSystem.Create OOM rolls back LinearArena");
            }
            finally { tight.Dispose(); }

            // Allocate world + internal pointer array inside the fixed-address slab
            SyncSimWorld* world = slab.Arena.Alloc<SyncSimWorld>(1, 64);
            world->Count = 256;
            world->Values = slab.Arena.Alloc<int>(256, 64);
            world->Rng = DetRng.Create(0xCAFE_1234UL);
            for (int i = 0; i < 256; i++)
            {
                world->Values[i] = (i & 7) * 3;
            }

            uint crcInitial = SimStateSlabSystem.ComputeCrc32(in slab);
            Assert.True(crcInitial != 0u, "Initial slab CRC32 non-zero");

            // Compress & restore LZ4 snapshot + verify corruption/truncation/size mismatch rejection (0 GC!)
            int maxComp = SimStateSlabSystem.GetMaxCompressedSize(slab.UsedBytes);
            byte* compBuf = auxArena.Alloc<byte>(maxComp, 64);
            byte* scratchBuf = auxArena.Alloc<byte>((int)slab.CapacityBytes, 64);
            Span<byte> compSpan = new Span<byte>(compBuf, maxComp);
            Span<byte> scratchSpan = new Span<byte>(scratchBuf, (int)slab.CapacityBytes);

            Assert.True(SimStateSlabSystem.CompressSnapshot(in slab, compSpan, out int compBytes), "CompressSnapshot succeeded");
            Assert.True(compBytes > SimStateSlabSystem.CompressedHeaderBytes && compBytes < (int)slab.UsedBytes,
                $"LZ4 compressed slab ({compBytes} < {slab.UsedBytes})");

            // Mutate slab and restore atomically via scratch
            world->Values[10] = -999999;
            world->AccumPos = Fix32.FromInt(999);
            Assert.True(SimStateSlabSystem.ComputeCrc32(in slab) != crcInitial, "Mutated CRC differs");

            Assert.True(SimStateSlabSystem.RestoreCompressedSnapshot(ref slab, compSpan.Slice(0, compBytes), scratchSpan, (uint)slab.UsedBytes),
                "Atomic RestoreCompressedSnapshot succeeded");
            Assert.Equal(crcInitial, SimStateSlabSystem.ComputeCrc32(in slab), "Restored slab matches exact initial CRC32");
            Assert.Equal(6, world->Values[10], "Internal pointer inside slab stayed valid after restore");

            // Reject bad magic, bad expected length, truncated payload, corrupted LZ4 stream, and bitflip with 0 GC
            byte* badBuf = auxArena.Alloc<byte>(compBytes, 64);
            Span<byte> badSpan = new Span<byte>(badBuf, compBytes);

            long gcBeforeBad = GC.GetAllocatedBytesForCurrentThread();
            compSpan.Slice(0, compBytes).CopyTo(badSpan);
            badSpan[0] ^= 0xFF; // bad magic
            Assert.True(!SimStateSlabSystem.RestoreCompressedSnapshot(ref slab, badSpan, scratchSpan), "Reject bad magic");

            compSpan.Slice(0, compBytes).CopyTo(badSpan);
            Assert.True(!SimStateSlabSystem.RestoreCompressedSnapshot(ref slab, badSpan, scratchSpan, expectedUncompressedBytes: (uint)slab.UsedBytes + 4u),
                "Reject wrong expectedUncompressedBytes");

            Assert.True(!SimStateSlabSystem.RestoreCompressedSnapshot(ref slab, compSpan.Slice(0, compBytes - 3), scratchSpan),
                "Reject truncated LZ4 payload");

            compSpan.Slice(0, compBytes).CopyTo(badSpan);
            badSpan[SimStateSlabSystem.CompressedHeaderBytes] = 0xFF; // corrupt LZ4 token -> structural dry-run reject
            Assert.True(!SimStateSlabSystem.RestoreCompressedSnapshot(ref slab, badSpan, scratchSpan), "Reject structurally corrupt LZ4 stream");

            compSpan.Slice(0, compBytes).CopyTo(badSpan);
            badSpan[compBytes - 1] ^= 0x01; // flip last literal byte -> CRC failure, slab must remain untouched!
            Assert.True(!SimStateSlabSystem.RestoreCompressedSnapshot(ref slab, badSpan, scratchSpan), "Reject flipped payload byte");

            // Reject bogus zero-length FlagLz4 header in both overloads
            byte* zeroLz4Hdr = stackalloc byte[SimStateSlabSystem.CompressedHeaderBytes];
            var zw = NetWriter.Create(zeroLz4Hdr, SimStateSlabSystem.CompressedHeaderBytes);
            zw.WriteUInt32(SimStateSlabSystem.SnapshotMagic);
            zw.WriteByte(SimStateSlabSystem.SnapshotVersion);
            zw.WriteByte(SimStateSlabSystem.FlagLz4);
            zw.WriteUInt16(0);
            zw.WriteUInt32(0u);
            zw.WriteUInt32(0u);
            Assert.True(!SimStateSlabSystem.RestoreCompressedSnapshot(ref slab, zw.WrittenSpan()), "Direct restore rejects zero-length FlagLz4");
            Assert.True(!SimStateSlabSystem.RestoreCompressedSnapshot(ref slab, zw.WrittenSpan(), scratchSpan), "Scratch restore rejects zero-length FlagLz4");

            long gcAfterBad = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfterBad - gcBeforeBad, "Corrupt snapshot rejection allocates 0 GC bytes");
            Assert.Equal(crcInitial, SimStateSlabSystem.ComputeCrc32(in slab), "Atomic scratch restore leaves slab untouched on corruption");

            // Also verify direct RestoreCompressedSnapshot (non-scratch) works cleanly
            world->Values[5] = 777777;
            Assert.True(SimStateSlabSystem.RestoreCompressedSnapshot(ref slab, compSpan.Slice(0, compBytes), (uint)slab.UsedBytes),
                "Direct RestoreCompressedSnapshot succeeded");
            Assert.Equal(crcInitial, SimStateSlabSystem.ComputeCrc32(in slab), "Direct restored CRC matches");

            // SimSnapshotRing Save/TryRestore/TryGetMeta + standalone ring
            var arenaRing = SimSnapshotRingSystem.Create(ref auxArena, minCapacity: 16, slotBytes: slab.CapacityBytes);
            Assert.True(SimSnapshotRingSystem.Save(ref arenaRing, 10u, in slab), "Save tick 10");
            Assert.True(SimSnapshotRingSystem.TryGetMeta(in arenaRing, 10u, out uint u10, out uint c10) && u10 == slab.UsedBytes && c10 == crcInitial,
                "TryGetMeta tick 10");
            Assert.True(!SimSnapshotRingSystem.TryRestore(in arenaRing, 11u, ref slab), "TryRestore missing tick returns false");

            // GGPO-style SimSyncTestSystem: PASS on deterministic simulation (and 0 GC!)
            var ctx = new SyncSimContext { World = world, ExternalChaos = null };
            SimSyncTestResult warmupRes = SimSyncTestSystem.Run<int>(
                ref slab, ref arenaRing, &ctx, &GetSyncInput, &StepSyncSim,
                totalTicks: 20, rollbackDepth: 4, rollbackInterval: 2);
            Assert.True(warmupRes.IsPassed && warmupRes.RollbacksExecuted > 0, "Warmup SyncTest passed");

            long gcBeforeSync = GC.GetAllocatedBytesForCurrentThread();
            SimSyncTestResult detRes = SimSyncTestSystem.Run<int>(
                ref slab, ref standaloneRing, &ctx, &GetSyncInput, &StepSyncSim,
                totalTicks: 80, rollbackDepth: 6, rollbackInterval: 2, startTick: uint.MaxValue - 10u);
            long gcAfterSync = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(detRes.IsPassed, "Deterministic SyncTest passed across uint32 wraparound");
            Assert.Equal(80, detRes.TicksExecuted, "Executed all 80 ticks");
            Assert.True(detRes.RollbacksExecuted >= 35, $"Executed many rollbacks ({detRes.RollbacksExecuted})");
            Assert.Equal(0L, gcAfterSync - gcBeforeSync, "SimSyncTestSystem hot run allocates 0 GC bytes");

            // SimSyncTestSystem: FAIL with exact failing tick + CRC + LogSystem.Error on non-determinism
            LogSystem.Start(log, ref auxArena, appName: "SyncTestErr", directoryOverride: logDir, minLevel: LogLevel.Error, hookExceptions: false);
            logStarted = true;
            int externalChaos = 0;
            world->NonDetTriggerTick = 12;
            ctx.ExternalChaos = &externalChaos;
            SimSnapshotRingSystem.Clear(ref arenaRing);
            SimSyncTestResult failRes = SimSyncTestSystem.Run<int>(
                ref slab, ref arenaRing, &ctx, &GetSyncInput, &StepSyncSim,
                totalTicks: 30, rollbackDepth: 5, rollbackInterval: 1, startTick: 0u, log: log);
            Assert.True(!failRes.IsPassed, "Non-deterministic sim fails SyncTest");
            Assert.Equal(12u, failRes.FailingTick, "SyncTest pinpoints exact failing tick 12");
            Assert.True(failRes.ExpectedCrc32 != failRes.ActualCrc32, "Expected vs Actual CRC differ");
            LogSystem.Stop(log);
            logStarted = false;

            string errLog = File.ReadAllText(Path.Combine(logDir, LogState.DefaultFileName));
            Assert.True(errLog.Contains("[SimSyncTest] Determinism mismatch at tick 12"), "SyncTest logged failing tick");
        }
        finally
        {
            if (logStarted)
            {
                LogSystem.Stop(log);
            }

            SimSnapshotRingSystem.Dispose(ref standaloneRing);
            SimStateSlabSystem.Dispose(ref slab);
            auxArena.Dispose();
            try
            {
                if (Directory.Exists(logDir))
                {
                    Directory.Delete(logDir, true);
                }
            }
            catch { }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after SimSnapshot/SyncTest");
    }

    // =========================================================================
    // 5. SimPredictionBuffer<TInput, TState>
    // =========================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct PredInput
    {
        public sbyte MoveX;
        public sbyte MoveZ;
        public byte Jump;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PredState
    {
        public Fix32 X;
        public Fix32 Z;
        public Fix32 VelY;
    }

    private static bool PredStateEquals(in PredState a, in PredState b)
        => a.X.Raw == b.X.Raw && a.Z.Raw == b.Z.Raw && a.VelY.Raw == b.VelY.Raw;

    private static void StepPredState(void* ctx, ref PredState st, in PredInput inp, uint tick)
    {
        _ = ctx;
        _ = tick;
        Fix32 dt = Fix32.FromRatio(1, 64);
        Fix32 speed = Fix32.FromInt(8);
        st.X = st.X + Fix32.FromInt(inp.MoveX) * speed * dt;
        st.Z = st.Z + Fix32.FromInt(inp.MoveZ) * speed * dt;
        if (inp.Jump != 0)
        {
            st.VelY = Fix32.FromInt(6);
        }
        else if (st.VelY.Raw > 0)
        {
            st.VelY = st.VelY - Fix32.FromInt(16) * dt;
        }
    }

    private static void TestSimPredictionBuffer()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var arena = LinearArena.Create(128 * 1024);

        try
        {
            // OOM rollback check
            var tight = LinearArena.Create(256);
            try
            {
                nuint mark = tight.Offset;
                bool threw = false;
                try
                {
                    _ = SimPredictionSystem.Create<PredInput, PredState>(ref tight, 64);
                }
                catch (OutOfMemoryException) { threw = true; }
                Assert.True(threw && tight.Offset == mark, "SimPredictionSystem.Create OOM rollback");
            }
            finally { tight.Dispose(); }

            var buf = SimPredictionSystem.Create<PredInput, PredState>(ref arena, minCapacity: 32);
            PredState st = default;

            // Record ticks wrapping across uint.MaxValue!
            uint startTick = uint.MaxValue - 5u;
            for (int i = 0; i < 16; i++)
            {
                uint t = unchecked(startTick + (uint)i);
                var inp = new PredInput { MoveX = 1, MoveZ = (sbyte)(i >= 8 ? -1 : 0), Jump = (byte)(i == 10 ? 1 : 0) };
                StepPredState(null, ref st, in inp, t);
                SimPredictionSystem.Record(ref buf, t, in inp, in st);
            }

            uint curTick = unchecked(startTick + 15u);
            uint srvTick = unchecked(startTick + 6u);
            Assert.True(SimPredictionSystem.TryGet(in buf, srvTick, out _, out PredState predAtSrv), "TryGet at srvTick");

            // Fast-path match: 0 re-simulations
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            bool okMatch = SimPredictionSystem.Reconcile(
                ref buf, srvTick, in predAtSrv, curTick, null, &PredStateEquals, &StepPredState,
                out PredState fastOut, out int fastResims, out bool fastMismatch);
            Assert.True(okMatch && !fastMismatch && fastResims == 0 && PredStateEquals(in fastOut, in st),
                "Fast-path match executes 0 resims and returns latest state");

            // Mismatch path: server nudges X by +5.0 at srvTick (e.g., knockback impulse) -> replays 9 ticks
            PredState serverKnockback = predAtSrv;
            serverKnockback.X = serverKnockback.X + Fix32.FromInt(5);
            bool okCorr = SimPredictionSystem.Reconcile(
                ref buf, srvTick, in serverKnockback, curTick, null, &PredStateEquals, &StepPredState,
                out PredState corrOut, out int corrResims, out bool corrMismatch);
            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "SimPredictionSystem.Reconcile allocates 0 GC bytes");

            Assert.True(okCorr && corrMismatch && corrResims == 9, $"Mismatch replayed exact 9 ticks (got {corrResims})");
            Assert.Equal((st.X + Fix32.FromInt(5)).Raw, corrOut.X.Raw, "Reconciled X incorporates +5 knockback + all 9 inputs");
            Assert.Equal(st.Z.Raw, corrOut.Z.Raw, "Reconciled Z preserves all Z inputs");
            Assert.Equal(st.VelY.Raw, corrOut.VelY.Raw, "Reconciled VelY preserves jump impulse at tick 10");

            // Out-of-window bounds: serverTick > currentClientTick, serverTick too old (>= Capacity), and DiscardOlderThan
            Assert.True(!SimPredictionSystem.Reconcile(ref buf, unchecked(curTick + 1u), in serverKnockback, curTick, null, &PredStateEquals, &StepPredState, out _, out _),
                "Reject serverTick ahead of currentClientTick");
            Assert.True(!SimPredictionSystem.Reconcile(ref buf, unchecked(curTick - (uint)buf.Capacity), in serverKnockback, curTick, null, &PredStateEquals, &StepPredState, out _, out _),
                "Reject serverTick >= Capacity ticks old");

            SimPredictionSystem.DiscardOlderThan(ref buf, unchecked(srvTick + 1u));
            Assert.True(!SimPredictionSystem.TryGet(in buf, srvTick, out _, out _), "DiscardOlderThan invalidates old slots");
            Assert.True(SimPredictionSystem.TryGet(in buf, unchecked(srvTick + 1u), out _, out _), "DiscardOlderThan keeps >= minTick");

            // Atomic validation on missing mid-window slot: zero mutation of srvEntry or earlier entries!
            SimPredictionSystem.Clear(ref buf);
            PredState gapSt = default;
            for (uint t = 10u; t <= 15u; t++)
            {
                var inp = new PredInput { MoveX = 1, MoveZ = 0, Jump = 0 };
                StepPredState(null, ref gapSt, in inp, t);
                SimPredictionSystem.Record(ref buf, t, in inp, in gapSt);
            }
            Assert.True(SimPredictionSystem.TryGet(in buf, 10u, out _, out PredState orig10), "Orig state 10");
            Assert.True(SimPredictionSystem.TryGet(in buf, 11u, out _, out PredState orig11), "Orig state 11");
            Assert.True(SimPredictionSystem.TryGet(in buf, 12u, out _, out PredState orig12), "Orig state 12");
            // Invalidate mid-window tick 13
            buf.Entries[13u & (uint)buf.Mask].Valid = 0;

            PredState bogusAuth = orig10;
            bogusAuth.X = bogusAuth.X + Fix32.FromInt(42);
            bool gapOk = SimPredictionSystem.Reconcile(
                ref buf, 10u, in bogusAuth, 15u, null, &PredStateEquals, &StepPredState,
                out PredState gapOut, out int gapResims, out bool gapMismatch);
            Assert.True(!gapOk, "Missing mid-window slot causes Reconcile to return false");
            Assert.True(PredStateEquals(in gapOut, in bogusAuth), "Missing mid-window sets reconciledState == authoritativeState");
            Assert.Equal(0, gapResims, "Missing mid-window executes 0 resims");
            Assert.True(!gapMismatch, "Missing mid-window reports hadMismatch == false");
            Assert.True(SimPredictionSystem.TryGet(in buf, 10u, out _, out PredState after10) && PredStateEquals(in after10, in orig10),
                "Missing mid-window leaves serverTick slot completely unmodified");
            Assert.True(SimPredictionSystem.TryGet(in buf, 11u, out _, out PredState after11) && PredStateEquals(in after11, in orig11),
                "Missing mid-window leaves tick 11 slot completely unmodified");
            Assert.True(SimPredictionSystem.TryGet(in buf, 12u, out _, out PredState after12) && PredStateEquals(in after12, in orig12),
                "Missing mid-window leaves tick 12 slot completely unmodified");
        }
        finally
        {
            arena.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after SimPredictionBuffer test");
    }

    // =========================================================================
    // 6. NetWorldSync: SpatialChunkGrid, NetChunkStreamTracker, InputWire, DeltaRepl
    // =========================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct SimpleInput
    {
        public sbyte MoveX;
        public sbyte MoveZ;
        public byte Buttons;
    }

    private static bool SimpleInputEquals(in SimpleInput a, in SimpleInput b)
        => a.MoveX == b.MoveX && a.MoveZ == b.MoveZ && a.Buttons == b.Buttons;

    private static void WriteSimpleInput(ref NetWriter w, in SimpleInput inp)
    {
        w.WriteByte((byte)inp.MoveX);
        w.WriteByte((byte)inp.MoveZ);
        w.WriteByte(inp.Buttons);
    }

    private static void ReadSimpleInput(ref NetReader r, out SimpleInput inp)
    {
        inp = new SimpleInput
        {
            MoveX = (sbyte)r.ReadByte(),
            MoveZ = (sbyte)r.ReadByte(),
            Buttons = r.ReadByte(),
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReplDemoContext
    {
        public int SpawnReads;
        public int UpdateReads;
        public int DespawnReads;
        public uint LastDirtyMask;
        public int LastValue;
        public int EventSeq;
        public int FirstDespawnSeq;
        public int FirstSpawnSeq;
        public int FirstUpdateSeq;
        public EntityId* ClientSlots;
        public int ClientSlotCount;
    }

    private static void WriteDemoSpawn(void* ctx, ref NetWriter w, EntityId eid)
    {
        _ = ctx;
        w.WriteInt32((int)eid.Index * 100);
        w.WriteInt32(777);
    }

    private static void WriteDemoUpdate(void* ctx, ref NetWriter w, EntityId eid, uint mask)
    {
        _ = ctx;
        if ((mask & 1u) != 0)
        {
            w.WriteInt32((int)eid.Index * 100 + 1);
        }

        if ((mask & 2u) != 0)
        {
            w.WriteInt32(999);
        }
    }

    private static void ReadDemoSpawn(void* ctx, ref NetReader r, EntityId eid, ushort typeId)
    {
        _ = typeId;
        var c = (ReplDemoContext*)ctx;
        c->EventSeq++;
        if (c->FirstSpawnSeq == 0)
        {
            c->FirstSpawnSeq = c->EventSeq;
        }

        c->LastValue = r.ReadInt32();
        _ = r.ReadInt32();
        if (c->ClientSlots != null && eid.Index < (uint)c->ClientSlotCount)
        {
            c->ClientSlots[eid.Index] = eid;
        }

        c->SpawnReads++;
    }

    private static void ReadDemoUpdate(void* ctx, ref NetReader r, EntityId eid, uint mask)
    {
        _ = eid;
        var c = (ReplDemoContext*)ctx;
        c->EventSeq++;
        if (c->FirstUpdateSeq == 0)
        {
            c->FirstUpdateSeq = c->EventSeq;
        }

        c->LastDirtyMask = mask;
        if ((mask & 1u) != 0)
        {
            c->LastValue = r.ReadInt32();
        }

        if ((mask & 2u) != 0)
        {
            c->LastValue = r.ReadInt32();
        }

        c->UpdateReads++;
    }

    private static void ReadDemoDespawn(void* ctx, EntityId eid)
    {
        var c = (ReplDemoContext*)ctx;
        c->EventSeq++;
        if (c->FirstDespawnSeq == 0)
        {
            c->FirstDespawnSeq = c->EventSeq;
        }
        // Naive index-addressed clear intentionally proves Despawns MUST run before Spawns on same-tick slot reuse!
        if (c->ClientSlots != null && eid.Index < (uint)c->ClientSlotCount)
        {
            c->ClientSlots[eid.Index] = default;
        }

        c->DespawnReads++;
    }

    private static void TestNetWorldSyncComponents()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var arena = LinearArena.Create(512 * 1024);

        try
        {
            // --- A. SpatialChunkGrid ---
            var tight = LinearArena.Create(256);
            try
            {
                nuint mark = tight.Offset;
                bool threw = false;
                try
                {
                    _ = SpatialChunkGridSystem.Create(ref tight, 64, 64, 32);
                }
                catch (OutOfMemoryException) { threw = true; }
                Assert.True(threw && tight.Offset == mark, "SpatialChunkGridSystem.Create OOM rollback");
            }
            finally { tight.Dispose(); }

            var grid = SpatialChunkGridSystem.Create(ref arena, maxEntityIndex: 128, maxEntities: 64, maxChunks: 64);
            EntityId e1 = EntityId.Create(1, 1);
            EntityId e2 = EntityId.Create(2, 1);
            EntityId e3 = EntityId.Create(3, 1);
            EntityId e1Stale = EntityId.Create(1, 2);

            Assert.True(SpatialChunkGridSystem.Upsert(ref grid, e1, new WorldChunkCoord(0, 0)), "Upsert e1");
            Assert.True(SpatialChunkGridSystem.Upsert(ref grid, e2, new WorldChunkCoord(0, 0)), "Upsert e2");
            Assert.True(SpatialChunkGridSystem.Upsert(ref grid, e3, new WorldChunkCoord(2, -1)), "Upsert e3");
            Assert.Equal(3, grid.ActiveEntityCount, "3 active entities");
            Assert.Equal(2, grid.ActiveChunkCount, "2 active chunks");

            // Stale generation cannot remove e1
            Assert.True(!SpatialChunkGridSystem.Remove(ref grid, e1Stale), "Stale generation Remove rejected");
            Assert.Equal(3, grid.ActiveEntityCount, "ActiveEntityCount unchanged");

            // Move e1 across chunk border
            Assert.True(SpatialChunkGridSystem.Upsert(ref grid, e1, new WorldChunkCoord(1, 0)), "Move e1 to (1,0)");
            Assert.True(SpatialChunkGridSystem.TryGetEntityChunk(in grid, e1, out WorldChunkCoord cE1) && cE1 == new WorldChunkCoord(1, 0), "e1 moved");
            Span<EntityId> qBuf = stackalloc EntityId[16];
            Assert.True(SpatialChunkGridSystem.QueryChunk(in grid, new WorldChunkCoord(0, 0), qBuf, out int c0Count) && c0Count == 1 && qBuf[0] == e2,
                "Chunk (0,0) only holds e2");
            Assert.True(SpatialChunkGridSystem.QueryRadius(in grid, new WorldChunkCoord(0, 0), 1, qBuf, out int r1Count) && r1Count == 2,
                "Radius 1 finds e1 and e2");
            Assert.True(SpatialChunkGridSystem.QueryRadius(in grid, new WorldChunkCoord(0, 0), 2, qBuf, out int r2Count) && r2Count == 3,
                "Radius 2 finds all 3 entities");
            Assert.True(SpatialChunkGridSystem.QueryRadius(in grid, new WorldChunkCoord(0, 0), 50000, qBuf, out int rBigCount) && rBigCount == 3,
                "Huge radius uses fast bucket scan without hanging");
            Assert.True(!SpatialChunkGridSystem.QueryRadius(in grid, new WorldChunkCoord(0, 0), 2, qBuf.Slice(0, 2), out int truncCount) && truncCount == 2,
                "Small output span signals truncation cleanly");

            Assert.True(SpatialChunkGridSystem.Remove(ref grid, e1), "Remove e1");
            Assert.Equal(2, grid.ActiveChunkCount, "Emptied chunk (1,0) removed from ChunkHeads");

            // --- B. NetChunkStreamTracker (join, walk, hysteresis, teleport, throttled overflow) ---
            var tracker = NetChunkStreamSystem.Create(ref arena, loadRadiusChunks: 1, unloadRadiusChunks: 2);
            Span<WorldChunkCoord> enters = stackalloc WorldChunkCoord[32];
            Span<WorldChunkCoord> leaves = stackalloc WorldChunkCoord[32];

            NetChunkStreamSystem.UpdateCenter(ref tracker, new WorldChunkCoord(0, 0), enters, out int ec, leaves, out int lc, out byte ov);
            Assert.Equal(9, ec, "Initial join loads 3x3 = 9 chunks");
            Assert.Equal(0, lc, "Initial join unloads 0 chunks");
            Assert.Equal((byte)0, ov, "No overflow");

            // Walk 1 chunk east -> (1,0): loads 3 new chunks at x=2, unloads 0 because x=-1 is at Chebyshev dist 2 <= unloadRadius(2)!
            NetChunkStreamSystem.UpdateCenter(ref tracker, new WorldChunkCoord(1, 0), enters, out ec, leaves, out lc, out ov);
            Assert.Equal(3, ec, "Step +X loads 3 new chunks");
            Assert.Equal(0, lc, "Hysteresis retains x=-1 chunks at distance 2 (0 thrash)");

            // Walk back to (0,0): 0 enters, 0 leaves! (Zero thrashing!)
            NetChunkStreamSystem.UpdateCenter(ref tracker, new WorldChunkCoord(0, 0), enters, out ec, leaves, out lc, out ov);
            Assert.Equal(0, ec, "Walk back loads 0 chunks (hysteresis)");
            Assert.Equal(0, lc, "Walk back unloads 0 chunks (hysteresis)");

            // Teleport far away to (100, 100): unloads all 12 old chunks and loads 9 new chunks
            NetChunkStreamSystem.UpdateCenter(ref tracker, new WorldChunkCoord(100, 100), enters, out ec, leaves, out lc, out ov);
            Assert.Equal(12, lc, "Teleport unloads all 12 previous chunks");
            Assert.Equal(9, ec, "Teleport loads 9 destination chunks");
            Assert.Equal(9, tracker.ActiveCount, "ActiveCount == 9 after teleport");

            // Throttled streaming with tiny output span (cap 4 per call) resumes cleanly on same center!
            NetChunkStreamSystem.Clear(ref tracker);
            int totalStreamed = 0;
            int calls = 0;
            do
            {
                NetChunkStreamSystem.UpdateCenter(ref tracker, new WorldChunkCoord(5, 5), enters.Slice(0, 4), out ec, leaves, out lc, out ov);
                totalStreamed += ec;
                calls++;
            } while (ov != 0 && calls < 10);
            Assert.Equal(9, totalStreamed, "Throttled streaming resumes and delivers all 9 chunks");
            Assert.Equal(3, calls, "9 chunks at cap 4 finishes in 3 calls");

            // --- C. NetInputWireSystem & NetInputQueue ---
            byte* pktBuf = stackalloc byte[256];
            Span<SimpleInput> holdInputs = stackalloc SimpleInput[8];
            for (int i = 0; i < 8; i++)
            {
                holdInputs[i] = new SimpleInput { MoveX = 1, MoveZ = 0, Buttons = 0x05 };
            }

            var wHold = NetWriter.Create(pktBuf, 256);
            Assert.True(NetInputWireSystem.WriteRedundantInputs<SimpleInput>(ref wHold, 100u, holdInputs, &SimpleInputEquals, &WriteSimpleInput),
                "WriteRedundantInputs identical sequence");
            int holdBytes = wHold.BytesWritten;

            Span<SimpleInput> variedInputs = stackalloc SimpleInput[8];
            for (int i = 0; i < 8; i++)
            {
                variedInputs[i] = new SimpleInput { MoveX = (sbyte)i, MoveZ = (sbyte)-i, Buttons = (byte)i };
            }

            var wVar = NetWriter.Create(pktBuf + 128, 128);
            Assert.True(NetInputWireSystem.WriteRedundantInputs<SimpleInput>(ref wVar, 100u, variedInputs, &SimpleInputEquals, &WriteSimpleInput),
                "WriteRedundantInputs varied sequence");
            Assert.True(holdBytes < wVar.BytesWritten - 15, $"Repeat bitmask compresses identical inputs ({holdBytes} vs {wVar.BytesWritten} bytes)");

            Span<SimpleInput> decoded = stackalloc SimpleInput[8];
            var rHold = NetReader.Create(pktBuf, holdBytes);
            Assert.True(NetInputWireSystem.ReadRedundantInputs<SimpleInput>(ref rHold, decoded, &ReadSimpleInput, out uint dFirst, out int dCnt),
                "ReadRedundantInputs succeeded");
            Assert.Equal(100u, dFirst, "Decoded firstTick == 100");
            Assert.Equal(8, dCnt, "Decoded count == 8");
            for (int i = 0; i < 8; i++)
            {
                Assert.True(SimpleInputEquals(in holdInputs[i], in decoded[i]), $"Decoded hold input [{i}]");
            }

            // Reject malformed repeatMask (bit 0 set)
            byte* badInputPkt = stackalloc byte[16];
            var wBad = NetWriter.Create(badInputPkt, 16);
            wBad.WriteUInt32(10u);
            wBad.WriteByte(2);
            wBad.WriteVarUInt32(0x01u); // invalid bit 0 repeat
            var rBad = NetReader.Create(badInputPkt, wBad.BytesWritten);
            Assert.True(!NetInputWireSystem.ReadRedundantInputs<SimpleInput>(ref rBad, decoded, &ReadSimpleInput, out _, out _) && rBad.HasOverflow,
                "Reject malformed repeatMask with bit 0 set");

            // Server NetInputQueue ingest, lead error, consume & late fallback
            var q = NetInputWireSystem.CreateQueue<SimpleInput>(ref arena, 32);
            Assert.Near(0f, NetInputWireSystem.GetLiveLeadErrorTicks(in q, 100u, 4.0f), 1e-4f, "GetLiveLeadErrorTicks == 0 before first packet");
            int stored = NetInputWireSystem.Ingest<SimpleInput>(ref q, 100u, decoded.Slice(0, 3), currentServerTick: 100u, targetLeadTicks: 4.0f, out float leadErr);
            Assert.Equal(3, stored, "Stored 3 inputs (ticks 100..102)");
            Assert.Near(-2.0f, leadErr, 1e-4f, "Lead error = (102 - 100) - 4 = -2");
            Assert.Near(-2.0f, NetInputWireSystem.GetLiveLeadErrorTicks(in q, 100u, 4.0f), 1e-4f, "GetLiveLeadErrorTicks matches at tick 100");
            Assert.Near(-5.0f, NetInputWireSystem.GetLiveLeadErrorTicks(in q, 103u, 4.0f), 1e-4f, "GetLiveLeadErrorTicks reflects silent stall at tick 103");
            Assert.True(NetInputWireSystem.ConsumeForTick(ref q, 100u, out SimpleInput ci0, out bool fb0) && !fb0 && ci0.Buttons == 0x05, "Consume authentic tick 100");
            Assert.True(NetInputWireSystem.ConsumeForTick(ref q, 101u, out _, out bool fb1) && !fb1, "Consume authentic tick 101");
            Assert.True(NetInputWireSystem.ConsumeForTick(ref q, 102u, out _, out bool fb2) && !fb2, "Consume authentic tick 102");
            // Tick 103 missing -> repeats last consumed input cleanly!
            Assert.True(!NetInputWireSystem.ConsumeForTick(ref q, 103u, out SimpleInput ci3, out bool fb3) && fb3 && ci3.Buttons == 0x05,
                "Missing tick 103 falls back to last-known input");
            Assert.Equal(1u, q.MissingInputCount, "MissingInputCount incremented");

            // Hardened NetInputWireSystem.Ingest regression tests:
            // 1) 100 consecutive healthy redundant packets [tick-7..tick] must produce DroppedOldCount == 0
            var qHard = NetInputWireSystem.CreateQueue<SimpleInput>(ref arena, 64);
            // Initial connect packet starts at serverTick 20 (ticks 20..24)
            _ = NetInputWireSystem.Ingest<SimpleInput>(ref qHard, 20u, holdInputs.Slice(0, 5), currentServerTick: 20u, targetLeadTicks: 4.0f, out float initErr);
            Assert.Near(0f, initErr, 1e-4f, "Initial packet has 0 lead error");
            _ = NetInputWireSystem.ConsumeForTick(ref qHard, 20u, out _, out _);
            for (uint srvT = 21u; srvT <= 120u; srvT++)
            {
                uint cliT = srvT + 4u;
                uint firstT = cliT - 7u;
                _ = NetInputWireSystem.Ingest<SimpleInput>(ref qHard, firstT, holdInputs, currentServerTick: srvT, targetLeadTicks: 4.0f, out float healthyErr);
                Assert.Near(0f, healthyErr, 1e-4f, "Healthy redundant packet maintains 0 lead error");
                _ = NetInputWireSystem.ConsumeForTick(ref qHard, srvT, out _, out _);
            }
            Assert.Equal(0u, qHard.DroppedOldCount, "100 consecutive redundant packets produce DroppedOldCount == 0");

            // 2) Genuinely missed late ticks (client stalls past prevHighest=124, arrives at serverTick=129 with [122..129])
            // Only genuinely new late ticks 125, 126, 127, 128 should increment DroppedOldCount (== 4), NOT already-seen 122..124!
            _ = NetInputWireSystem.Ingest<SimpleInput>(ref qHard, 122u, holdInputs, currentServerTick: 129u, targetLeadTicks: 4.0f, out _);
            Assert.Equal(4u, qHard.DroppedOldCount, "Only genuinely missed late ticks (125..128) increment DroppedOldCount");

            // 3) Far-future packet (serverTick + 50000) reports large clamped leadErrorTicks WITHOUT poisoning HighestReceivedTick
            uint highBeforePoison = qHard.HighestReceivedTick;
            int poisonStored = NetInputWireSystem.Ingest<SimpleInput>(ref qHard, 50129u, holdInputs, currentServerTick: 129u, targetLeadTicks: 4.0f, out float poisonErr);
            Assert.Equal(0, poisonStored, "Far-future packet stores 0 inputs");
            Assert.True(poisonErr > 9000f, $"Far-future packet reports large clamped leadErrorTicks ({poisonErr})");
            Assert.Equal(highBeforePoison, qHard.HighestReceivedTick, "Far-future packet does NOT poison HighestReceivedTick");
            // Very next normal packet at serverTick=130 (client tick 134) works cleanly!
            _ = NetInputWireSystem.Ingest<SimpleInput>(ref qHard, 127u, holdInputs, currentServerTick: 130u, targetLeadTicks: 4.0f, out float postPoisonErr);
            Assert.Near(0f, postPoisonErr, 1e-4f, "Normal packet after far-future attempt recovers immediately");
            Assert.Equal(134u, qHard.HighestReceivedTick, "HighestReceivedTick tracks normal packet cleanly");

            // 4) Client hard-snap backwards (tick 130 -> tick 104 at serverTick=100) immediately re-anchors without looping,
            //    clears stale pre-snap future slots, while normal 2-tick UDP jitter reordering does NOT regress HighestReceivedTick
            var qSnap = NetInputWireSystem.CreateQueue<SimpleInput>(ref arena, 64);
            Span<SimpleInput> preSnapInputs = stackalloc SimpleInput[8];
            for (int i = 0; i < 8; i++)
            {
                preSnapInputs[i] = new SimpleInput { MoveX = 1, MoveZ = 0, Buttons = 0x11 };
            }

            _ = NetInputWireSystem.Ingest<SimpleInput>(ref qSnap, 123u, preSnapInputs, currentServerTick: 100u, targetLeadTicks: 4.0f, out float aheadErr);
            Assert.Near(26.0f, aheadErr, 1e-4f, "Ahead client at 130 reports +26 lead error (> HardSnapThreshold)");
            Assert.Equal(130u, qSnap.HighestReceivedTick, "HighestReceivedTick == 130 before client hard-snap");

            // Client hard-snaps back to 104 and sends fresh post-snap input
            Span<SimpleInput> postSnapIn = stackalloc SimpleInput[1];
            postSnapIn[0] = new SimpleInput { MoveX = -1, MoveZ = 1, Buttons = 0x22 };
            _ = NetInputWireSystem.Ingest<SimpleInput>(ref qSnap, 104u, postSnapIn, currentServerTick: 100u, targetLeadTicks: 4.0f, out float reanchorErr);
            Assert.Equal(104u, qSnap.HighestReceivedTick, "Client hard-snap 130 -> 104 immediately re-anchors HighestReceivedTick");
            Assert.Near(0f, reanchorErr, 1e-4f, "Re-anchored client reports 0 lead error (no hard-snap feedback loop)");
            // Fresh input for tick 123 (previously occupied pre-snap slot!) must be accepted after stale-slot cleanup
            Span<SimpleInput> fresh123 = stackalloc SimpleInput[1];
            fresh123[0] = new SimpleInput { MoveX = 0, MoveZ = -1, Buttons = 0x33 };
            _ = NetInputWireSystem.Ingest<SimpleInput>(ref qSnap, 123u, fresh123, currentServerTick: 120u, targetLeadTicks: 4.0f, out _);
            Assert.True(NetInputWireSystem.ConsumeForTick(ref qSnap, 123u, out SimpleInput c123, out bool fb123) && !fb123 && c123.Buttons == 0x33,
                "Post-reanchor fresh input replaces cleared stale pre-snap slot");

            // Normal small UDP reordering (packet 121 arriving after HighestReceivedTick == 123) must NOT regress HighestReceivedTick
            _ = NetInputWireSystem.Ingest<SimpleInput>(ref qSnap, 121u, postSnapIn, currentServerTick: 120u, targetLeadTicks: 4.0f, out _);
            Assert.Equal(123u, qSnap.HighestReceivedTick, "Small 2-tick UDP reordering does NOT regress HighestReceivedTick");

            // --- D. NetEntityReplicationTable, NetClientBaseline & Length-Framed Codec ---
            var replTable = NetReplicationSystem.CreateTable(ref arena, maxEntityIndex: 128, denseCapacity: 64);
            var baseline = NetReplicationSystem.CreateBaseline(ref arena, maxEntityIndex: 128, maxKnown: 64);
            Assert.True(NetReplicationSystem.RegisterEntity(ref replTable, e1, new WorldChunkCoord(0, 0), tick: 1u, typeId: 7), "Register e1");
            Assert.True(NetReplicationSystem.RegisterEntity(ref replTable, e2, new WorldChunkCoord(0, 0), tick: 1u, typeId: 9), "Register e2");

            Span<EntityId> aoi = stackalloc EntityId[] { e1, e2 };
            Span<EntityId> spOut = stackalloc EntityId[8];
            Span<NetPlannedUpdate> upOut = stackalloc NetPlannedUpdate[8];
            Span<EntityId> dsOut = stackalloc EntityId[8];

            // Tick 1 (reliableSpawns: false): both enter AoI -> 2 Spawns, 0 Updates, 0 Despawns
            NetReplicationSystem.PlanDeltaBatch(in replTable, ref baseline, aoi, 1u, spOut, out int spN, upOut, out int upN, dsOut, out int dsN, reliableSpawns: false);
            Assert.Equal(2, spN, "Tick 1: 2 spawns");
            Assert.Equal(0, upN, "Tick 1: 0 updates");
            Assert.Equal(0, dsN, "Tick 1: 0 despawns");

            // Tick 2 BEFORE ack (unreliable spawn lost): MUST re-emit as Spawns, NEVER as Updates!
            NetReplicationSystem.PlanDeltaBatch(in replTable, ref baseline, aoi, 2u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: false);
            Assert.Equal(2, spN, "Tick 2 (unacked unreliable spawn): retries 2 spawns");
            Assert.Equal(0, upN, "Tick 2 (unacked unreliable spawn): emits 0 updates");

            // Unrelated ack (tick 5 never sent) must NOT advance SpawnAcked
            NetReplicationSystem.AcknowledgeTick(ref baseline, 5u);
            NetReplicationSystem.PlanDeltaBatch(in replTable, ref baseline, aoi, 3u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: false);
            Assert.Equal(2, spN, "Unrelated ack 5 does NOT ack unacked spawns");
            Assert.Equal(0, upN, "Still 0 updates while SpawnAcked == 0");

            // Ack tick 2 (which carried Spawns) -> Tick 4 with no mutations sends 0 traffic!
            NetReplicationSystem.AcknowledgeTick(ref baseline, 2u);
            NetReplicationSystem.PlanDeltaBatch(in replTable, ref baseline, aoi, 4u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: false);
            Assert.Equal(0, spN + upN + dsN, "Tick 4 after spawn ack: 0 traffic for unchanged entities");

            // Regression: reliableSpawns == false mutation between spawn tick 1 and retry tick 2!
            // Case A: Late ack of tick 1 arrives -> client only has tick 1 state, so tick 3 MUST emit Update for tick 2's mutation!
            var mutTable = NetReplicationSystem.CreateTable(ref arena, maxEntityIndex: 128, denseCapacity: 64);
            var mutBaseA = NetReplicationSystem.CreateBaseline(ref arena, maxEntityIndex: 128, maxKnown: 64);
            var mutBaseB = NetReplicationSystem.CreateBaseline(ref arena, maxEntityIndex: 128, maxKnown: 64);
            Assert.True(NetReplicationSystem.RegisterEntity(ref mutTable, e1, new WorldChunkCoord(0, 0), tick: 1u, typeId: 7), "Register e1 for spawn-mutation test");
            Span<EntityId> aoiE1 = stackalloc EntityId[] { e1 };
            NetReplicationSystem.PlanDeltaBatch(in mutTable, ref mutBaseA, aoiE1, 1u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: false);
            NetReplicationSystem.PlanDeltaBatch(in mutTable, ref mutBaseB, aoiE1, 1u, spOut, out _, upOut, out _, dsOut, out _, reliableSpawns: false);
            Assert.Equal(1, spN, "Spawn at tick 1");
            // Mutate e1 at tick 2 before retry
            Assert.True(NetReplicationSystem.MarkDirty(ref mutTable, e1, 0x04u, tick: 2u), "Mutate e1 mask 0x04 at tick 2");
            NetReplicationSystem.PlanDeltaBatch(in mutTable, ref mutBaseA, aoiE1, 2u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: false);
            NetReplicationSystem.PlanDeltaBatch(in mutTable, ref mutBaseB, aoiE1, 2u, spOut, out _, upOut, out _, dsOut, out _, reliableSpawns: false);
            Assert.Equal(1, spN, "Tick 2 retries Spawn after mutation");
            Assert.Equal(0, upN, "Tick 2 emits 0 Updates before SpawnAcked");
            // Client A acks delayed tick 1 (client A only saw state tick 1, NOT tick 2's 0x04 mutation!)
            NetReplicationSystem.AcknowledgeTick(ref mutBaseA, 1u);
            NetReplicationSystem.PlanDeltaBatch(in mutTable, ref mutBaseA, aoiE1, 3u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: false);
            Assert.Equal(0, spN, "Client A spawn is now acked (0 spawns)");
            Assert.Equal(1, upN, "Client A late tick-1 ack triggers catch-up Update for tick 2 mutation");
            Assert.Equal(0x04u, upOut[0].DirtyMask, "Client A catch-up Update carries exact tick-2 mask 0x04");
            // Client B acks tick 2 (which carried tick 2's Spawn state) -> 0 redundant updates on tick 3!
            NetReplicationSystem.AcknowledgeTick(ref mutBaseB, 2u);
            NetReplicationSystem.PlanDeltaBatch(in mutTable, ref mutBaseB, aoiE1, 3u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: false);
            Assert.Equal(0, spN + upN + dsN, "Client B tick-2 spawn ack requires 0 redundant updates on tick 3");

            // Regression: reliableSpawns == true -> 0 update spam before ack, immediate Update on mutation!
            var relBase = NetReplicationSystem.CreateBaseline(ref arena, maxEntityIndex: 128, maxKnown: 64);
            var relTable = NetReplicationSystem.CreateTable(ref arena, maxEntityIndex: 128, denseCapacity: 64);
            Assert.True(NetReplicationSystem.RegisterEntity(ref relTable, e1, new WorldChunkCoord(0, 0), tick: 1u, typeId: 7), "Register e1 for reliableSpawns");
            NetReplicationSystem.PlanDeltaBatch(in relTable, ref relBase, aoiE1, 1u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: true);
            Assert.Equal(1, spN, "reliableSpawns tick 1: 1 spawn");
            Assert.Equal(0, upN, "reliableSpawns tick 1: 0 updates");
            // Tick 2 without calling AcknowledgeTick -> 0 traffic!
            NetReplicationSystem.PlanDeltaBatch(in relTable, ref relBase, aoiE1, 2u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: true);
            Assert.Equal(0, spN + upN + dsN, "reliableSpawns tick 2 (before ack): 0 redundant spawns or updates");
            // Tick 3 mutates e1 -> immediately emits Update!
            Assert.True(NetReplicationSystem.MarkDirty(ref relTable, e1, 0x02u, tick: 3u), "MarkDirty e1 bit 2 at tick 3");
            NetReplicationSystem.PlanDeltaBatch(in relTable, ref relBase, aoiE1, 3u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: true);
            Assert.Equal(0, spN, "reliableSpawns tick 3: 0 spawns");
            Assert.Equal(1, upN, "reliableSpawns tick 3: 1 update");
            Assert.Equal(0x02u, upOut[0].DirtyMask, "reliableSpawns tick 3: exact mask 0x02u");

            // Regression: Multi-tick partial-mask preservation (CumulativeMask starts at 0, PendingMask ORs unacked bits!)
            // Mutate e1 field bit 1 at tick 5 -> minimal mask 1u sent
            Assert.True(NetReplicationSystem.MarkDirty(ref replTable, e1, 1u, tick: 5u), "MarkDirty e1 bit 1");
            NetReplicationSystem.PlanDeltaBatch(in replTable, ref baseline, aoi, 5u, spOut, out spN, upOut, out upN, dsOut, out dsN);
            Assert.Equal(1, upN, "Tick 5: 1 update");
            Assert.Equal(1u, upOut[0].DirtyMask, "Minimal dirty mask == 1u");

            // Without acking tick 5, mutate e1 field bit 4 at tick 6 -> MUST emit DirtyMask == 5u (1u | 4u), NOT 0xFFFF_FFFFu!
            Assert.True(NetReplicationSystem.MarkDirty(ref replTable, e1, 4u, tick: 6u), "MarkDirty e1 bit 4 at tick 6");
            NetReplicationSystem.PlanDeltaBatch(in replTable, ref baseline, aoi, 6u, spOut, out spN, upOut, out upN, dsOut, out dsN);
            Assert.Equal(1, upN, "Tick 6: 1 update");
            Assert.Equal(5u, upOut[0].DirtyMask, "Multi-tick unacked partial mask == 5u (1u | 4u), NOT 0xFFFF_FFFFu");

            // Suppose packet 6 was lost, tick 7 caps/skips e1, client acks tick 7 -> e1 MUST NOT be falsely acked!
            NetReplicationSystem.AcknowledgeTick(ref baseline, 7u);
            NetReplicationSystem.PlanDeltaBatch(in replTable, ref baseline, aoi, 8u, spOut, out spN, upOut, out upN, dsOut, out dsN);
            Assert.Equal(1, upN, "Packet 6 lost + ack 7 does NOT falsely ack e1 -> resent on tick 8");
            Assert.Equal(5u, upOut[0].DirtyMask, "Resent tick 8 preserves PendingMask == 5u");

            // Client acks tick 8 -> e1 is now acked
            NetReplicationSystem.AcknowledgeTick(ref baseline, 8u);
            NetReplicationSystem.PlanDeltaBatch(in replTable, ref baseline, aoi, 9u, spOut, out spN, upOut, out upN, dsOut, out dsN);
            Assert.Equal(0, upN, "Ack 8 clears e1 pending update");

            // e2 leaves AoI -> Despawn emitted; wire encode & decode roundtrip + Despawns -> Spawns -> Updates order + truncation safety
            NetReplicationSystem.MarkDirty(ref replTable, e1, 2u, tick: 10u);
            NetReplicationSystem.PlanDeltaBatch(in replTable, ref baseline, aoi.Slice(0, 1), 10u, spOut, out spN, upOut, out upN, dsOut, out dsN);
            Assert.Equal(0, spN, "Tick 10: 0 spawns");
            Assert.Equal(1, upN, "Tick 10: 1 update (e1)");
            Assert.Equal(1, dsN, "Tick 10: 1 despawn (e2)");

            // Write & read delta packet with 1 despawn (e2) + 1 spawn (e3) + 1 update (e1)
            NetReplicationSystem.RegisterEntity(ref replTable, e3, new WorldChunkCoord(0, 0), tick: 10u, typeId: 3);
            Span<EntityId> wireSp = stackalloc EntityId[] { e3 };
            byte* deltaBuf = stackalloc byte[256];
            var dw = NetWriter.Create(deltaBuf, 256);
            Assert.True(NetReplicationSystem.WriteDeltaPacket(
                ref dw, serverTick: 10u, ackedClientTick: 12u, in replTable,
                wireSp, upOut.Slice(0, upN), dsOut.Slice(0, dsN),
                null, &WriteDemoSpawn, &WriteDemoUpdate), "WriteDeltaPacket succeeded");

            var demoCtx = new ReplDemoContext();
            var dr = NetReader.Create(deltaBuf, dw.BytesWritten);
            Assert.True(NetReplicationSystem.ReadDeltaPacket(
                ref dr, out uint rSrvTick, out uint rAckTick, out int rSp, out int rUp, out int rDs,
                &demoCtx, &ReadDemoSpawn, &ReadDemoUpdate, &ReadDemoDespawn), "ReadDeltaPacket succeeded");
            Assert.Equal(10u, rSrvTick, "Delta serverTick");
            Assert.Equal(12u, rAckTick, "Delta ackedClientTick");
            Assert.Equal(1, rSp, "1 spawn read");
            Assert.Equal(1, rUp, "1 update read");
            Assert.Equal(1, rDs, "1 despawn read");
            Assert.Equal(1, demoCtx.FirstDespawnSeq, "Wire dispatch order: Despawns first");
            Assert.Equal(2, demoCtx.FirstSpawnSeq, "Wire dispatch order: Spawns second");
            Assert.Equal(3, demoCtx.FirstUpdateSeq, "Wire dispatch order: Updates third");
            Assert.Equal(2u, demoCtx.LastDirtyMask, "Update dirty mask == 2u");
            Assert.Equal(999, demoCtx.LastValue, "Update payload value decoded");
            Assert.True(!dr.HasOverflow && dr.Remaining == 0, "Exact delta packet consumption");

            // Regression: Same-tick generational slot reuse Entity(5:g1) -> Entity(5:g2)!
            // Despawn(5:g1) MUST fire strictly before Spawn(5:g2), leaving Entity(5:g2) alive in naive index-addressed table!
            EntityId slotOld = EntityId.Create(5, 1);
            EntityId slotNew = EntityId.Create(5, 2);
            var reuseTable = NetReplicationSystem.CreateTable(ref arena, maxEntityIndex: 16, denseCapacity: 16);
            var reuseBase = NetReplicationSystem.CreateBaseline(ref arena, maxEntityIndex: 16, maxKnown: 16);
            Assert.True(NetReplicationSystem.RegisterEntity(ref reuseTable, slotOld, new WorldChunkCoord(0, 0), tick: 1u, typeId: 4), "Register Entity(5:g1)");
            Span<EntityId> aoiReuse = stackalloc EntityId[] { slotOld };
            NetReplicationSystem.PlanDeltaBatch(in reuseTable, ref reuseBase, aoiReuse, 1u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: true);
            Assert.Equal(1, spN, "Tick 1 spawns Entity(5:g1)");

            EntityId* clientSlots = stackalloc EntityId[16];
            for (int i = 0; i < 16; i++)
            {
                clientSlots[i] = default;
            }

            clientSlots[5] = slotOld;

            // Replace slot 5 with generation 2 on tick 2
            Assert.True(NetReplicationSystem.UnregisterEntity(ref reuseTable, slotOld), "Unregister Entity(5:g1)");
            Assert.True(NetReplicationSystem.RegisterEntity(ref reuseTable, slotNew, new WorldChunkCoord(0, 0), tick: 2u, typeId: 4), "Register Entity(5:g2)");
            aoiReuse[0] = slotNew;
            NetReplicationSystem.PlanDeltaBatch(in reuseTable, ref reuseBase, aoiReuse, 2u, spOut, out spN, upOut, out upN, dsOut, out dsN, reliableSpawns: true);
            Assert.Equal(1, dsN, "Same-tick reuse emits 1 despawn");
            Assert.True(dsOut[0] == slotOld, "Despawn targets old Entity(5:g1)");
            Assert.Equal(1, spN, "Same-tick reuse emits 1 spawn");
            Assert.True(spOut[0] == slotNew, "Spawn targets new Entity(5:g2)");

            var reuseW = NetWriter.Create(deltaBuf, 256);
            Assert.True(NetReplicationSystem.WriteDeltaPacket(
                ref reuseW, serverTick: 2u, ackedClientTick: 1u, in reuseTable,
                spOut.Slice(0, spN), upOut.Slice(0, upN), dsOut.Slice(0, dsN),
                null, &WriteDemoSpawn, &WriteDemoUpdate), "WriteDeltaPacket same-tick slot reuse");

            var reuseCtx = new ReplDemoContext { ClientSlots = clientSlots, ClientSlotCount = 16 };
            var reuseR = NetReader.Create(deltaBuf, reuseW.BytesWritten);
            Assert.True(NetReplicationSystem.ReadDeltaPacket(
                ref reuseR, out _, out _, out int rReuseSp, out _, out int rReuseDs,
                &reuseCtx, &ReadDemoSpawn, &ReadDemoUpdate, &ReadDemoDespawn), "ReadDeltaPacket same-tick slot reuse");
            Assert.Equal(1, rReuseDs, "Read 1 despawn");
            Assert.Equal(1, rReuseSp, "Read 1 spawn");
            Assert.True(reuseCtx.FirstDespawnSeq > 0 && reuseCtx.FirstDespawnSeq < reuseCtx.FirstSpawnSeq,
                "onDespawn(5:g1) fired strictly BEFORE onSpawn(5:g2)");
            Assert.True(clientSlots[5] == slotNew, "Entity(5:g2) remains alive in client slot 5 after same-tick reuse");

            // Truncated delta packet safely flags HasOverflow without throwing
            var drTrunc = NetReader.Create(deltaBuf, reuseW.BytesWritten - 4);
            Assert.True(!NetReplicationSystem.ReadDeltaPacket(
                ref drTrunc, out _, out _, out _, out _, out _,
                &demoCtx, &ReadDemoSpawn, &ReadDemoUpdate, &ReadDemoDespawn) && drTrunc.HasOverflow,
                "Truncated delta packet rejected with HasOverflow");
        }
        finally
        {
            arena.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after NetWorldSync components test");
    }

    // =========================================================================
    // 7. End-to-End Big-World Client-Server over LoopbackTransportSystem
    // =========================================================================

    private const byte MsgClientInput = 1;
    private const byte MsgServerDelta = 2;
    private const byte MsgChunkStream = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct BwInput
    {
        public sbyte MoveX;
        public sbyte MoveZ;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BwEntity
    {
        public EntityId Id;
        public WorldPosition Pos;
        public FixVec3 Vel;
        public ushort TypeId;
        public byte Active;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BwServerWorld
    {
        public Fix32 ChunkSize;
        public BwEntity* Entities;
        public int MaxEntities;
        public uint Tick;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BwClientWorld
    {
        public Fix32 ChunkSize;
        public EntityId LocalPlayerId;
        public WorldPosition PredictedPos;
        public WorldPosition LastAuthPos;
        public uint LastAuthTick;
        public uint LastServerTick;
        public uint IncomingPacketTick;
        public int KnownEntities;
        public int SubscribedChunks;
        public int ReconcileCount;
        public int FastPathCount;
        public byte HasSpawnedLocal;
        public byte* EntityPresent;
        public EntityId* EntityIds;
        public WorldPosition* EntityPos;
        public int MaxEntities;
    }

    private static bool BwInputEquals(in BwInput a, in BwInput b) => a.MoveX == b.MoveX && a.MoveZ == b.MoveZ;

    private static void WriteBwInput(ref NetWriter w, in BwInput inp)
    {
        w.WriteByte((byte)inp.MoveX);
        w.WriteByte((byte)inp.MoveZ);
    }

    private static void ReadBwInput(ref NetReader r, out BwInput inp)
    {
        inp = new BwInput { MoveX = (sbyte)r.ReadByte(), MoveZ = (sbyte)r.ReadByte() };
    }

    private static bool WorldPosEquals(in WorldPosition a, in WorldPosition b) => a == b;

    private static void StepPlayerPos(void* ctx, ref WorldPosition pos, in BwInput inp, uint tick)
    {
        _ = tick;
        Fix32 chunkSize = *(Fix32*)ctx;
        Fix32 dt = Fix32.FromRatio(1, 64);
        Fix32 speed = Fix32.FromInt(24); // fast enough to cross 64m chunks cleanly in test
        var delta = new FixVec3(Fix32.FromInt(inp.MoveX) * speed * dt, Fix32.Zero, Fix32.FromInt(inp.MoveZ) * speed * dt);
        pos = pos.AddOffset(delta, chunkSize);
    }

    private static void WriteBwEntitySpawn(void* ctx, ref NetWriter w, EntityId eid)
    {
        var srv = (BwServerWorld*)ctx;
        ref BwEntity e = ref srv->Entities[eid.Index];
        w.WriteWorldPosition(in e.Pos);
    }

    private static void WriteBwEntityUpdate(void* ctx, ref NetWriter w, EntityId eid, uint mask)
    {
        var srv = (BwServerWorld*)ctx;
        ref BwEntity e = ref srv->Entities[eid.Index];
        if ((mask & 1u) != 0)
        {
            w.WriteWorldPosition(in e.Pos);
        }
    }

    private static void OnClientSpawn(void* ctx, ref NetReader r, EntityId eid, ushort typeId)
    {
        _ = typeId;
        var cli = (BwClientWorld*)ctx;
        WorldPosition pos = r.ReadWorldPosition();
        if (r.HasOverflow || eid.Index >= (uint)cli->MaxEntities)
        {
            return;
        }

        if (cli->EntityPresent[eid.Index] == 0)
        {
            cli->EntityPresent[eid.Index] = 1;
            cli->KnownEntities++;
        }
        cli->EntityIds[eid.Index] = eid;
        cli->EntityPos[eid.Index] = pos;
        if (eid == cli->LocalPlayerId)
        {
            if (cli->HasSpawnedLocal == 0)
            {
                cli->LastAuthPos = pos;
                cli->LastAuthTick = cli->IncomingPacketTick;
                cli->PredictedPos = pos;
                cli->HasSpawnedLocal = 1;
            }
            else if (SimClockSystem.IsTickAfter(cli->IncomingPacketTick, cli->LastAuthTick))
            {
                cli->LastAuthPos = pos;
                cli->LastAuthTick = cli->IncomingPacketTick;
            }
        }
    }

    private static void OnClientUpdate(void* ctx, ref NetReader r, EntityId eid, uint mask)
    {
        var cli = (BwClientWorld*)ctx;
        if ((mask & 1u) == 0)
        {
            return;
        }

        WorldPosition pos = r.ReadWorldPosition();
        if (r.HasOverflow || eid.Index >= (uint)cli->MaxEntities)
        {
            return;
        }

        if (cli->EntityPresent[eid.Index] != 0 && cli->EntityIds[eid.Index] != eid)
        {
            return;
        }

        if (cli->LastServerTick == 0u || SimClockSystem.IsTickAfterOrEqual(cli->IncomingPacketTick, cli->LastServerTick))
        {
            cli->EntityPos[eid.Index] = pos;
        }

        if (eid == cli->LocalPlayerId && SimClockSystem.IsTickAfter(cli->IncomingPacketTick, cli->LastAuthTick))
        {
            cli->LastAuthPos = pos;
            cli->LastAuthTick = cli->IncomingPacketTick;
        }
    }

    private static void OnClientDespawn(void* ctx, EntityId eid)
    {
        var cli = (BwClientWorld*)ctx;
        if (eid.Index < (uint)cli->MaxEntities &&
            cli->EntityPresent[eid.Index] != 0 &&
            cli->EntityIds[eid.Index] == eid)
        {
            cli->EntityPresent[eid.Index] = 0;
            cli->EntityIds[eid.Index] = default;
            cli->KnownEntities--;
        }
    }

    private static void TestEndToEndBigWorldClientServer()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 256 * 1024, 256 * 1024, 64 * 1024);
        var srvSlab = SimStateSlabSystem.Create(64 * 1024, StringId.Hash("BigWorldSrv").Value);

        try
        {
            Fix32 chunkSize = Fix32.FromInt(64);
            var originChunk = new WorldChunkCoord(1000, -500); // ~64 km from world origin!
            const int MaxEnts = 64;

            // Server simulation state inside SimStateSlab
            BwServerWorld* srv = srvSlab.Arena.Alloc<BwServerWorld>(1, 64);
            srv->ChunkSize = chunkSize;
            srv->MaxEntities = MaxEnts;
            srv->Entities = srvSlab.Arena.Alloc<BwEntity>(MaxEnts, 64);

            var grid = SpatialChunkGridSystem.Create(ref alloc.Persistent, MaxEnts, MaxEnts, maxChunks: 256);
            var replTable = NetReplicationSystem.CreateTable(ref alloc.Persistent, MaxEnts, MaxEnts);

            // Spawn Player A (index 1) + 12 world NPCs scattered across nearby & distant chunks
            EntityId playerA = EntityId.Create(1, 1);
            EntityId playerB = EntityId.Create(2, 1); // joins mid-game at tick 120!

            srv->Entities[1] = new BwEntity
            {
                Id = playerA,
                Pos = new WorldPosition(originChunk, FixVec3.FromFloat(16f, 0f, 16f)),
                TypeId = 1,
                Active = 1,
            };
            SpatialChunkGridSystem.Upsert(ref grid, playerA, originChunk);
            NetReplicationSystem.RegisterEntity(ref replTable, playerA, originChunk, tick: 0u, typeId: 1);

            for (int n = 0; n < 12; n++)
            {
                EntityId npcId = EntityId.Create((uint)(10 + n), 1);
                var c = new WorldChunkCoord(originChunk.X + (n % 6) - 1, originChunk.Z + (n / 6) - 1);
                srv->Entities[10 + n] = new BwEntity
                {
                    Id = npcId,
                    Pos = new WorldPosition(c, FixVec3.FromFloat(8f + n * 2f, 0f, 12f)),
                    Vel = new FixVec3(Fix32.FromInt((n & 1) == 0 ? 4 : -4), Fix32.Zero, Fix32.Zero),
                    TypeId = 2,
                    Active = 1,
                };
                SpatialChunkGridSystem.Upsert(ref grid, npcId, c);
                NetReplicationSystem.RegisterEntity(ref replTable, npcId, c, tick: 0u, typeId: 2);
            }

            // Two Loopback links: Client A (+2% drift) and Client B (mid-game join, -2% drift)
            // Latency=2 ticks (~31ms one-way), Jitter=1 tick, 10% unreliable loss!
            var linkCfgA = new LoopbackSimConfig { OneWayLatencyTicks = 2, JitterTicks = 1, PacketLossPermille = 100, RngSeed = 0xAA11_2233UL };
            var linkCfgB = new LoopbackSimConfig { OneWayLatencyTicks = 2, JitterTicks = 1, PacketLossPermille = 100, RngSeed = 0xBB44_5566UL };
            LoopbackLink* linkA = alloc.Persistent.Alloc<LoopbackLink>(1, 64);
            LoopbackLink* linkB = alloc.Persistent.Alloc<LoopbackLink>(1, 64);
            LoopbackTransportSystem.Init(linkA, ref alloc.Persistent, in linkCfgA, queueCapacity: 256, maxPacketBytes: 1024);
            LoopbackTransportSystem.Init(linkB, ref alloc.Persistent, in linkCfgB, queueCapacity: 256, maxPacketBytes: 1024);

            NetTransportVTable srvToA = LoopbackTransportSystem.GetVTable(&linkA->PeerA);
            NetTransportVTable cliAToSrv = LoopbackTransportSystem.GetVTable(&linkA->PeerB);
            NetTransportVTable srvToB = LoopbackTransportSystem.GetVTable(&linkB->PeerA);
            NetTransportVTable cliBToSrv = LoopbackTransportSystem.GetVTable(&linkB->PeerB);

            // Drain initial connect events
            while (srvToA.TryPoll(out _))
            {
            }
            while (cliAToSrv.TryPoll(out _))
            {
            }
            while (srvToB.TryPoll(out _))
            {
            }
            while (cliBToSrv.TryPoll(out _))
            {
            }

            // Per-client server-side state
            var srvQ_A = NetInputWireSystem.CreateQueue<BwInput>(ref alloc.Persistent, 64);
            var srvQ_B = NetInputWireSystem.CreateQueue<BwInput>(ref alloc.Persistent, 64);
            var srvChunksA = NetChunkStreamSystem.Create(ref alloc.Persistent, loadRadiusChunks: 1, unloadRadiusChunks: 2);
            var srvChunksB = NetChunkStreamSystem.Create(ref alloc.Persistent, loadRadiusChunks: 1, unloadRadiusChunks: 2);
            var srvBaseA = NetReplicationSystem.CreateBaseline(ref alloc.Persistent, MaxEnts, MaxEnts);
            var srvBaseB = NetReplicationSystem.CreateBaseline(ref alloc.Persistent, MaxEnts, MaxEnts);

            // Client A & B states
            BwClientWorld* cliA = alloc.Persistent.Alloc<BwClientWorld>(1, 64);
            cliA->ChunkSize = chunkSize;
            cliA->LocalPlayerId = playerA;
            cliA->MaxEntities = MaxEnts;
            cliA->EntityPresent = alloc.Persistent.Alloc<byte>(MaxEnts, 64);
            cliA->EntityIds = alloc.Persistent.Alloc<EntityId>(MaxEnts, 64);
            cliA->EntityPos = alloc.Persistent.Alloc<WorldPosition>(MaxEnts, 64);

            BwClientWorld* cliB = alloc.Persistent.Alloc<BwClientWorld>(1, 64);
            cliB->ChunkSize = chunkSize;
            cliB->LocalPlayerId = playerB;
            cliB->MaxEntities = MaxEnts;
            cliB->EntityPresent = alloc.Persistent.Alloc<byte>(MaxEnts, 64);
            cliB->EntityIds = alloc.Persistent.Alloc<EntityId>(MaxEnts, 64);
            cliB->EntityPos = alloc.Persistent.Alloc<WorldPosition>(MaxEnts, 64);

            var predA = SimPredictionSystem.Create<BwInput, WorldPosition>(ref alloc.Persistent, 64);
            var predB = SimPredictionSystem.Create<BwInput, WorldPosition>(ref alloc.Persistent, 64);

            float targetLead = SimClockSystem.ComputeTargetLeadTicks(rttMs: 62.5f, jitterMs: 15.6f, tickRate: 64, minMarginTicks: 1.5f);
            uint initialOffset = (uint)(int)(targetLead + 0.5f) + (uint)linkCfgA.OneWayLatencyTicks;
            SimClock clkA = SimClockSystem.Create(64);
            clkA.CurrentTick = initialOffset;
            SimClock clkB = SimClockSystem.Create(64);
            bool clientBJoined = false;

            // Reusable native scratch buffers (zero GC in loop!)
            byte* txBuf = alloc.Persistent.Alloc<byte>(1024, 64);
            BwInput* decInBuf = alloc.Persistent.Alloc<BwInput>(32, 64);
            BwInput* redunInA = alloc.Persistent.Alloc<BwInput>(64, 64);
            BwInput* redunInB = alloc.Persistent.Alloc<BwInput>(64, 64);
            EntityId* aoiBuf = alloc.Persistent.Alloc<EntityId>(64, 64);
            EntityId* spBuf = alloc.Persistent.Alloc<EntityId>(64, 64);
            NetPlannedUpdate* upBuf = alloc.Persistent.Alloc<NetPlannedUpdate>(64, 64);
            EntityId* dsBuf = alloc.Persistent.Alloc<EntityId>(64, 64);
            WorldChunkCoord* entChunkBuf = alloc.Persistent.Alloc<WorldChunkCoord>(32, 64);
            WorldChunkCoord* lvChunkBuf = alloc.Persistent.Alloc<WorldChunkCoord>(32, 64);

            uint lastAckFromA = 0u, lastAckFromB = 0u;
            int totalChunkEntersA = 0, totalChunkLeavesA = 0;

            // Warmup JIT before GC measurement (first 20 ticks)
            long gcBefore = 0;
            const int TotalServerTicks = 360;
            const int WarmupTicks = 20;
            const int MidJoinTick = 120;

            for (int step = 0; step < TotalServerTicks; step++)
            {
                if (step == WarmupTicks)
                {
                    gcBefore = GC.GetAllocatedBytesForCurrentThread();
                }

                srv->Tick++;
                uint sTick = srv->Tick;

                // Mid-game join of Client B at tick 120!
                if (step == MidJoinTick)
                {
                    clientBJoined = true;
                    var spawnB = new WorldPosition(new WorldChunkCoord(originChunk.X + 2, originChunk.Z), FixVec3.FromFloat(10f, 0f, 10f));
                    srv->Entities[2] = new BwEntity { Id = playerB, Pos = spawnB, TypeId = 1, Active = 1 };
                    SpatialChunkGridSystem.Upsert(ref grid, playerB, spawnB.Chunk);
                    NetReplicationSystem.RegisterEntity(ref replTable, playerB, spawnB.Chunk, tick: sTick, typeId: 1);
                    clkB.CurrentTick = unchecked(sTick + initialOffset);
                }

                // 1. Server polls incoming client input packets (unreliable with 10% loss + redundant history!)
                while (srvToA.TryPoll(out NetTransportEvent ev))
                {
                    if (ev.Kind != NetTransportEventKind.PacketReceived)
                    {
                        continue;
                    }

                    var r = NetReader.Create(ev.PayloadPtr, ev.PayloadLength);
                    if (r.ReadByte() == MsgClientInput)
                    {
                        uint ackTick = r.ReadUInt32();
                        if (ackTick != 0u)
                        {
                            NetReplicationSystem.AcknowledgeTick(ref srvBaseA, ackTick);
                            lastAckFromA = ackTick;
                        }
                        if (NetInputWireSystem.ReadRedundantInputs<BwInput>(ref r, new Span<BwInput>(decInBuf, 32), &ReadBwInput, out uint ft, out int cnt))
                        {
                            NetInputWireSystem.Ingest<BwInput>(ref srvQ_A, ft, new ReadOnlySpan<BwInput>(decInBuf, cnt), sTick, targetLead, out _);
                        }
                    }
                }
                if (clientBJoined)
                {
                    while (srvToB.TryPoll(out NetTransportEvent ev))
                    {
                        if (ev.Kind != NetTransportEventKind.PacketReceived)
                        {
                            continue;
                        }

                        var r = NetReader.Create(ev.PayloadPtr, ev.PayloadLength);
                        if (r.ReadByte() == MsgClientInput)
                        {
                            uint ackTick = r.ReadUInt32();
                            if (ackTick != 0u)
                            {
                                NetReplicationSystem.AcknowledgeTick(ref srvBaseB, ackTick);
                                lastAckFromB = ackTick;
                            }
                            if (NetInputWireSystem.ReadRedundantInputs<BwInput>(ref r, new Span<BwInput>(decInBuf, 32), &ReadBwInput, out uint ft, out int cnt))
                            {
                                NetInputWireSystem.Ingest<BwInput>(ref srvQ_B, ft, new ReadOnlySpan<BwInput>(decInBuf, cnt), sTick, targetLead, out _);
                            }
                        }
                    }
                }

                // 2. Server steps authoritative simulation for sTick
                NetInputWireSystem.ConsumeForTick(ref srvQ_A, sTick, out BwInput inA, out _);
                WorldPosition oldPosA = srv->Entities[1].Pos;
                StepPlayerPos(&chunkSize, ref srv->Entities[1].Pos, in inA, sTick);
                if (srv->Entities[1].Pos != oldPosA)
                {
                    SpatialChunkGridSystem.Upsert(ref grid, playerA, srv->Entities[1].Pos.Chunk);
                    NetReplicationSystem.UpdateEntityChunk(ref replTable, playerA, srv->Entities[1].Pos.Chunk);
                    NetReplicationSystem.MarkDirty(ref replTable, playerA, 1u, sTick);
                }

                if (clientBJoined)
                {
                    NetInputWireSystem.ConsumeForTick(ref srvQ_B, sTick, out BwInput inB, out _);
                    WorldPosition oldPosB = srv->Entities[2].Pos;
                    StepPlayerPos(&chunkSize, ref srv->Entities[2].Pos, in inB, sTick);
                    if (srv->Entities[2].Pos != oldPosB)
                    {
                        SpatialChunkGridSystem.Upsert(ref grid, playerB, srv->Entities[2].Pos.Chunk);
                        NetReplicationSystem.UpdateEntityChunk(ref replTable, playerB, srv->Entities[2].Pos.Chunk);
                        NetReplicationSystem.MarkDirty(ref replTable, playerB, 1u, sTick);
                    }
                }

                // Move NPCs deterministically
                for (int n = 0; n < 12; n++)
                {
                    ref BwEntity npc = ref srv->Entities[10 + n];
                    if ((sTick & 1u) == 0u)
                    {
                        npc.Pos = npc.Pos.AddOffset(npc.Vel * Fix32.FromRatio(1, 64), chunkSize);
                        SpatialChunkGridSystem.Upsert(ref grid, npc.Id, npc.Pos.Chunk);
                        NetReplicationSystem.UpdateEntityChunk(ref replTable, npc.Id, npc.Pos.Chunk);
                        NetReplicationSystem.MarkDirty(ref replTable, npc.Id, 1u, sTick);
                    }
                }

                // 3. Server streams chunks & sends AoI delta replication to Client A (and Client B once joined)
                SendServerReplicationToClient(
                    srv, in grid, in replTable, ref srvChunksA, ref srvBaseA, srvToA,
                    srv->Entities[1].Pos.Chunk, sTick, NetInputWireSystem.GetLiveLeadErrorTicks(in srvQ_A, sTick, targetLead), lastAckFromA,
                    txBuf, aoiBuf, spBuf, upBuf, dsBuf, entChunkBuf, lvChunkBuf,
                    ref totalChunkEntersA, ref totalChunkLeavesA);

                if (clientBJoined)
                {
                    int dummyE = 0, dummyL = 0;
                    SendServerReplicationToClient(
                        srv, in grid, in replTable, ref srvChunksB, ref srvBaseB, srvToB,
                        srv->Entities[2].Pos.Chunk, sTick, NetInputWireSystem.GetLiveLeadErrorTicks(in srvQ_B, sTick, targetLead), lastAckFromB,
                        txBuf, aoiBuf, spBuf, upBuf, dsBuf, entChunkBuf, lvChunkBuf,
                        ref dummyE, ref dummyL);
                }

                // 4. Advance simulated network links by 1 server tick
                LoopbackTransportSystem.AdvanceTick(linkA);
                if (clientBJoined)
                {
                    LoopbackTransportSystem.AdvanceTick(linkB);
                }

                // 5. Step Client A (+2% CPU drift) & Client B (-2% CPU drift)
                StepClientFrame(
                    cliA, ref clkA, ref predA, cliAToSrv, &chunkSize,
                    frameDtSec: (1.0 / 64.0) * 1.02, targetLead,
                    moveX: 1, moveZ: (sbyte)((step % 64) < 32 ? 0 : 1),
                    txBuf, redunInA);

                if (clientBJoined)
                {
                    StepClientFrame(
                        cliB, ref clkB, ref predB, cliBToSrv, &chunkSize,
                        frameDtSec: (1.0 / 64.0) * 0.98, targetLead,
                        moveX: 1, moveZ: 0,
                        txBuf, redunInB);
                }
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "End-to-end Big-World client-server hot loop allocates 0 GC bytes");

            // Assertions on converged Big-World state!
            Assert.True(cliA->HasSpawnedLocal != 0, "Client A spawned local player");
            Assert.True(cliB->HasSpawnedLocal != 0, "Mid-game joining Client B spawned local player");
            Assert.True(cliA->SubscribedChunks >= 9, $"Client A holds active chunks ({cliA->SubscribedChunks})");
            Assert.True(cliB->SubscribedChunks >= 9, $"Client B holds active chunks ({cliB->SubscribedChunks})");
            Assert.True(totalChunkEntersA > 9 && totalChunkLeavesA > 0,
                $"Client A walked across borders and streamed chunks (enters={totalChunkEntersA}, leaves={totalChunkLeavesA})");
            Assert.True(srv->Entities[1].Pos.Chunk.X > originChunk.X + 1, "Client A crossed multiple 64m chunks eastward");

            // Clocks converged smoothly under ±2% drift with zero runaway!
            Assert.Equal(0u, clkA.HardSnapCount, "Client A (+2% drift) converged smoothly without hard snaps");
            Assert.Equal(0u, clkB.HardSnapCount, "Client B (-2% drift) converged smoothly without hard snaps");
            Assert.True(clkA.ClockScale < 1.0, $"Client A (+2% fast) dialed down ClockScale ({clkA.ClockScale:F4})");
            Assert.True(clkB.ClockScale > 1.0, $"Client B (-2% slow) dialed up ClockScale ({clkB.ClockScale:F4})");
            Assert.True(cliA->FastPathCount > 50, $"Client A prediction hit zero-resim fast path frequently ({cliA->FastPathCount})");

            // Camera-relative float rebasing ~64km from world origin produces small jitter-free render coordinates!
            Vec3 relA = srv->Entities[1].Pos.ToRenderRelative(in cliA->PredictedPos, chunkSize);
            Assert.True(DetMath.Abs(relA.X) < 10f && DetMath.Abs(relA.Z) < 10f,
                $"Predicted vs server render-relative delta small at 64km from origin: ({relA.X:F2}, {relA.Z:F2})");
        }
        finally
        {
            SimStateSlabSystem.Dispose(ref srvSlab);
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after End-to-End Big-World test");
    }

    private static void SendServerReplicationToClient(
        BwServerWorld* srv,
        in SpatialChunkGrid grid,
        in NetEntityReplicationTable replTable,
        ref NetChunkStreamTracker chunkTracker,
        ref NetClientBaseline baseline,
        NetTransportVTable transport,
        WorldChunkCoord centerChunk,
        uint sTick,
        float leadErrorTicks,
        uint lastAcked,
        byte* txBuf,
        EntityId* aoiBuf,
        EntityId* spBuf,
        NetPlannedUpdate* upBuf,
        EntityId* dsBuf,
        WorldChunkCoord* entChunkBuf,
        WorldChunkCoord* lvChunkBuf,
        ref int totalEnters,
        ref int totalLeaves)
    {
        // Stream chunk Enter/Leave reliably
        NetChunkStreamSystem.UpdateCenter(
            ref chunkTracker, centerChunk,
            new Span<WorldChunkCoord>(entChunkBuf, 32), out int ec,
            new Span<WorldChunkCoord>(lvChunkBuf, 32), out int lc,
            out _);

        if (ec > 0 || lc > 0)
        {
            totalEnters += ec;
            totalLeaves += lc;
            var cw = NetWriter.Create(txBuf, 1024);
            cw.WriteByte(MsgChunkStream);
            cw.WriteVarUInt32((uint)ec);
            for (int i = 0; i < ec; i++)
            {
                cw.WriteWorldChunkCoord(entChunkBuf[i]);
            }

            cw.WriteVarUInt32((uint)lc);
            for (int i = 0; i < lc; i++)
            {
                cw.WriteWorldChunkCoord(lvChunkBuf[i]);
            }

            transport.TrySend(1u, cw.WrittenSpan(), NetDeliveryMode.ReliableOrdered);
        }

        // AoI entity query + delta replication (reliableSpawns: true matches ReliableOrdered spawn/despawn delivery!)
        SpatialChunkGridSystem.QueryRadius(in grid, centerChunk, radiusChunks: 1, new Span<EntityId>(aoiBuf, 64), out int aoiCount);
        NetReplicationSystem.PlanDeltaBatch(
            in replTable, ref baseline, new ReadOnlySpan<EntityId>(aoiBuf, aoiCount), sTick,
            new Span<EntityId>(spBuf, 64), out int spN,
            new Span<NetPlannedUpdate>(upBuf, 64), out int upN,
            new Span<EntityId>(dsBuf, 64), out int dsN,
            resendUnacked: true,
            reliableSpawns: true);

        var dw = NetWriter.Create(txBuf, 1024);
        dw.WriteByte(MsgServerDelta);
        dw.WriteFloat(leadErrorTicks);
        NetReplicationSystem.WriteDeltaPacket(
            ref dw, sTick, lastAcked, in replTable,
            new ReadOnlySpan<EntityId>(spBuf, spN),
            new ReadOnlySpan<NetPlannedUpdate>(upBuf, upN),
            new ReadOnlySpan<EntityId>(dsBuf, dsN),
            srv, &WriteBwEntitySpawn, &WriteBwEntityUpdate);

        // Send spawns/despawns reliably, pure updates unreliably (standard big-world hybrid channel split!)
        NetDeliveryMode mode = (spN > 0 || dsN > 0) ? NetDeliveryMode.ReliableOrdered : NetDeliveryMode.UnreliableSequenced;
        transport.TrySend(1u, dw.WrittenSpan(), mode);
    }

    private static void StepClientFrame(
        BwClientWorld* cli,
        ref SimClock clk,
        ref SimPredictionBuffer<BwInput, WorldPosition> predBuf,
        NetTransportVTable transport,
        Fix32* chunkSizePtr,
        double frameDtSec,
        float targetLead,
        sbyte moveX,
        sbyte moveZ,
        byte* txBuf,
        BwInput* redunBuf)
    {
        // 1. Poll server packets (chunk stream + delta replication + clock feedback)
        while (transport.TryPoll(out NetTransportEvent ev))
        {
            if (ev.Kind != NetTransportEventKind.PacketReceived)
            {
                continue;
            }

            var r = NetReader.Create(ev.PayloadPtr, ev.PayloadLength);
            byte tag = r.ReadByte();
            if (tag == MsgChunkStream)
            {
                uint ec = r.ReadVarUInt32();
                for (uint i = 0; i < ec; i++)
                {
                    _ = r.ReadWorldChunkCoord();
                }

                uint lc = r.ReadVarUInt32();
                for (uint i = 0; i < lc; i++)
                {
                    _ = r.ReadWorldChunkCoord();
                }

                if (!r.HasOverflow)
                {
                    cli->SubscribedChunks += (int)ec - (int)lc;
                }
            }
            else if (tag == MsgServerDelta)
            {
                float leadErr = r.ReadFloat();
                uint prevAuthTick = cli->LastAuthTick;
                int peekPos = r.Position;
                uint peekSrvTick = r.ReadUInt32();
                r.Position = peekPos;
                cli->IncomingPacketTick = peekSrvTick;

                if (NetReplicationSystem.ReadDeltaPacket(
                    ref r, out uint srvTick, out _, out _, out _, out _,
                    cli, &OnClientSpawn, &OnClientUpdate, &OnClientDespawn))
                {
                    if (cli->LastServerTick == 0u || SimClockSystem.IsTickAfter(srvTick, cli->LastServerTick))
                    {
                        cli->LastServerTick = srvTick;
                        SimClockSystem.OnServerClockFeedback(ref clk, leadErr, srvTick, targetLead, out _);
                    }

                    if (cli->HasSpawnedLocal != 0 && cli->LastAuthTick != prevAuthTick)
                    {
                        if (SimPredictionSystem.Reconcile(
                            ref predBuf, cli->LastAuthTick, in cli->LastAuthPos, clk.CurrentTick,
                            chunkSizePtr, &WorldPosEquals, &StepPlayerPos,
                            out WorldPosition reconciled, out int resims, out bool hadMismatch))
                        {
                            cli->PredictedPos = reconciled;
                            if (hadMismatch)
                            {
                                cli->ReconcileCount++;
                            }
                            else
                            {
                                cli->FastPathCount++;
                            }

                            _ = resims;
                        }
                        else
                        {
                            // First spawn or out-of-window: snap cleanly
                            cli->PredictedPos = cli->LastAuthPos;
                        }
                    }
                }
            }
        }

        // 2. Step fixed client ticks with time-dilated clock + record predictions + send redundant UDP inputs
        Span<BwInput> sendSlice = stackalloc BwInput[8];
        int ticks = SimClockSystem.ConsumeTicks(ref clk, frameDtSec);
        for (int i = 0; i < ticks; i++)
        {
            uint tick = SimClockSystem.GetSubstepTick(clk.CurrentTick, ticks, i);
            var inp = new BwInput { MoveX = moveX, MoveZ = moveZ };
            if (cli->HasSpawnedLocal != 0)
            {
                StepPlayerPos(chunkSizePtr, ref cli->PredictedPos, in inp, tick);
                SimPredictionSystem.Record(ref predBuf, tick, in inp, in cli->PredictedPos);
            }
            redunBuf[tick & 63u] = inp;

            // Pack up to 8 redundant consecutive inputs [tick - 7 .. tick]
            int window = tick >= 7u ? 8 : (int)tick + 1;
            uint firstTick = unchecked(tick - (uint)(window - 1));
            for (int k = 0; k < window; k++)
            {
                sendSlice[k] = redunBuf[unchecked(firstTick + (uint)k) & 63u];
            }

            var iw = NetWriter.Create(txBuf, 1024);
            iw.WriteByte(MsgClientInput);
            iw.WriteUInt32(cli->LastServerTick);
            NetInputWireSystem.WriteRedundantInputs<BwInput>(ref iw, firstTick, sendSlice.Slice(0, window), &BwInputEquals, &WriteBwInput);
            transport.TrySend(0u, iw.WrittenSpan(), NetDeliveryMode.Unreliable);
        }
    }

    // =========================================================================
    // 8. FloatingOriginTracker & EngineWorldSystem.ShiftRenderOrigin
    // =========================================================================

    private static void TestFloatingOriginAndEngineWorldShift()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 256 * 1024, 512 * 1024, 64 * 1024);
        var bundleArena = LinearArena.Create(256 * 1024);
        string logDir = Path.Combine(Path.GetTempPath(), "bring_fo_log_" + Guid.NewGuid().ToString("N"));
        LogState* log = alloc.Persistent.Alloc<LogState>(1, 64);
        bool logStarted = false;

        try
        {
            LogSystem.Start(
                log, ref alloc.Persistent,
                appName: "FloatingOriginTest",
                defaultFileName: "fo.log",
                minLevel: LogLevel.Info,
                directoryOverride: logDir,
                hookExceptions: false);
            logStarted = true;

            // --- Part A: FloatingOriginTracker validation, auto-anchor, CreateAt, SnapOrigin, ToRender/ToWorld ---
            bool threwZero = false;
            try
            {
                _ = FloatingOriginSystem.Create(Fix32.Zero);
            }
            catch (ArgumentOutOfRangeException) { threwZero = true; }
            Assert.True(threwZero, "Create rejects chunkSize == 0");

            bool threwNeg = false;
            try
            {
                _ = FloatingOriginSystem.CreateAt(Fix32.FromInt(-4), WorldChunkCoord.Zero);
            }
            catch (ArgumentOutOfRangeException) { threwNeg = true; }
            Assert.True(threwNeg, "CreateAt rejects negative chunkSize");

            // Uninitialized default tracker safely no-ops in TryUpdateOrigin
            FloatingOriginTracker zeroTracker = default;
            Assert.True(!FloatingOriginSystem.TryUpdateOrigin(ref zeroTracker, new WorldChunkCoord(10, 10), out Vec3 zeroShift), "Zero tracker TryUpdateOrigin no-op");
            Assert.Equal(Vec3.Zero, zeroShift, "Zero tracker renderShift == Zero");

            // Clamped threshold (< 1 -> 1) and Create() uninitialized first-call adoption
            Fix32 chunkSize = Fix32.FromInt(64);
            FloatingOriginTracker clamped = FloatingOriginSystem.Create(chunkSize, shiftThresholdChunks: 0);
            Assert.Equal(1, clamped.ShiftThresholdChunks, "ShiftThresholdChunks clamped to >= 1");
            Assert.Equal((byte)0, clamped.Initialized, "Create starts with Initialized == 0");

            FloatingOriginTracker tracker = FloatingOriginSystem.Create(chunkSize, shiftThresholdChunks: 4);
            bool firstShifted = FloatingOriginSystem.TryUpdateOrigin(ref tracker, new WorldChunkCoord(1000, -500), out Vec3 shift0, log);
            Assert.True(!firstShifted, "First TryUpdateOrigin on Create() silently adopts focusChunk");
            Assert.Equal(Vec3.Zero, shift0, "First TryUpdateOrigin renderShift == Zero");
            Assert.Equal(new WorldChunkCoord(1000, -500), tracker.OriginChunk, "OriginChunk adopted");
            Assert.Equal((byte)1, tracker.Initialized, "Initialized set to 1");
            Assert.Equal(0u, tracker.ShiftCount, "ShiftCount stays 0 on initial adopt");

            // Chebyshev distance 3 (< 4): no shift
            Assert.True(!FloatingOriginSystem.TryUpdateOrigin(ref tracker, new WorldChunkCoord(1003, -497), out Vec3 shiftWithin, log), "Distance 3 does not shift");
            Assert.Equal(Vec3.Zero, shiftWithin, "Within-threshold renderShift == Zero");
            Assert.Equal(0u, tracker.ShiftCount, "ShiftCount stays 0 within threshold");

            // Verify ToRenderPosition invariance across shift: renderBefore + renderShift == renderAfter
            WorldPosition probeWorld = new WorldPosition(
                new WorldChunkCoord(1005, -494),
                FixVec3.FromFloat(12.25f, 3.5f, 45.75f));
            Vec3 renderBefore = FloatingOriginSystem.ToRenderPosition(in tracker, in probeWorld);

            // Chebyshev distance 4 (>= 4): shifts by (1000 - 1004)*64 = -256, (-500 - (-496))*64 = -256
            Assert.True(FloatingOriginSystem.TryUpdateOrigin(ref tracker, new WorldChunkCoord(1004, -496), out Vec3 shift1, log), "Distance 4 triggers shift");
            Assert.Near(-256f, shift1.X, 1e-4f, "Shift X == -256");
            Assert.Near(0f, shift1.Y, 1e-4f, "Shift Y == 0");
            Assert.Near(-256f, shift1.Z, 1e-4f, "Shift Z == -256");
            Assert.Equal(new WorldChunkCoord(1004, -496), tracker.OriginChunk, "OriginChunk updated");
            Assert.Equal(1u, tracker.ShiftCount, "ShiftCount incremented to 1");

            Vec3 renderAfter = FloatingOriginSystem.ToRenderPosition(in tracker, in probeWorld);
            Assert.Near(renderBefore.X + shift1.X, renderAfter.X, 1e-4f, "ToRenderPosition X shift invariance");
            Assert.Near(renderBefore.Y + shift1.Y, renderAfter.Y, 1e-4f, "ToRenderPosition Y shift invariance");
            Assert.Near(renderBefore.Z + shift1.Z, renderAfter.Z, 1e-4f, "ToRenderPosition Z shift invariance");

            // CreateAt starts initialized even for WorldChunkCoord.Zero, so first TryUpdateOrigin shifts immediately
            FloatingOriginTracker anchoredZero = FloatingOriginSystem.CreateAt(chunkSize, WorldChunkCoord.Zero, shiftThresholdChunks: 4);
            Assert.Equal((byte)1, anchoredZero.Initialized, "CreateAt starts Initialized == 1");
            Assert.True(FloatingOriginSystem.TryUpdateOrigin(ref anchoredZero, new WorldChunkCoord(4, 0), out Vec3 ancShift), "CreateAt(Zero) shifts on first update >= threshold");
            Assert.Near(-256f, ancShift.X, 1e-4f, "CreateAt(Zero) shift X == -256");
            Assert.Equal(1u, anchoredZero.ShiftCount, "CreateAt(Zero) ShiftCount == 1");

            // SnapOrigin updates OriginChunk & Initialized without bumping ShiftCount
            FloatingOriginSystem.SnapOrigin(ref anchoredZero, new WorldChunkCoord(-777, 888));
            Assert.Equal(new WorldChunkCoord(-777, 888), anchoredZero.OriginChunk, "SnapOrigin OriginChunk");
            Assert.Equal(1u, anchoredZero.ShiftCount, "SnapOrigin preserves ShiftCount");

            // ToWorldPosition roundtrip (positive, negative, fractional, distant chunks, and NaN/Inf/overflow guards)
            WorldPosition[] roundtripCases =
            {
                new WorldPosition(new WorldChunkCoord(1004, -496), FixVec3.FromFloat(0f, 0f, 0f)),
                new WorldPosition(new WorldChunkCoord(1006, -499), FixVec3.FromFloat(19.5f, -12.25f, 63.75f)),
                new WorldPosition(new WorldChunkCoord(1000, -492), FixVec3.FromFloat(0.125f, 150.5f, 32.0f)),
            };
            for (int c = 0; c < roundtripCases.Length; c++)
            {
                Vec3 rPos = FloatingOriginSystem.ToRenderPosition(in tracker, in roundtripCases[c]);
                WorldPosition back = FloatingOriginSystem.ToWorldPosition(in tracker, rPos);
                Assert.Equal(roundtripCases[c].Chunk, back.Chunk, $"ToWorldPosition roundtrip Chunk[{c}]");
                Assert.Near(roundtripCases[c].LocalPos.X.ToFloat(), back.LocalPos.X.ToFloat(), 1e-3f, $"Roundtrip LocalX[{c}]");
                Assert.Near(roundtripCases[c].LocalPos.Y.ToFloat(), back.LocalPos.Y.ToFloat(), 1e-3f, $"Roundtrip LocalY[{c}]");
                Assert.Near(roundtripCases[c].LocalPos.Z.ToFloat(), back.LocalPos.Z.ToFloat(), 1e-3f, $"Roundtrip LocalZ[{c}]");
            }

            // Tiny negative render coordinate folds cleanly into [0, chunkSize) without LocalPos == chunkSize
            WorldPosition tinyNeg = FloatingOriginSystem.ToWorldPosition(in tracker, new Vec3(-1e-20f, 0f, -0.25f));
            Assert.True(tinyNeg.LocalPos.X.Raw >= 0 && tinyNeg.LocalPos.X.Raw < chunkSize.Raw, "Tiny negative X normalized in [0, chunkSize)");
            Assert.Equal(tracker.OriginChunk.X, tinyNeg.Chunk.X, "Tiny negative -1e-20 rounds back to OriginChunk.X");
            Assert.Equal(tracker.OriginChunk.Z - 1, tinyNeg.Chunk.Z, "Negative -0.25 steps to OriginChunk.Z - 1");
            Assert.Near(63.75f, tinyNeg.LocalPos.Z.ToFloat(), 1e-3f, "Negative -0.25 LocalZ == 63.75");

            // NaN / +/-Infinity / extreme float saturation guards
            WorldPosition nanPos = FloatingOriginSystem.ToWorldPosition(in tracker, new Vec3(float.NaN, float.NaN, float.NaN));
            Assert.Equal(tracker.OriginChunk, nanPos.Chunk, "NaN stays at OriginChunk");
            Assert.Equal(FixVec3.Zero, nanPos.LocalPos, "NaN LocalPos == Zero");

            WorldPosition posInf = FloatingOriginSystem.ToWorldPosition(in tracker, new Vec3(float.PositiveInfinity, float.PositiveInfinity, 1e30f));
            Assert.Equal(int.MaxValue, posInf.Chunk.X, "+Inf X saturates to int.MaxValue");
            Assert.Equal(int.MaxValue, posInf.Chunk.Z, "1e30 Z saturates to int.MaxValue");
            Assert.Equal(chunkSize.Raw - 1, posInf.LocalPos.X.Raw, "+Inf X local < chunkSize");
            Assert.Equal(Fix32.MaxValue.Raw, posInf.LocalPos.Y.Raw, "+Inf Y saturates to Fix32.MaxValue");

            WorldPosition negInf = FloatingOriginSystem.ToWorldPosition(in tracker, new Vec3(float.NegativeInfinity, float.NegativeInfinity, -1e30f));
            Assert.Equal(int.MinValue, negInf.Chunk.X, "-Inf X saturates to int.MinValue");
            Assert.Equal(int.MinValue, negInf.Chunk.Z, "-1e30 Z saturates to int.MinValue");
            Assert.Equal(0, negInf.LocalPos.X.Raw, "-Inf X local == 0");
            Assert.Equal(Fix32.MinValue.Raw, negInf.LocalPos.Y.Raw, "-Inf Y saturates to Fix32.MinValue");

            // Verify log message was flushed for the shift (open with FileShare.ReadWrite on Windows while LogSystem holds file open)
            LogSystem.Flush(log);
            string logText;
            using (var fs = new FileStream(LogSystem.GetFilePath(log), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
            {
                logText = sr.ReadToEnd();
            }

            Assert.True(logText.Contains("[FloatingOrigin] Shift #1"), "LogSystem recorded [FloatingOrigin] Shift #1");

            // --- Part B: EngineWorldSystem.ShiftRenderOrigin across ALL 7 subsystems + SceneLighting ---
            // default(EngineWorld) must safely no-op, return 0, and leave tempArena.Offset untouched
            EngineWorld defaultWorld = default;
            nuint scratchBeforeDefault = alloc.Scratch.Offset;
            Assert.Equal(0, EngineWorldSystem.ShiftRenderOrigin(ref defaultWorld, new Vec3(-256f, 0f, -256f), ref alloc.Scratch),
                "default(EngineWorld) ShiftRenderOrigin safely returns 0");
            Assert.Equal(scratchBeforeDefault, alloc.Scratch.Offset, "tempArena.Offset untouched on default(EngineWorld)");

            var world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 256, maxParticles: 512, maxRig2DAssets: 8, maxRig2DInstances: 16);
            SceneLighting lighting = SceneLighting.Default;
            lighting.ShadowCenter = new Vec3(300f, 5f, 400f);
            lighting.SetPointLight(0, new Vec3(310f, 3f, 390f), radius: 12f, ColorF.Gold, intensity: 2f);
            lighting.SetPointLight(1, new Vec3(50f, 1f, 50f), radius: 0f, ColorF.Red, intensity: 0f); // Inactive (W == 0)
            lighting.SetPointLight(2, new Vec3(280f, 4f, 420f), radius: 20f, ColorF.Cyan, intensity: 1.5f);
            // Slot 3 remains default (0,0,0,0) -> inactive

            // 1. World transform hierarchy: rotated & scaled root -> child -> grandchild + pure gameplay container
            EntityId worldRoot = EntitySystem.Spawn(ref world.Entities);
            EntityId worldChild = EntitySystem.Spawn(ref world.Entities);
            EntityId worldGrandchild = EntitySystem.Spawn(ref world.Entities);
            EntityId gameplayContainer = EntitySystem.Spawn(ref world.Entities);

            Quat rootRot = Quat.FromAxisAngle(Vec3.Up, DetMath.HalfPi);
            Vec3 rootScale = new Vec3(2f, 1f, 2f);
            TransformSystem.Add(ref world.Transforms, worldRoot, new Vec3(300f, 2f, 400f), rootRot, rootScale);
            TransformSystem.Add(ref world.Transforms, worldChild, new Vec3(3f, 1f, 0f), Quat.Identity, Vec3.One, worldRoot);
            TransformSystem.Add(ref world.Transforms, worldGrandchild, new Vec3(0f, 0.5f, 4f), Quat.Identity, Vec3.One, worldChild);
            TransformSystem.Add(ref world.Transforms, gameplayContainer, new Vec3(315f, 0f, 385f));
            RenderComponentSystem.AddMeshRenderer(ref world.RenderComponents, worldRoot, MeshHandle.Invalid, MaterialHandle.Invalid, layerMask: 1u);

            // 2. UI HUD hierarchy (bit 31): UI root has NO component of its own; UI sprite/text sit on child!
            EntityId uiRoot = EntitySystem.Spawn(ref world.Entities);
            EntityId uiChild = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, uiRoot, new Vec3(120f, 80f, 0f));
            TransformSystem.Add(ref world.Transforms, uiChild, new Vec3(20f, 10f, 0f), Quat.Identity, Vec3.One, uiRoot);
            var uiSpriteData = new SpriteData { Entity = uiChild, Size = new Vec2(100f, 40f), Color = ColorF.White, LayerMask = 1u << 31, Visible = 1 };
            RenderComponentSystem.AddSprite(ref world.RenderComponents, in uiSpriteData);
            var uiTextData = RenderComponentSystem.DefaultHudText(uiChild, FontHandle.Invalid, "HP 100");
            RenderComponentSystem.AddText(ref world.RenderComponents, in uiTextData);

            // 3. Built-in ProfilerOverlay (bit 30) — MUST remain completely untouched
            ProfilerOverlay profilerOv = ProfilerOverlaySystem.Create(ref world, FontHandle.Invalid, TextureHandle.Invalid, 1280f, 720f);

            // 4. Cameras: damped FollowTarget world camera, manual world camera, and ortho UI camera (bit 31)
            CameraHandle followCamH = CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(300f, 12f, 415f), new Vec3(300f, 2f, 400f));
            CameraData* followCam = CameraSystem.TryGetPtr(in world.Cameras, followCamH);
            followCam->Mode = CameraMode.FollowTarget;
            followCam->TargetEntity = worldRoot;
            followCam->FollowOffset = new Vec3(0f, 10f, 15f);
            followCam->LookOffset = Vec3.Zero;
            followCam->FollowDamping = 8f;

            CameraHandle manualWorldCamH = CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(310f, 8f, 410f), new Vec3(300f, 2f, 400f));
            CameraHandle uiCamH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);

            // TargetEntity classification (a): empty gameplay root with bit-31 UI child tracked by world FollowTarget camera
            EntityId fpsPlayerRoot = EntitySystem.Spawn(ref world.Entities);
            EntityId fpsHudChild = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, fpsPlayerRoot, new Vec3(308f, 1.8f, 405f));
            TransformSystem.Add(ref world.Transforms, fpsHudChild, new Vec3(0.5f, 0.2f, 0f), Quat.Identity, Vec3.One, fpsPlayerRoot);
            RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData { Entity = fpsHudChild, Size = new Vec2(32f, 16f), Color = ColorF.White, LayerMask = 1u << 31, Visible = 1 });

            CameraHandle fpsFollowCamH = CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(308f, 3.8f, 415f), new Vec3(308f, 1.8f, 405f));
            CameraData* fpsFollowCam = CameraSystem.TryGetPtr(in world.Cameras, fpsFollowCamH);
            fpsFollowCam->Mode = CameraMode.FollowTarget;
            fpsFollowCam->TargetEntity = fpsPlayerRoot;
            fpsFollowCam->FollowOffset = new Vec3(0f, 2f, 10f);
            fpsFollowCam->LookOffset = Vec3.Zero;
            fpsFollowCam->FollowDamping = 8f;

            // TargetEntity classification (b): component-less UI anchor tracked by bit-31 UI FollowTarget camera
            EntityId uiFollowAnchor = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, uiFollowAnchor, new Vec3(320f, 180f, 0f));

            CameraHandle uiFollowCamH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
            CameraData* uiFollowCam = CameraSystem.TryGetPtr(in world.Cameras, uiFollowCamH);
            uiFollowCam->Mode = CameraMode.FollowTarget;
            uiFollowCam->TargetEntity = uiFollowAnchor;
            uiFollowCam->FollowOffset = new Vec3(0f, 0f, 10f);
            uiFollowCam->LookOffset = Vec3.Zero;
            uiFollowCam->FollowDamping = 8f;
            uiFollowCam->Position = new Vec3(320f, 180f, 10f);
            uiFollowCam->LookTarget = new Vec3(320f, 180f, 0f);

            // 5. Particles: WorldSpace==1, WorldSpace==0 following worldRoot, disabled emitter w/ live fading particles, and UI layer emitter (bit 31)
            ParticleEmitterData wsCfg = ParticleSystem.DefaultEmitter(new Vec3(305f, 1f, 395f), seed: 101);
            wsCfg.WorldSpace = 1;
            wsCfg.EmitRate = 0f;
            wsCfg.Gravity = Vec3.Zero;
            wsCfg.Drag = 0f;
            wsCfg.Turbulence = 0f;
            wsCfg.SpeedMin = 0f;
            wsCfg.SpeedMax = 0f;
            wsCfg.Shape = ParticleShape.Point;
            wsCfg.LifetimeMin = 10f;
            wsCfg.LifetimeMax = 10f;
            EmitterHandle wsEmH = ParticleSystem.CreateEmitter(ref world.Particles, in wsCfg);
            ParticleSystem.Burst(ref world.Particles, wsEmH, 4);

            ParticleEmitterData lsCfg = wsCfg;
            lsCfg.WorldSpace = 0;
            lsCfg.FollowEntity = worldRoot;
            lsCfg.Position = new Vec3(300f, 2f, 400f);
            lsCfg.Rng = DetRng.Create(202);
            EmitterHandle lsEmH = ParticleSystem.CreateEmitter(ref world.Particles, in lsCfg);
            ParticleSystem.Burst(ref world.Particles, lsEmH, 4);

            ParticleEmitterData disabledEmCfg = wsCfg;
            disabledEmCfg.WorldSpace = 1;
            disabledEmCfg.Position = new Vec3(307f, 1.5f, 397f);
            disabledEmCfg.Rng = DetRng.Create(404);
            EmitterHandle disabledEmH = ParticleSystem.CreateEmitter(ref world.Particles, in disabledEmCfg);
            ParticleSystem.Burst(ref world.Particles, disabledEmH, 3);

            ParticleEmitterData uiEmCfg = wsCfg;
            uiEmCfg.LayerMask = 1u << 31;
            uiEmCfg.Position = new Vec3(640f, 360f, 0f);
            uiEmCfg.Rng = DetRng.Create(303);
            EmitterHandle uiEmH = ParticleSystem.CreateEmitter(ref world.Particles, in uiEmCfg);
            ParticleSystem.Burst(ref world.Particles, uiEmH, 2);

            // 6. Rig2D: world rig (LayerMask=1u) + UI rig (LayerMask=1u<<31), both with spring (zero wind/grav) & world IK target
            const string RigJson = """
            {
              "name": "fo_rig",
              "pixelsPerUnit": 100,
              "bones": [
                { "name": "root", "x": 0, "y": 0 },
                { "name": "cape", "parent": "root", "x": 0, "y": 50, "rotation": -90, "length": 60 },
                { "name": "hand_target", "parent": "root", "x": 40, "y": 20 }
              ],
              "slots": [],
              "skins": { "default": {} },
              "constraints": {
                "spring": [
                  { "name": "cape_sp", "order": 0, "bone": "cape", "inertia": 1.0, "strength": 50, "damping": 4, "mass": 1.0, "gravity": 0, "wind": 0, "maxAngle": 45, "mix": 1.0, "rotateScale": 1.0 }
                ]
              }
            }
            """;
            byte[] rigBytes = Rig2DCompiler.CompileFromJsonBytes(Encoding.UTF8.GetBytes(RigJson));
            Rig2DAssetHandle rigAssetH = Rig2DLoader.LoadFromMemory(rigBytes, ref bundleArena, ref world.Rigs, BundleId.Create(1, 1));

            EntityId worldRigEntity = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, worldRigEntity, new Vec3(302f, 0f, 398f));
            Rig2DInstanceHandle worldRigH = Rig2DSystem.AddInstance(ref world.Rigs, worldRigEntity, rigAssetH, layerMask: 1u);
            Rig2DSystem.SetIkTargetWorld(ref world.Rigs, worldRigH, "hand_target", in world.Transforms, new Vec3(303.5f, 1.25f, 398f));

            EntityId uiRigEntity = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, uiRigEntity, new Vec3(200f, 150f, 0f));
            Rig2DInstanceHandle uiRigH = Rig2DSystem.AddInstance(ref world.Rigs, uiRigEntity, rigAssetH, layerMask: 1u << 31);
            Rig2DSystem.SetIkTargetWorld(ref world.Rigs, uiRigH, "hand_target", in world.Transforms, new Vec3(201f, 151f, 0f));

            // 7. Tweens: world root (+ sequence-chained successor), delayed world root, world child (local!), UI root, world camera, UI camera
            EntityId tweenedWorldRoot = EntitySystem.Spawn(ref world.Entities);
            EntityId tweenedChild = EntitySystem.Spawn(ref world.Entities);
            EntityId tweenedUiRoot = EntitySystem.Spawn(ref world.Entities);
            EntityId delayedTweenRoot = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, tweenedWorldRoot, new Vec3(300f, 0f, 400f));
            TransformSystem.Add(ref world.Transforms, tweenedChild, new Vec3(1f, 0f, 0f), Quat.Identity, Vec3.One, tweenedWorldRoot);
            TransformSystem.Add(ref world.Transforms, tweenedUiRoot, new Vec3(50f, 60f, 0f));
            TransformSystem.Add(ref world.Transforms, delayedTweenRoot, new Vec3(300f, 0f, 400f));
            RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData { Entity = tweenedUiRoot, Size = new Vec2(32f, 32f), Color = ColorF.White, LayerMask = 1u << 31, Visible = 1 });

            TweenHandle twWorldRoot = TweenSystem.TweenTransformPos(ref world.Tweens, tweenedWorldRoot, new Vec3(300f, 0f, 400f), new Vec3(310f, 0f, 400f), duration: 1.0f, ease: EaseType.Linear);
            TweenHandle twChainedWorldRoot = TweenSystem.TweenTransformPos(ref world.Tweens, tweenedWorldRoot, new Vec3(310f, 0f, 400f), new Vec3(330f, 0f, 400f), duration: 0.5f, ease: EaseType.Linear);
            TweenSystem.Chain(ref world.Tweens, twWorldRoot, twChainedWorldRoot);
            TweenHandle twDelayedWorldRoot = TweenSystem.TweenTransformPos(ref world.Tweens, delayedTweenRoot, new Vec3(300f, 0f, 400f), new Vec3(320f, 0f, 400f), duration: 0.5f, ease: EaseType.Linear, delay: 0.75f);
            TweenHandle twChild = TweenSystem.TweenTransformPos(ref world.Tweens, tweenedChild, new Vec3(1f, 0f, 0f), new Vec3(5f, 0f, 0f), duration: 1.0f, ease: EaseType.Linear);
            TweenHandle twUiRoot = TweenSystem.TweenTransformPos(ref world.Tweens, tweenedUiRoot, new Vec3(50f, 60f, 0f), new Vec3(150f, 60f, 0f), duration: 1.0f, ease: EaseType.Linear);
            TweenHandle twWorldCam = TweenSystem.CameraPosition(ref world.Tweens, manualWorldCamH, new Vec3(310f, 8f, 410f), new Vec3(320f, 8f, 410f), duration: 1.0f, ease: EaseType.Linear);
            TweenHandle twUiCam = TweenSystem.CameraPosition(ref world.Tweens, uiCamH, new Vec3(640f, 360f, 10f), new Vec3(650f, 360f, 10f), duration: 1.0f, ease: EaseType.Linear);

            // Propagate & settle initial state (step twice so Rig2D spring initializes and particles spawn)
            alloc.BeginFrame();
            TransformSystem.PropagateHierarchy(ref world.Transforms);
            Rig2DSystem.StepAll(ref world.Rigs, in world.Transforms, 1f / 60f, ref alloc.Frame, ref alloc.Scratch);
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);

            alloc.BeginFrame();
            TweenSystem.StepAll(ref world.Tweens, ref world.Transforms, ref world.Cameras, ref world.RenderComponents, 0.5f);
            TransformSystem.PropagateHierarchy(ref world.Transforms);
            Rig2DSystem.StepAll(ref world.Rigs, in world.Transforms, 1f / 60f, ref alloc.Frame, ref alloc.Scratch);
            ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);

            // Disable world emitter AFTER its 3 burst particles are alive -> live fading particles must still shift
            ParticleSystem.TryGetEmitter(in world.Particles, disabledEmH)->Enabled = 0;

            // Capture pre-shift snapshots
            Vec3 preChildLocal = world.Transforms.LocalPosition[TransformSystem.GetDenseIndex(in world.Transforms, worldChild)];
            Vec3 preChildWorld = TransformSystem.GetWorldPosition(in world.Transforms, worldChild);
            Vec3 preGrandchildWorld = TransformSystem.GetWorldPosition(in world.Transforms, worldGrandchild);
            Vec3 preUiRootWorld = TransformSystem.GetWorldPosition(in world.Transforms, uiRoot);
            Vec3 preUiChildWorld = TransformSystem.GetWorldPosition(in world.Transforms, uiChild);
            Vec3 preProfBgPos = TransformSystem.GetWorldPosition(in world.Transforms, profilerOv.BgEntity);
            Vec3 preProfCamPos = CameraSystem.TryGetPtr(in world.Cameras, profilerOv.Camera)->Position;
            Vec3 preUiCamPos = CameraSystem.TryGetPtr(in world.Cameras, uiCamH)->Position;
            Vec3 preFollowCamPos = CameraSystem.TryGetPtr(in world.Cameras, followCamH)->Position;
            Vec3 preFollowCamTarget = CameraSystem.TryGetPtr(in world.Cameras, followCamH)->LookTarget;
            Vec3 preFpsRootWorld = TransformSystem.GetWorldPosition(in world.Transforms, fpsPlayerRoot);
            Vec3 preFpsHudLocal = world.Transforms.LocalPosition[TransformSystem.GetDenseIndex(in world.Transforms, fpsHudChild)];
            Vec3 preFpsHudWorld = TransformSystem.GetWorldPosition(in world.Transforms, fpsHudChild);
            Vec3 preFpsCamPos = CameraSystem.TryGetPtr(in world.Cameras, fpsFollowCamH)->Position;
            Vec3 preUiFollowAnchorWorld = TransformSystem.GetWorldPosition(in world.Transforms, uiFollowAnchor);
            Vec3 preUiFollowCamPos = CameraSystem.TryGetPtr(in world.Cameras, uiFollowCamH)->Position;

            bool projOkBefore = CameraSystem.WorldToScreen(in *CameraSystem.TryGetPtr(in world.Cameras, followCamH), preGrandchildWorld, 1280f, 720f, out Vec3 preScreenProj);
            Assert.True(projOkBefore, "Pre-shift WorldToScreen valid");

            Rig2DAssetData* rigAssetPtr = Rig2DSystem.TryGetAsset(in world.Rigs, rigAssetH);
            int handBoneIdx = Rig2DSystem.FindBoneIndex(rigAssetPtr, "hand_target");
            Assert.True(handBoneIdx >= 0, "hand_target bone index valid");

            Rig2DInstanceData* wRigPre = Rig2DSystem.TryGetInstance(in world.Rigs, worldRigH);
            Rig2DAffine2D preHandTargetBone = world.Rigs.BoneWorld[wRigPre->BoneSliceStart + handBoneIdx];
            Assert.True(Rig2DSystem.TryGetBoneWorldPose(in world.Rigs, worldRigH, "hand_target", in world.Transforms, out Vec3 preHandWorld, out _, out _), "Pre-shift hand_target world pose");
            Rig2DInstanceData* uiRigPre = Rig2DSystem.TryGetInstance(in world.Rigs, uiRigH);
            Vec3 preUiRigPrevPos = uiRigPre->PrevEntityPos;
            Rig2DBoneOverride preUiRigOverride = world.Rigs.BoneOverrides[uiRigPre->OverrideSliceStart];

            // Zero & non-finite shifts must be strict no-ops (0 return, zero mutation, zero scratch retained)
            nuint scratchBeforeNoop = alloc.Scratch.Offset;
            Assert.Equal(0, EngineWorldSystem.ShiftRenderOrigin(ref world, ref lighting, Vec3.Zero, ref alloc.Scratch), "Zero shift returns 0");
            Assert.Equal(0, EngineWorldSystem.ShiftRenderOrigin(ref world, ref lighting, new Vec3(float.NaN, 0f, 0f), ref alloc.Scratch), "NaN shift returns 0");
            Assert.Equal(0, EngineWorldSystem.ShiftRenderOrigin(ref world, ref lighting, new Vec3(0f, float.PositiveInfinity, 0f), ref alloc.Scratch), "+Inf shift returns 0");
            Assert.Equal(0, EngineWorldSystem.ShiftRenderOrigin(ref world, ref lighting, new Vec3(0f, 0f, float.NegativeInfinity), ref alloc.Scratch), "-Inf shift returns 0");
            Assert.Equal(scratchBeforeNoop, alloc.Scratch.Offset, "Scratch arena untouched on no-op shift");
            Assert.Equal(new Vec3(300f, 5f, 400f), lighting.ShadowCenter, "Lighting untouched on no-op shift");

            // Also verify NeedsDepthRecompute != 0 path: add a child BEFORE its parent so NeedsDepthRecompute == 1!
            EntityId lateParent = EntitySystem.Spawn(ref world.Entities);
            EntityId earlyChild = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, earlyChild, new Vec3(2f, 0f, 0f), Quat.Identity, Vec3.One, lateParent);
            TransformSystem.Add(ref world.Transforms, lateParent, new Vec3(310f, 0f, 410f));
            Assert.Equal((byte)1, world.Transforms.NeedsDepthRecompute, "NeedsDepthRecompute == 1 before shift");

            // Fresh world perspective camera created BEFORE its first CameraSystem.UpdateAll (ShakenPosition == Zero, Forward == Zero, ViewMatrix == Identity)
            Vec3 preInitCamPos = new Vec3(330f, 15f, 430f);
            Vec3 preInitCamTarget = new Vec3(300f, 2f, 400f);
            CameraHandle preInitCamH = CameraSystem.CreatePerspective(ref world.Cameras, preInitCamPos, preInitCamTarget);

            // Execute the real floating-origin shift!
            Vec3 shift = new Vec3(-256f, 0f, -256f);
            nuint scratchBeforeShift = alloc.Scratch.Offset;
            int shiftedTransforms = EngineWorldSystem.ShiftRenderOrigin(ref world, ref lighting, shift, ref alloc.Scratch);
            Assert.Equal(scratchBeforeShift, alloc.Scratch.Offset, "tempArena rolled back atomically after ShiftRenderOrigin");
            Assert.Equal((byte)0, world.Transforms.NeedsDepthRecompute, "ShiftRenderOrigin recomputed dirty transform depths");
            Assert.Equal(12, shiftedTransforms, "Shifted exact 12 world roots & descendants (excluding UI, UI FollowTarget anchor & ProfilerOverlay)");

            // Verify TargetEntity classification transforms:
            // (a) Empty gameplay root with bit-31 UI child tracked by world FollowTarget camera shifted cleanly
            Assert.Near(preFpsRootWorld.X + shift.X, TransformSystem.GetWorldPosition(in world.Transforms, fpsPlayerRoot).X, 1e-3f, "fpsPlayerRoot X shifted via TargetEntity classification");
            Assert.Near(preFpsRootWorld.Z + shift.Z, TransformSystem.GetWorldPosition(in world.Transforms, fpsPlayerRoot).Z, 1e-3f, "fpsPlayerRoot Z shifted via TargetEntity classification");
            Assert.Equal(preFpsHudLocal, world.Transforms.LocalPosition[TransformSystem.GetDenseIndex(in world.Transforms, fpsHudChild)], "fpsHudChild LocalPosition preserved");
            Assert.Near(preFpsHudWorld.X + shift.X, TransformSystem.GetWorldPosition(in world.Transforms, fpsHudChild).X, 1e-3f, "fpsHudChild WorldPosition X shifted with parent");
            Assert.Near(preFpsHudWorld.Z + shift.Z, TransformSystem.GetWorldPosition(in world.Transforms, fpsHudChild).Z, 1e-3f, "fpsHudChild WorldPosition Z shifted with parent");
            // (b) Component-less UI anchor tracked by bit-31 UI FollowTarget camera stayed unshifted
            Assert.Equal(preUiFollowAnchorWorld, TransformSystem.GetWorldPosition(in world.Transforms, uiFollowAnchor), "UI FollowTarget anchor untouched");
            Assert.Equal(preUiFollowCamPos, CameraSystem.TryGetPtr(in world.Cameras, uiFollowCamH)->Position, "UI FollowTarget camera untouched");

            // Verify pre-UpdateAll world perspective camera BEFORE CameraSystem.UpdateAll runs
            CameraData* preInitPost = CameraSystem.TryGetPtr(in world.Cameras, preInitCamH);
            Assert.Near(preInitCamPos.X + shift.X, preInitPost->Position.X, 1e-3f, "Pre-UpdateAll cam Position X shifted");
            Assert.Near(preInitCamPos.Y + shift.Y, preInitPost->Position.Y, 1e-3f, "Pre-UpdateAll cam Position Y shifted");
            Assert.Near(preInitCamPos.Z + shift.Z, preInitPost->Position.Z, 1e-3f, "Pre-UpdateAll cam Position Z shifted");
            Assert.Near(preInitCamTarget.X + shift.X, preInitPost->LookTarget.X, 1e-3f, "Pre-UpdateAll cam LookTarget X shifted");
            Assert.Near(preInitCamTarget.Y + shift.Y, preInitPost->LookTarget.Y, 1e-3f, "Pre-UpdateAll cam LookTarget Y shifted");
            Assert.Near(preInitCamTarget.Z + shift.Z, preInitPost->LookTarget.Z, 1e-3f, "Pre-UpdateAll cam LookTarget Z shifted");
            Assert.Equal(preInitPost->Position, preInitPost->ShakenPosition, "Pre-UpdateAll cam ShakenPosition == shifted Position");
            Assert.Equal(Vec3.Zero, preInitPost->Forward, "Pre-UpdateAll cam Forward stays Zero before UpdateAll");
            Assert.Equal(Mat4.Identity.C0, preInitPost->ViewMatrix.C0, "Pre-UpdateAll cam ViewMatrix.C0 untouched Identity");
            Assert.Equal(Mat4.Identity.C1, preInitPost->ViewMatrix.C1, "Pre-UpdateAll cam ViewMatrix.C1 untouched Identity");
            Assert.Equal(Mat4.Identity.C2, preInitPost->ViewMatrix.C2, "Pre-UpdateAll cam ViewMatrix.C2 untouched Identity");
            Assert.Equal(Mat4.Identity.C3, preInitPost->ViewMatrix.C3, "Pre-UpdateAll cam ViewMatrix.C3 untouched Identity");

            // Verify Transforms: immediate post-shift cached values
            Assert.Near(44f, TransformSystem.GetWorldPosition(in world.Transforms, worldRoot).X, 1e-3f, "worldRoot X shifted");
            Assert.Near(144f, TransformSystem.GetWorldPosition(in world.Transforms, worldRoot).Z, 1e-3f, "worldRoot Z shifted");
            Assert.Near(59f, TransformSystem.GetWorldPosition(in world.Transforms, gameplayContainer).X, 1e-3f, "gameplayContainer X shifted");
            Assert.Near(54f, world.Transforms.LocalPosition[TransformSystem.GetDenseIndex(in world.Transforms, lateParent)].X, 1e-3f, "lateParent LocalPosition X shifted");
            Assert.Near(2f, world.Transforms.LocalPosition[TransformSystem.GetDenseIndex(in world.Transforms, earlyChild)].X, 1e-3f, "earlyChild LocalPosition X unchanged");

            // Child & grandchild local positions preserved; cached WorldPosition & WorldMatrix.C3 immediately shifted
            Assert.Equal(preChildLocal, world.Transforms.LocalPosition[TransformSystem.GetDenseIndex(in world.Transforms, worldChild)], "worldChild LocalPosition unchanged");
            Vec3 immChildWorld = TransformSystem.GetWorldPosition(in world.Transforms, worldChild);
            Vec3 immGrandWorld = TransformSystem.GetWorldPosition(in world.Transforms, worldGrandchild);
            Mat4 immGrandMat = TransformSystem.GetWorldMatrix(in world.Transforms, worldGrandchild);
            Assert.Near(preChildWorld.X + shift.X, immChildWorld.X, 1e-3f, "worldChild immediate WorldPosition X");
            Assert.Near(preChildWorld.Z + shift.Z, immChildWorld.Z, 1e-3f, "worldChild immediate WorldPosition Z");
            Assert.Near(preGrandchildWorld.X + shift.X, immGrandWorld.X, 1e-3f, "worldGrandchild immediate WorldPosition X");
            Assert.Near(preGrandchildWorld.Z + shift.Z, immGrandWorld.Z, 1e-3f, "worldGrandchild immediate WorldPosition Z");
            Assert.Near(immGrandWorld.X, immGrandMat.C3.X, 1e-3f, "worldGrandchild WorldMatrix.C3.X matches");
            Assert.Near(immGrandWorld.Z, immGrandMat.C3.Z, 1e-3f, "worldGrandchild WorldMatrix.C3.Z matches");

            // Verify UI HUD & ProfilerOverlay completely untouched
            Assert.Equal(preUiRootWorld, TransformSystem.GetWorldPosition(in world.Transforms, uiRoot), "UI root untouched");
            Assert.Equal(preUiChildWorld, TransformSystem.GetWorldPosition(in world.Transforms, uiChild), "UI child untouched");
            Assert.Equal(preProfBgPos, TransformSystem.GetWorldPosition(in world.Transforms, profilerOv.BgEntity), "ProfilerOverlay BG untouched");
            Assert.Equal(preProfCamPos, CameraSystem.TryGetPtr(in world.Cameras, profilerOv.Camera)->Position, "ProfilerOverlay camera untouched");
            Assert.Equal(preUiCamPos, CameraSystem.TryGetPtr(in world.Cameras, uiCamH)->Position, "UI ortho camera untouched");

            // Verify PropagateHierarchy parity after shift
            TransformSystem.PropagateHierarchy(ref world.Transforms);
            Vec3 propChildWorld = TransformSystem.GetWorldPosition(in world.Transforms, worldChild);
            Vec3 propGrandWorld = TransformSystem.GetWorldPosition(in world.Transforms, worldGrandchild);
            Assert.Near(immChildWorld.X, propChildWorld.X, 1e-3f, "PropagateHierarchy parity child X");
            Assert.Near(immChildWorld.Z, propChildWorld.Z, 1e-3f, "PropagateHierarchy parity child Z");
            Assert.Near(immGrandWorld.X, propGrandWorld.X, 1e-3f, "PropagateHierarchy parity grandchild X");
            Assert.Near(immGrandWorld.Z, propGrandWorld.Z, 1e-3f, "PropagateHierarchy parity grandchild Z");

            // Verify Cameras: immediate matrix accuracy + no damping whip on UpdateAll
            CameraData* followPost = CameraSystem.TryGetPtr(in world.Cameras, followCamH);
            Assert.Near(preFollowCamPos.X + shift.X, followPost->Position.X, 1e-3f, "FollowCam Position X shifted");
            Assert.Near(preFollowCamTarget.Z + shift.Z, followPost->LookTarget.Z, 1e-3f, "FollowCam LookTarget Z shifted");
            Assert.Near(followPost->Position.X, followPost->ShakenPosition.X, 1e-3f, "FollowCam ShakenPosition X shifted");

            bool projOkAfter = CameraSystem.WorldToScreen(in *followPost, propGrandWorld, 1280f, 720f, out Vec3 postScreenProj);
            Assert.True(projOkAfter, "Immediate post-shift WorldToScreen valid");
            Assert.Near(preScreenProj.X, postScreenProj.X, 0.05f, "Screen projection X invariant after shift");
            Assert.Near(preScreenProj.Y, postScreenProj.Y, 0.05f, "Screen projection Y invariant after shift");

            Vec3 expectedFollowPos = followPost->Position;
            CameraData* fpsFollowPost = CameraSystem.TryGetPtr(in world.Cameras, fpsFollowCamH);
            Vec3 expectedFpsFollowPos = preFpsCamPos + shift;
            Assert.Near(expectedFpsFollowPos.X, fpsFollowPost->Position.X, 1e-3f, "fpsFollowCam immediate Position X shifted");
            Assert.Near(expectedFpsFollowPos.Z, fpsFollowPost->Position.Z, 1e-3f, "fpsFollowCam immediate Position Z shifted");
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
            Assert.Near(expectedFollowPos.X, followPost->Position.X, 1e-3f, "FollowCam UpdateAll zero damping whip X");
            Assert.Near(expectedFollowPos.Z, followPost->Position.Z, 1e-3f, "FollowCam UpdateAll zero damping whip Z");
            Assert.Near(expectedFpsFollowPos.X, fpsFollowPost->Position.X, 1e-3f, "fpsFollowCam UpdateAll zero damping whip X");
            Assert.Near(expectedFpsFollowPos.Z, fpsFollowPost->Position.Z, 1e-3f, "fpsFollowCam UpdateAll zero damping whip Z");
            Assert.Equal(preUiFollowCamPos, CameraSystem.TryGetPtr(in world.Cameras, uiFollowCamH)->Position, "uiFollowCam stays anchored after UpdateAll");

            // Verify Particles: immediate positions + Step with ZERO double-shift for WorldSpace==0, continuity for WorldSpace==1, and disabled emitter live fading particles
            ParticleEmitterData* wsEm = ParticleSystem.TryGetEmitter(in world.Particles, wsEmH);
            ParticleEmitterData* lsEm = ParticleSystem.TryGetEmitter(in world.Particles, lsEmH);
            ParticleEmitterData* disabledEm = ParticleSystem.TryGetEmitter(in world.Particles, disabledEmH);
            ParticleEmitterData* uiEm = ParticleSystem.TryGetEmitter(in world.Particles, uiEmH);
            Assert.Near(305f + shift.X, wsEm->Position.X, 1e-3f, "WorldSpace emitter Position X shifted");
            Assert.Near(305f + shift.X, wsEm->PrevPosition.X, 1e-3f, "WorldSpace emitter PrevPosition X shifted");
            Assert.Near(300f + shift.X, lsEm->Position.X, 1e-3f, "LocalSpace emitter Position X shifted");
            Assert.Near(300f + shift.X, lsEm->PrevPosition.X, 1e-3f, "LocalSpace emitter PrevPosition X shifted");
            Assert.Equal((byte)0, disabledEm->Enabled, "Disabled emitter remains Enabled == 0");
            Assert.Near(307f + shift.X, disabledEm->Position.X, 1e-3f, "Disabled emitter Position X shifted");
            Assert.Near(307f + shift.X, disabledEm->PrevPosition.X, 1e-3f, "Disabled emitter PrevPosition X shifted");
            Assert.Near(640f, uiEm->Position.X, 1e-3f, "UI emitter Position untouched");

            ParticleSystem.Step(ref world.Particles, in world.Transforms, 1f / 60f);
            int wsChecked = 0, lsChecked = 0, disabledChecked = 0, uiChecked = 0;
            for (int p = 0; p < world.Particles.ParticleCount; p++)
            {
                ushort slot = world.Particles.EmitterSlot[p];
                if (slot == (ushort)wsEmH.Index)
                {
                    Assert.Near(305f + shift.X, world.Particles.PosX[p], 1e-2f, "WorldSpace particle stayed at shifted X");
                    Assert.Near(395f + shift.Z, world.Particles.PosZ[p], 1e-2f, "WorldSpace particle stayed at shifted Z");
                    wsChecked++;
                }
                else if (slot == (ushort)lsEmH.Index)
                {
                    Assert.Near(300f + shift.X, world.Particles.PosX[p], 1e-2f, "LocalSpace particle NOT double-shifted X");
                    Assert.Near(400f + shift.Z, world.Particles.PosZ[p], 1e-2f, "LocalSpace particle NOT double-shifted Z");
                    lsChecked++;
                }
                else if (slot == (ushort)disabledEmH.Index)
                {
                    Assert.Near(307f + shift.X, world.Particles.PosX[p], 1e-2f, "Disabled emitter live particle shifted X");
                    Assert.Near(397f + shift.Z, world.Particles.PosZ[p], 1e-2f, "Disabled emitter live particle shifted Z");
                    disabledChecked++;
                }
                else if (slot == (ushort)uiEmH.Index)
                {
                    Assert.Near(640f, world.Particles.PosX[p], 1e-2f, "UI particle untouched X");
                    Assert.Near(360f, world.Particles.PosY[p], 1e-2f, "UI particle untouched Y");
                    uiChecked++;
                }
            }
            Assert.Equal(4, wsChecked, "All 4 WorldSpace particles verified");
            Assert.Equal(4, lsChecked, "All 4 LocalSpace particles verified");
            Assert.Equal(3, disabledChecked, "All 3 live particles from disabled emitter shifted & verified");
            Assert.Equal(2, uiChecked, "All 2 UI particles verified");

            // Verify Rig2D: zero spring impulse + preserved world IK target + UI rig untouched
            alloc.BeginFrame();
            Rig2DSystem.StepAll(ref world.Rigs, in world.Transforms, 1f / 60f, ref alloc.Frame, ref alloc.Scratch);
            Rig2DInstanceData* wRigPost = Rig2DSystem.TryGetInstance(in world.Rigs, worldRigH);
            Rig2DSpringRuntimeState wSpring = world.Rigs.SpringStates[wRigPost->SpringSliceStart];
            Assert.True(DetMath.Abs(wSpring.AngleOffsetDeg) < 1e-4f && DetMath.Abs(wSpring.AngleVelDeg) < 1e-4f,
                $"World Rig2D spring received zero impulse after shift (ang={wSpring.AngleOffsetDeg}, vel={wSpring.AngleVelDeg})");

            Rig2DAffine2D postHandTargetBone = world.Rigs.BoneWorld[wRigPost->BoneSliceStart + handBoneIdx];
            Assert.Near(preHandTargetBone.Tx, postHandTargetBone.Tx, 1e-2f, "World Rig2D IK target bone local Tx preserved");
            Assert.Near(preHandTargetBone.Ty, postHandTargetBone.Ty, 1e-2f, "World Rig2D IK target bone local Ty preserved");
            Assert.True(Rig2DSystem.TryGetBoneWorldPose(in world.Rigs, worldRigH, "hand_target", in world.Transforms, out Vec3 postHandWorld, out _, out _), "Post-shift hand_target world pose");
            Assert.Near(preHandWorld.X + shift.X, postHandWorld.X, 1e-2f, "World Rig2D IK bone world X shifted cleanly");
            Assert.Near(preHandWorld.Z + shift.Z, postHandWorld.Z, 1e-2f, "World Rig2D IK bone world Z shifted cleanly");
            Rig2DInstanceData* uiRigPost = Rig2DSystem.TryGetInstance(in world.Rigs, uiRigH);
            Assert.Equal(preUiRigPrevPos, uiRigPost->PrevEntityPos, "UI Rig2D PrevEntityPos untouched");
            Rig2DBoneOverride postUiRigOverride = world.Rigs.BoneOverrides[uiRigPost->OverrideSliceStart];
            Assert.Equal(preUiRigOverride.SetWorldTargetX, postUiRigOverride.SetWorldTargetX, "UI Rig2D world IK target X untouched");
            Assert.Equal(preUiRigOverride.SetWorldTargetY, postUiRigOverride.SetWorldTargetY, "UI Rig2D world IK target Y untouched");
            Assert.Equal(preUiRigOverride.SetWorldTargetZ, postUiRigOverride.SetWorldTargetZ, "UI Rig2D world IK target Z untouched");

            // Verify Tweens: waiting sequence-chained & delayed tweens already have shifted StartValue/EndValue before wakeup
            TweenData* twChainedPre = TweenSystem.TryGetPtr(in world.Tweens, twChainedWorldRoot);
            Assert.True(twChainedPre != null && twChainedPre->IsWaitingInSequence, "Chained world-root tween still waiting in sequence after shift");
            Assert.Near(310f + shift.X, twChainedPre->StartValue.X, 1e-3f, "Chained world-root tween StartValue X shifted while waiting");
            Assert.Near(330f + shift.X, twChainedPre->EndValue.X, 1e-3f, "Chained world-root tween EndValue X shifted while waiting");
            TweenData* twDelayedPre = TweenSystem.TryGetPtr(in world.Tweens, twDelayedWorldRoot);
            Assert.True(twDelayedPre != null && twDelayedPre->Delay > 0f, "Delayed world-root tween still waiting on Delay after shift");
            Assert.Near(300f + shift.X, twDelayedPre->StartValue.X, 1e-3f, "Delayed world-root tween StartValue X shifted while waiting");
            Assert.Near(320f + shift.X, twDelayedPre->EndValue.X, 1e-3f, "Delayed world-root tween EndValue X shifted while waiting");

            // Step remaining 0.5s -> world root & world camera finish shifted; child, UI root & UI camera immune; delayed tween wakes shifted
            TweenSystem.StepAll(ref world.Tweens, ref world.Transforms, ref world.Cameras, ref world.RenderComponents, 0.5f);
            TransformSystem.PropagateHierarchy(ref world.Transforms);
            Assert.Near(310f + shift.X, TransformSystem.GetWorldPosition(in world.Transforms, tweenedWorldRoot).X, 1e-3f, "World root tween finished at shifted X");
            Assert.Near(5f, world.Transforms.LocalPosition[TransformSystem.GetDenseIndex(in world.Transforms, tweenedChild)].X, 1e-3f, "Child local tween NOT shifted");
            Assert.Near(310f + shift.X + 5f, TransformSystem.GetWorldPosition(in world.Transforms, tweenedChild).X, 1e-3f, "Child world pos = shifted parent + local tween end");
            Assert.Near(150f, TransformSystem.GetWorldPosition(in world.Transforms, tweenedUiRoot).X, 1e-3f, "UI root tween NOT shifted");
            Assert.Near(320f + shift.X, CameraSystem.TryGetPtr(in world.Cameras, manualWorldCamH)->Position.X, 1e-3f, "World camera tween finished at shifted X");
            Assert.Near(650f, CameraSystem.TryGetPtr(in world.Cameras, uiCamH)->Position.X, 1e-3f, "UI camera tween NOT shifted");
            Assert.Near(310f + shift.X, TransformSystem.GetWorldPosition(in world.Transforms, delayedTweenRoot).X, 1e-3f, "Delayed world-root tween woke up at shifted midpoint X without snap-back");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, twWorldRoot) && !TweenSystem.IsActive(in world.Tweens, twChild)
                     && !TweenSystem.IsActive(in world.Tweens, twUiRoot) && !TweenSystem.IsActive(in world.Tweens, twWorldCam)
                     && !TweenSystem.IsActive(in world.Tweens, twUiCam), "All 5 initial tweens completed cleanly");
            TweenData* twChainedReleased = TweenSystem.TryGetPtr(in world.Tweens, twChainedWorldRoot);
            Assert.True(twChainedReleased != null && !twChainedReleased->IsWaitingInSequence, "Chained world-root tween released from sequence wait");

            // Step another 0.5s -> chained & delayed world-root tweens finish cleanly at shifted coordinates with zero snap-back
            TweenSystem.StepAll(ref world.Tweens, ref world.Transforms, ref world.Cameras, ref world.RenderComponents, 0.5f);
            TransformSystem.PropagateHierarchy(ref world.Transforms);
            Assert.Near(330f + shift.X, TransformSystem.GetWorldPosition(in world.Transforms, tweenedWorldRoot).X, 1e-3f, "Chained world-root tween finished at shifted X without snap-back");
            Assert.Near(400f + shift.Z, TransformSystem.GetWorldPosition(in world.Transforms, tweenedWorldRoot).Z, 1e-3f, "Chained world-root tween finished at shifted Z without snap-back");
            Assert.Near(320f + shift.X, TransformSystem.GetWorldPosition(in world.Transforms, delayedTweenRoot).X, 1e-3f, "Delayed world-root tween finished at shifted X without snap-back");
            Assert.Near(400f + shift.Z, TransformSystem.GetWorldPosition(in world.Transforms, delayedTweenRoot).Z, 1e-3f, "Delayed world-root tween finished at shifted Z without snap-back");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, twChainedWorldRoot) && !TweenSystem.IsActive(in world.Tweens, twDelayedWorldRoot),
                "Chained and delayed world-root tweens completed cleanly");
            Assert.Equal(0, world.Tweens.ActiveCount, "All tweens finished");

            // Verify SceneLighting: ShadowCenter + active point lights (0, 2) shifted; inactive point lights (1, 3) & SunDirection untouched
            Assert.Near(300f + shift.X, lighting.ShadowCenter.X, 1e-3f, "ShadowCenter X shifted");
            Assert.Near(400f + shift.Z, lighting.ShadowCenter.Z, 1e-3f, "ShadowCenter Z shifted");
            Assert.Near(310f + shift.X, lighting.PointLightPos0.X, 1e-3f, "Active PointLight0 X shifted");
            Assert.Near(12f, lighting.PointLightPos0.W, 1e-3f, "Active PointLight0 W radius preserved");
            Assert.Near(50f, lighting.PointLightPos1.X, 1e-3f, "Inactive PointLight1 X untouched");
            Assert.Equal(0f, lighting.PointLightPos1.W, "Inactive PointLight1 W untouched");
            Assert.Near(280f + shift.X, lighting.PointLightPos2.X, 1e-3f, "Active PointLight2 X shifted");
            Assert.Near(20f, lighting.PointLightPos2.W, 1e-3f, "Active PointLight2 W radius preserved");
            Assert.Equal(Vec4.Zero, lighting.PointLightPos3, "Inactive PointLight3 untouched");
            Assert.Equal(SceneLighting.Default.SunDirection, lighting.SunDirection, "SunDirection untouched");

            // --- Part B2: Custom worldLayerMask excluding fixed-origin 3D diorama layer (bit 28) ---
            const uint DioramaLayerBit = 1u << 28;
            uint customWorldMask = EngineWorldSystem.DefaultWorldLayerMask & ~DioramaLayerBit;

            EntityId dioramaRoot = EntitySystem.Spawn(ref world.Entities);
            EntityId dioramaChild = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, dioramaRoot, new Vec3(10f, 2f, -5f));
            TransformSystem.Add(ref world.Transforms, dioramaChild, new Vec3(1f, 0.5f, 0f), Quat.Identity, Vec3.One, dioramaRoot);
            RenderComponentSystem.AddMeshRenderer(ref world.RenderComponents, dioramaRoot, MeshHandle.Invalid, MaterialHandle.Invalid, layerMask: DioramaLayerBit);
            CameraHandle dioramaCamH = CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(10f, 4f, 5f), new Vec3(10f, 2f, -5f), layerMask: DioramaLayerBit);

            TransformSystem.PropagateHierarchy(ref world.Transforms);
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);

            Vec3 preDioramaRoot = TransformSystem.GetWorldPosition(in world.Transforms, dioramaRoot);
            Vec3 preDioramaChild = TransformSystem.GetWorldPosition(in world.Transforms, dioramaChild);
            CameraData* dioramaCamPre = CameraSystem.TryGetPtr(in world.Cameras, dioramaCamH);
            Vec3 preDioramaCamPos = dioramaCamPre->Position;
            Vec3 preDioramaCamTarget = dioramaCamPre->LookTarget;
            Vec3 preDioramaCamShaken = dioramaCamPre->ShakenPosition;
            Vec4 preDioramaCamViewC3 = dioramaCamPre->ViewMatrix.C3;
            Vec3 preWorldRootBeforeCustom = TransformSystem.GetWorldPosition(in world.Transforms, worldRoot);
            Vec3 preFollowCamBeforeCustom = CameraSystem.TryGetPtr(in world.Cameras, followCamH)->Position;

            Vec3 customShift = new Vec3(64f, 0f, -64f);
            nuint scratchBeforeCustom = alloc.Scratch.Offset;
            int customShifted = EngineWorldSystem.ShiftRenderOrigin(ref world, customShift, ref alloc.Scratch, customWorldMask);
            Assert.Equal(scratchBeforeCustom, alloc.Scratch.Offset, "tempArena rolled back after custom worldLayerMask shift");
            Assert.Equal(12, customShifted, "Custom worldLayerMask shifted exact 12 world transforms while excluding bit-28 diorama");

            Assert.Equal(preDioramaRoot, TransformSystem.GetWorldPosition(in world.Transforms, dioramaRoot), "Bit-28 diorama root untouched");
            Assert.Equal(preDioramaChild, TransformSystem.GetWorldPosition(in world.Transforms, dioramaChild), "Bit-28 diorama child untouched");
            CameraData* dioramaCamPost = CameraSystem.TryGetPtr(in world.Cameras, dioramaCamH);
            Assert.Equal(preDioramaCamPos, dioramaCamPost->Position, "Bit-28 diorama camera Position untouched");
            Assert.Equal(preDioramaCamTarget, dioramaCamPost->LookTarget, "Bit-28 diorama camera LookTarget untouched");
            Assert.Equal(preDioramaCamShaken, dioramaCamPost->ShakenPosition, "Bit-28 diorama camera ShakenPosition untouched");
            Assert.Equal(preDioramaCamViewC3, dioramaCamPost->ViewMatrix.C3, "Bit-28 diorama camera ViewMatrix.C3 untouched");
            Assert.Near(preWorldRootBeforeCustom.X + customShift.X, TransformSystem.GetWorldPosition(in world.Transforms, worldRoot).X, 1e-3f, "World layer 0 entity shifted under custom mask X");
            Assert.Near(preWorldRootBeforeCustom.Z + customShift.Z, TransformSystem.GetWorldPosition(in world.Transforms, worldRoot).Z, 1e-3f, "World layer 0 entity shifted under custom mask Z");
            Assert.Near(preFollowCamBeforeCustom.X + customShift.X, CameraSystem.TryGetPtr(in world.Cameras, followCamH)->Position.X, 1e-3f, "World camera shifted under custom mask X");
            Assert.Near(preFollowCamBeforeCustom.Z + customShift.Z, CameraSystem.TryGetPtr(in world.Cameras, followCamH)->Position.Z, 1e-3f, "World camera shifted under custom mask Z");

            // --- Part C: Zero-GC Hot Loop Proof (tracker + converters + ShiftRenderOrigin + logging) ---
            // Warm up JIT
            for (int w = 0; w < 4; w++)
            {
                WorldChunkCoord fc = new WorldChunkCoord(1004 + (w + 1) * 4, -496);
                if (FloatingOriginSystem.TryUpdateOrigin(ref tracker, fc, out Vec3 sh, log))
                {
                    EngineWorldSystem.ShiftRenderOrigin(ref world, ref lighting, sh, ref alloc.Scratch);
                }

                Vec3 rp = FloatingOriginSystem.ToRenderPosition(in tracker, in probeWorld);
                _ = FloatingOriginSystem.ToWorldPosition(in tracker, rp);
            }

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int iter = 0; iter < 64; iter++)
            {
                WorldChunkCoord fc = new WorldChunkCoord(1020 + (iter + 1) * 4, -496 - (iter & 1) * 4);
                if (FloatingOriginSystem.TryUpdateOrigin(ref tracker, fc, out Vec3 sh, log))
                {
                    EngineWorldSystem.ShiftRenderOrigin(ref world, ref lighting, sh, ref alloc.Scratch);
                }

                Vec3 rp = FloatingOriginSystem.ToRenderPosition(in tracker, in probeWorld);
                WorldPosition wp = FloatingOriginSystem.ToWorldPosition(in tracker, rp);
                Assert.Equal(probeWorld.Chunk, wp.Chunk, "Hot-loop roundtrip chunk");
            }
            long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
            Assert.Equal(0L, gcDelta, $"FloatingOrigin + ShiftRenderOrigin hot loop allocated 0 GC bytes (got {gcDelta})");
        }
        finally
        {
            if (logStarted)
            {
                LogSystem.Stop(log);
            }

            bundleArena.Dispose();
            alloc.Dispose();
            try
            {
                if (Directory.Exists(logDir))
                {
                    Directory.Delete(logDir, recursive: true);
                }
            }
            catch { }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after FloatingOrigin tests");
    }
}

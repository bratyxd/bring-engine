using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;

namespace BringEngine.Simulation.Deterministic;

/// <summary>
/// Configuration for deterministic fixed-timestep simulation clock and smooth network time dilation.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SimClockConfig
{
    public const int DefaultTickRate = 64;
    public const int MinTickRate = 1;
    public const int MaxTickRate = 1000;

    /// <summary>Simulation ticks per second (default 64 Hz: 1/64 = 0.015625 is exact in double, float, Fix32, Fix64).</summary>
    public int TickRate;

    /// <summary>Maximum fixed ticks executed in a single frame to prevent spiral-of-death (default 4).</summary>
    public int MaxTicksPerFrame;

    /// <summary>Maximum frame delta-time accepted before clamping OS hitches / debugger pauses (default 0.1s).</summary>
    public double MaxFrameDtSec;

    /// <summary>Minimum smooth network clock scale factor when slowing down to reduce excess lead (default 0.97).</summary>
    public float MinClockScale;

    /// <summary>Maximum smooth network clock scale factor when speeding up to catch up to server (default 1.03).</summary>
    public float MaxClockScale;

    /// <summary>Error deadband in ticks around target lead where ClockScale returns to 1.0 (default 0.5).</summary>
    public float DeadbandTicks;

    /// <summary>Proportional time-dilation gain per tick of excess smoothed lead error (default 0.01).</summary>
    public float CorrectionGain;

    /// <summary>Exponential moving average smoothing weight in (0, 1] for server lead error feedback (default 0.15).</summary>
    public float EmaAlpha;

    /// <summary>Absolute lead error threshold in ticks triggering an immediate hard snap (default 20.0).</summary>
    public float HardSnapThresholdTicks;

    public static SimClockConfig Default => new SimClockConfig
    {
        TickRate = DefaultTickRate,
        MaxTicksPerFrame = 4,
        MaxFrameDtSec = 0.1,
        MinClockScale = 0.97f,
        MaxClockScale = 1.03f,
        DeadbandTicks = 0.5f,
        CorrectionGain = 0.01f,
        EmaAlpha = 0.15f,
        HardSnapThresholdTicks = 20.0f,
    };
}

/// <summary>
/// Unmanaged fixed-timestep simulation clock with smooth client-server time dilation and view interpolation alpha.
/// Simulation StepFixed ALWAYS receives constant FixedDtFix32 / FixedDtFix64; ClockScale only modulates the
/// rate at which real wall-clock time feeds the accumulator.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SimClock
{
    public SimClockConfig Config;
    public double FixedDtSec;
    public Fix32 FixedDtFix32;
    public Fix64 FixedDtFix64;
    public double Accumulator;
    public double ClockScale;
    public float InterpAlpha;
    public float SmoothedLeadError;
    public uint CurrentTick;
    public uint LastServerTick;
    public uint HardSnapCount;
    public uint DroppedTicksCount;
    public byte HasServerSync;
}

/// <summary>
/// Zero-OOP, zero-GC fixed-tick clock and network time-dilation system.
/// </summary>
public static unsafe class SimClockSystem
{
    /// <summary>
    /// Creates a SimClock with validated defaults (default 64 Hz).
    /// </summary>
    public static SimClock Create(int tickRate = SimClockConfig.DefaultTickRate)
    {
        SimClockConfig cfg = SimClockConfig.Default;
        cfg.TickRate = tickRate;
        return Create(in cfg);
    }

    /// <summary>
    /// Creates a SimClock from explicit configuration, sanitizing out-of-range or non-finite parameters.
    /// </summary>
    public static SimClock Create(in SimClockConfig config)
    {
        SimClockConfig cfg = config;
        if (cfg.TickRate < SimClockConfig.MinTickRate || cfg.TickRate > SimClockConfig.MaxTickRate)
        {
            cfg.TickRate = cfg.TickRate <= 0 ? SimClockConfig.DefaultTickRate : System.Math.Clamp(cfg.TickRate, SimClockConfig.MinTickRate, SimClockConfig.MaxTickRate);
        }

        if (cfg.MaxTicksPerFrame < 1)
        {
            cfg.MaxTicksPerFrame = 4;
        }

        if (!double.IsFinite(cfg.MaxFrameDtSec) || cfg.MaxFrameDtSec <= 0.0)
        {
            cfg.MaxFrameDtSec = 0.1;
        }

        if (!float.IsFinite(cfg.MinClockScale) || cfg.MinClockScale < 0.5f || cfg.MinClockScale > 1.0f)
        {
            cfg.MinClockScale = 0.97f;
        }

        if (!float.IsFinite(cfg.MaxClockScale) || cfg.MaxClockScale < 1.0f || cfg.MaxClockScale > 2.0f)
        {
            cfg.MaxClockScale = 1.03f;
        }

        if (cfg.MaxClockScale < cfg.MinClockScale)
        {
            cfg.MaxClockScale = cfg.MinClockScale;
        }

        if (!float.IsFinite(cfg.DeadbandTicks) || cfg.DeadbandTicks < 0f)
        {
            cfg.DeadbandTicks = 0.5f;
        }

        if (!float.IsFinite(cfg.CorrectionGain) || cfg.CorrectionGain < 0f)
        {
            cfg.CorrectionGain = 0.01f;
        }

        if (!float.IsFinite(cfg.EmaAlpha) || cfg.EmaAlpha <= 0f || cfg.EmaAlpha > 1f)
        {
            cfg.EmaAlpha = 0.15f;
        }

        if (!float.IsFinite(cfg.HardSnapThresholdTicks) || cfg.HardSnapThresholdTicks <= 0f)
        {
            cfg.HardSnapThresholdTicks = 20.0f;
        }

        return new SimClock
        {
            Config = cfg,
            FixedDtSec = 1.0 / cfg.TickRate,
            FixedDtFix32 = Fix32.FromRatio(1, cfg.TickRate),
            FixedDtFix64 = Fix64.FromRatio(1L, cfg.TickRate),
            Accumulator = 0.0,
            ClockScale = 1.0,
            InterpAlpha = 0f,
            SmoothedLeadError = 0f,
            CurrentTick = 0u,
            LastServerTick = 0u,
            HardSnapCount = 0u,
            DroppedTicksCount = 0u,
            HasServerSync = 0,
        };
    }

    /// <summary>
    /// Resets tick counters and accumulator while preserving the configured tick rate and tuning.
    /// </summary>
    public static void Reset(ref SimClock clock, uint initialTick = 0u)
    {
        clock.Accumulator = 0.0;
        clock.ClockScale = 1.0;
        clock.InterpAlpha = 0f;
        clock.SmoothedLeadError = 0f;
        clock.CurrentTick = initialTick;
        clock.LastServerTick = 0u;
        clock.HardSnapCount = 0u;
        clock.DroppedTicksCount = 0u;
        clock.HasServerSync = 0;
    }

    /// <summary>
    /// Advances the fixed-timestep accumulator by clamped frameDtSec * ClockScale, steps 0..MaxTicksPerFrame
    /// ticks, guards against spiral-of-death overflow, and computes InterpAlpha in [0, 1).
    /// Returns the number of fixed ticks to execute this frame.
    /// </summary>
    public static int ConsumeTicks(ref SimClock clock, double frameDtSec)
    {
        double fixedDt = clock.FixedDtSec;
        if (!(fixedDt > 0.0) || !double.IsFinite(fixedDt))
        {
            return 0;
        }

        if (!double.IsFinite(frameDtSec) || frameDtSec <= 0.0)
        {
            frameDtSec = 0.0;
        }
        else if (frameDtSec > clock.Config.MaxFrameDtSec)
        {
            frameDtSec = clock.Config.MaxFrameDtSec;
        }

        double scale = double.IsFinite(clock.ClockScale) && clock.ClockScale > 0.0 ? clock.ClockScale : 1.0;
        clock.Accumulator += frameDtSec * scale;

        int maxTicks = clock.Config.MaxTicksPerFrame > 0 ? clock.Config.MaxTicksPerFrame : 4;
        int ticks = 0;
        while (clock.Accumulator >= fixedDt && ticks < maxTicks)
        {
            clock.Accumulator -= fixedDt;
            clock.CurrentTick = unchecked(clock.CurrentTick + 1u);
            ticks++;
        }

        // Spiral-of-death guard: discard excess whole ticks if we hit MaxTicksPerFrame
        if (clock.Accumulator >= fixedDt)
        {
            double excessWhole = System.Math.Floor(clock.Accumulator / fixedDt);
            if (excessWhole >= 1.0)
            {
                uint dropped = excessWhole >= uint.MaxValue ? uint.MaxValue : (uint)excessWhole;
                clock.DroppedTicksCount = unchecked(clock.DroppedTicksCount + dropped);
                clock.Accumulator -= excessWhole * fixedDt;
            }
            if (clock.Accumulator >= fixedDt)
            {
                clock.Accumulator = 0.0;
            }
        }

        if (clock.Accumulator < 0.0)
        {
            clock.Accumulator = 0.0;
        }

        float alpha = (float)(clock.Accumulator / fixedDt);
        clock.InterpAlpha = !(alpha >= 0f) ? 0f : (alpha >= 1f ? 0.999999f : alpha);
        return ticks;
    }

    /// <summary>
    /// Applies server clock-sync feedback to smoothly dilate ClockScale or hard-snap after large stalls.
    /// Sign convention:
    /// - leadErrorTicks = actualClientLeadTicks - targetLeadTicks.
    /// - leadErrorTicks &gt; 0: client is too far ahead of server -&gt; slows down (ClockScale &lt; 1.0).
    /// - leadErrorTicks &lt; 0: client is behind target lead -&gt; speeds up (ClockScale &gt; 1.0).
    /// </summary>
    public static void OnServerClockFeedback(
        ref SimClock clock,
        float leadErrorTicks,
        uint serverTick,
        float targetLeadTicks,
        out bool hardSnapped,
        LogState* log = null)
    {
        hardSnapped = false;
        if (!(clock.FixedDtSec > 0.0) || !double.IsFinite(clock.FixedDtSec))
        {
            return;
        }

        if (!float.IsFinite(leadErrorTicks))
        {
            return;
        }

        if (!float.IsFinite(targetLeadTicks) || targetLeadTicks < 0f)
        {
            targetLeadTicks = 0f;
        }
        else if (targetLeadTicks > 10_000f)
        {
            targetLeadTicks = 10_000f;
        }

        clock.LastServerTick = serverTick;

        float absErr = DetMath.Abs(leadErrorTicks);
        if (absErr > clock.Config.HardSnapThresholdTicks)
        {
            uint prevTick = clock.CurrentTick;
            uint leadInt = (uint)(int)(targetLeadTicks + 0.5f);
            uint snappedTick = unchecked(serverTick + leadInt);

            clock.CurrentTick = snappedTick;
            clock.Accumulator = 0.0;
            clock.InterpAlpha = 0f;
            clock.ClockScale = 1.0;
            clock.SmoothedLeadError = 0f;
            clock.HasServerSync = 1;
            clock.HardSnapCount = unchecked(clock.HardSnapCount + 1u);
            hardSnapped = true;

            if (log != null)
            {
                LogSystem.Warn(log, $"[SimClock] Hard snap: tick {prevTick} -> {snappedTick} (serverTick={serverTick}, leadErr={leadErrorTicks:F1}, targetLead={targetLeadTicks:F1}, snaps={clock.HardSnapCount})");
            }

            return;
        }

        if (clock.HasServerSync == 0)
        {
            clock.SmoothedLeadError = leadErrorTicks;
            clock.HasServerSync = 1;
        }
        else
        {
            clock.SmoothedLeadError += clock.Config.EmaAlpha * (leadErrorTicks - clock.SmoothedLeadError);
        }

        float smoothed = clock.SmoothedLeadError;
        float deadband = clock.Config.DeadbandTicks;
        if (DetMath.Abs(smoothed) <= deadband)
        {
            clock.ClockScale = 1.0;
            return;
        }

        float excess = smoothed > 0f ? (smoothed - deadband) : (smoothed + deadband);
        double scale = 1.0 - (double)excess * clock.Config.CorrectionGain;
        if (scale < clock.Config.MinClockScale)
        {
            scale = clock.Config.MinClockScale;
        }
        else if (scale > clock.Config.MaxClockScale)
        {
            scale = clock.Config.MaxClockScale;
        }

        clock.ClockScale = scale;
    }

    /// <summary>
    /// Computes recommended client tick lead ahead of the server from RTT, jitter, tick rate, and safety margin.
    /// Formula: ((rttMs * 0.5 + jitterMs * 2.0) / 1000.0) * tickRate + minMarginTicks.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ComputeTargetLeadTicks(float rttMs, float jitterMs, int tickRate, float minMarginTicks = 1.5f)
    {
        if (!float.IsFinite(rttMs) || rttMs < 0f)
        {
            rttMs = 0f;
        }

        if (!float.IsFinite(jitterMs) || jitterMs < 0f)
        {
            jitterMs = 0f;
        }

        if (!float.IsFinite(minMarginTicks) || minMarginTicks < 0f)
        {
            minMarginTicks = 0f;
        }

        int rate = System.Math.Clamp(tickRate <= 0 ? SimClockConfig.DefaultTickRate : tickRate, SimClockConfig.MinTickRate, SimClockConfig.MaxTickRate);
        float oneWayAndJitterSec = (rttMs * 0.5f + jitterMs * 2.0f) * 0.001f;
        return oneWayAndJitterSec * rate + minMarginTicks;
    }

    /// <summary>
    /// Wraparound-safe signed 32-bit tick difference (a - b), valid for separations up to ±2^31 - 1 ticks.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TickDiff(uint a, uint b) => unchecked((int)(a - b));

    /// <summary>
    /// Wraparound-safe comparison: returns true if tick a is strictly after tick b.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsTickAfter(uint a, uint b) => unchecked((int)(a - b)) > 0;

    /// <summary>
    /// Wraparound-safe comparison: returns true if tick a is equal to or after tick b.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsTickAfterOrEqual(uint a, uint b) => unchecked((int)(a - b)) >= 0;

    /// <summary>
    /// Returns the exact wraparound-safe tick number for substep index i in [0 .. ticksThisFrame - 1]
    /// after ConsumeTicks returned ticksThisFrame and advanced clock.CurrentTick to endTick.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint GetSubstepTick(uint endTick, int ticksThisFrame, int stepIndex)
        => unchecked(endTick - (uint)(ticksThisFrame - 1 - stepIndex));
}
